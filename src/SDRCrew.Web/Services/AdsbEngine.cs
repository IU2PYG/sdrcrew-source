using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services
{
    // ADS-B / Mode-S tracker. Connects to the always-open dongle hub (RtlTcpHub) as an rtl_tcp
    // client at 1090MHz / 2Msps, demodulates raw Mode-S frames itself (ModeSDemodulator - what
    // rtl_adsb.exe used to do, without needing the USB device to itself); this class decodes those
    // frames (see ModeSDecoder), keeps a live
    // aircraft table, and republishes it two ways:
    //  - over SSE, for this app's own map panel
    //  - as an SBS-1/BaseStation TCP feed (default port 30003), the standard format Virtual
    //    Radar Server and most other ADS-B display tools expect from a "custom receiver".
    /// <summary>A Mode A / Mode C code heard on the radar frequency: what the pulses say as an identity and, when they can be one, as an altitude.</summary>
    public sealed class ModeAcEntry
    {
        public int Squawk { get; init; }
        public int? AltitudeFt { get; init; }
        public int Count { get; set; }
        public DateTime FirstSeenUtc { get; init; }
        public DateTime LastSeenUtc { get; set; }
        public double Level { get; set; }
    }

    public class AdsbEngine : IDisposable
    {
        private static readonly TimeSpan AircraftTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan CprPairMaxAge = TimeSpan.FromSeconds(10);

        private readonly EventBroadcaster _broadcaster;
        private readonly ConcurrentDictionary<string, Aircraft> _aircraft = new();
        private readonly ConcurrentBag<TcpClient> _sbsClients = new();

        private TcpClient? _client;
        private TcpListener? _sbsListener;
        private CancellationTokenSource? _cts;

        private const int MaxTrailPoints = 40;
        private long _framesDecoded;
        private readonly long[] _dfCounts = new long[32];

        /// <summary>Position of the receiver, when known: reference for the surface position messages (they only fix a position relative to a nearby point).</summary>
        public double? ReferenceLat { get; set; }
        public double? ReferenceLon { get; set; }

        /// <summary>Frames heard since start, by downlink format (index = DF).</summary>
        public long[] GetDfCounts() { lock (_dfCounts) return (long[])_dfCounts.Clone(); }
        private readonly ConcurrentDictionary<int, ModeAcEntry> _modeAc = new();
        private long _modeAcVersion;

        /// <summary>Codes of the old secondary radar replies (Mode A identity / Mode C altitude) heard in the last minutes.</summary>
        public System.Collections.Generic.List<ModeAcEntry> GetModeAc() => _modeAc.Values.ToList();
        public long ModeAcVersion => Interlocked.Read(ref _modeAcVersion);
        public void InjectModeAc(ModeAcReply r) => OnModeAc(r);       // offline replay / demo

        private void OnModeAc(ModeAcReply r)
        {
            _modeAc.AddOrUpdate(r.Squawk,
                _ => new ModeAcEntry { Squawk = r.Squawk, AltitudeFt = r.AltitudeFt, Count = 1, FirstSeenUtc = r.TimeUtc, LastSeenUtc = r.TimeUtc, Level = r.Level },
                (_, e) => { e.Count++; e.LastSeenUtc = r.TimeUtc; e.Level = r.Level; return e; });
            Interlocked.Increment(ref _modeAcVersion);
        }

        public AdsbSettingsStore SettingsStore { get; } = new();

        // Raised on background threads. Aircraft are snapshots, safe to keep and read anywhere.
        public event Action<Aircraft>? AircraftUpdated;
        public event Action<string>? AircraftRemoved;
        public event Action? StatusChanged;

        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public int SbsPort { get; private set; } = 30003;
        public long FramesDecoded => Interlocked.Read(ref _framesDecoded);

        public AdsbEngine(EventBroadcaster broadcaster)
        {
            _broadcaster = broadcaster;
        }

        public async Task StartAsync(int deviceIndex, int sbsPort = 30003)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo ADS-B è già in esecuzione.", "The ADS-B module is already running."));

            DeviceIndex = deviceIndex;
            SbsPort = sbsPort;
            _aircraft.Clear();
            _modeAc.Clear();
            lock (_dfCounts) Array.Clear(_dfCounts);

            var client = await RtlTcp.ConnectAsync(deviceIndex);
            var stream = client.GetStream();
            RtlTcp.Send(stream, RtlTcp.CmdSampleRate, 2_000_000);
            RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, 1_090_000_000);
            RtlTcp.Send(stream, RtlTcp.CmdGainMode, 0);

            _cts = new CancellationTokenSource();
            _client = client;

            _sbsListener = new TcpListener(IPAddress.Any, sbsPort);
            _sbsListener.Start();
            _ = AcceptSbsClientsAsync(_cts.Token);

            _ = PruneLoopAsync(_cts.Token);

            IsRunning = true;
            StatusChanged?.Invoke();
            _ = ReadLoopAsync(client, _cts.Token);
        }

        private async Task ReadLoopAsync(TcpClient client, CancellationToken token)
        {
            var demod = new ModeSDemodulator();
            var modeAc = new ModeAcDetector();
            modeAc.Reply += OnModeAc;
            var buf = new byte[65536];
            try
            {
                var stream = client.GetStream();
                while (!token.IsCancellationRequested)
                {
                    var n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), token);
                    if (n == 0) break;
                    demod.Process(buf, n, HandleFrame);
                    modeAc.Process(buf, n);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                if (ReferenceEquals(_client, client)) { IsRunning = false; StatusChanged?.Invoke(); }
            }
        }

        public void Stop()
        {
            var wasRunning = IsRunning;
            IsRunning = false;
            _cts?.Cancel();
            var client = _client;
            _client = null;
            try { client?.Dispose(); } catch { }
            try { _sbsListener?.Stop(); } catch { }
            _sbsListener = null;
            foreach (var c in _sbsClients) { try { c.Close(); } catch { } }
            if (wasRunning) StatusChanged?.Invoke();
        }

        public System.Collections.Generic.List<Aircraft> GetAircraft() => _aircraft.Values.ToList();
        public int AircraftCount => _aircraft.Count;

        public static object ToAircraftDto(Aircraft a) => ToDto(a);

        // Feeds one already-CRC-checked 14-byte Mode S frame into the tracker - used by the receive path,
        // and by offline replay / the desktop demo generator.
        public void InjectFrame(byte[] bytes) => HandleFrame(bytes);

        private void HandleFrame(byte[] bytes)
        {
            var parsed = ModeSDecoder.Parse(bytes);
            if (parsed == null) return;
            Interlocked.Increment(ref _framesDecoded);
            lock (_dfCounts) _dfCounts[parsed.Value.DownlinkFormat & 31]++;

            ApplyMessage(parsed.Value);
        }

        private void ApplyMessage(ModeSDecoder.ParsedMessage msg)
        {
            var ac = _aircraft.GetOrAdd(msg.Icao, id => new Aircraft { Icao = id, FirstSeenUtc = DateTime.UtcNow });
            lock (ac)
            {
                ac.MessageCount++;
                ac.LastSeenUtc = DateTime.UtcNow;

                ac.DfCounts[msg.DownlinkFormat & 31]++;
                // a source that says more than "replies only" wins; the replies never overwrite it
                if (msg.Source != null && (ac.Source == null || msg.DownlinkFormat is 17 or 18)) ac.Source = msg.Source;

                if (msg.Callsign != null) ac.Callsign = msg.Callsign;
                if (msg.AltitudeFt != null && !msg.AltitudeIsGnss) ac.AltitudeFt = msg.AltitudeFt;
                if (msg.AltitudeFt != null && msg.AltitudeIsGnss && ac.AltitudeFt == null) ac.AltitudeFt = msg.AltitudeFt;
                if (msg.GroundSpeedKt != null) ac.GroundSpeedKt = msg.GroundSpeedKt;
                if (msg.TrackDeg != null) ac.TrackDeg = msg.TrackDeg;
                if (msg.VerticalRateFpm != null) ac.VerticalRateFpm = msg.VerticalRateFpm;
                if (msg.Squawk != null) ac.Squawk = msg.Squawk;
                if (msg.Category != null) ac.Category = msg.Category;
                if (msg.OnGround != null) ac.OnGround = msg.OnGround;
                if (msg.HeadingDeg != null) ac.HeadingDeg = msg.HeadingDeg;
                if (msg.IasKt != null) ac.IasKt = msg.IasKt;
                if (msg.TasKt != null) ac.TasKt = msg.TasKt;
                if (msg.Mach != null) ac.Mach = msg.Mach;
                if (msg.GnssBaroDiffFt != null) ac.GnssBaroDiffFt = msg.GnssBaroDiffFt;
                if (msg.SelectedAltitudeFt != null) ac.SelectedAltitudeFt = msg.SelectedAltitudeFt;
                if (msg.BaroSettingHpa != null) ac.BaroSettingHpa = msg.BaroSettingHpa;
                if (msg.SelectedHeadingDeg != null) ac.SelectedHeadingDeg = msg.SelectedHeadingDeg;
                if (msg.AutopilotModes != null) ac.AutopilotModes = msg.AutopilotModes;
                if (msg.RollDeg != null) ac.RollDeg = msg.RollDeg;
                if (msg.Emergency != null) ac.Emergency = msg.Emergency.Length > 0 ? msg.Emergency : null;
                if (msg.AdsbVersion != null) ac.AdsbVersion = msg.AdsbVersion;
                if (msg.DownlinkFormat is 4 or 5 or 20 or 21) { ac.Alert = msg.Alert; ac.Spi = msg.Spi; }
                if (msg.Acas) ac.Acas = true;

                if (msg.CprSurface && msg.CprLat17 != null && msg.CprLon17 != null && msg.CprIsOdd != null)
                {
                    // surface position: one frame is enough with a reference (the aircraft's own last position, else the receiver's)
                    double? rLat = ac.Lat ?? ReferenceLat, rLon = ac.Lon ?? ReferenceLon;
                    if (rLat != null && rLon != null)
                    {
                        var (la, lo) = ModeSDecoder.Cpr.DecodeLocal(msg.CprLat17.Value, msg.CprLon17.Value, msg.CprIsOdd.Value, rLat.Value, rLon.Value, surface: true);
                        // a surface position more than ~50 nm from its reference is a wrong zone, not an aircraft on an airport
                        if (Math.Abs(la - rLat.Value) < 1.0 && Math.Abs(lo - rLon.Value) < 1.5)
                        {
                            ac.Lat = la; ac.Lon = lo;
                            AddTrailPoint(ac, la, lo);
                        }
                    }
                }
                else if (msg.CprLat17 != null && msg.CprLon17 != null && msg.CprIsOdd != null)
                {
                    var frame = new CprFrame
                    {
                        LatCpr = msg.CprLat17.Value, LonCpr = msg.CprLon17.Value, ReceivedUtc = DateTime.UtcNow,
                    };
                    if (msg.CprIsOdd.Value) ac.OddFrame = frame; else ac.EvenFrame = frame;

                    if (ac.EvenFrame != null && ac.OddFrame != null &&
                        Math.Abs((ac.EvenFrame.ReceivedUtc - ac.OddFrame.ReceivedUtc).TotalSeconds) <= CprPairMaxAge.TotalSeconds)
                    {
                        var result = ModeSDecoder.Cpr.DecodeGlobal(
                            ac.EvenFrame.LatCpr, ac.EvenFrame.LonCpr,
                            ac.OddFrame.LatCpr, ac.OddFrame.LonCpr,
                            mostRecentIsOdd: msg.CprIsOdd.Value);
                        if (result != null)
                        {
                            ac.Lat = result.Value.Lat;
                            ac.Lon = result.Value.Lon;
                            AddTrailPoint(ac, result.Value.Lat, result.Value.Lon);
                        }
                    }
                }

                _broadcaster.Publish("adsb.aircraft", ToDto(ac));
                BroadcastSbs(ac, msg);
                AircraftUpdated?.Invoke(ac.Snapshot());
            }
        }

        private static void AddTrailPoint(Aircraft ac, double lat, double lon)
        {
            var last = ac.Trail.Count > 0 ? ac.Trail[^1] : (TrailPoint?)null;
            if (last is { } l && Math.Abs(l.Lat - lat) < 0.0004 && Math.Abs(l.Lon - lon) < 0.0004) return;
            ac.Trail.Add(new TrailPoint(lat, lon, DateTime.UtcNow));
            if (ac.Trail.Count > MaxTrailPoints) ac.Trail.RemoveAt(0);
        }

        private static object ToDto(Aircraft a) => new
        {
            icao = a.Icao, callsign = a.Callsign, lat = a.Lat, lon = a.Lon,
            altitudeFt = a.AltitudeFt, groundSpeedKt = a.GroundSpeedKt, trackDeg = a.TrackDeg,
            verticalRateFpm = a.VerticalRateFpm, lastSeenUtc = a.LastSeenUtc, messageCount = a.MessageCount,
            squawk = a.Squawk, category = a.Category, onGround = a.OnGround, headingDeg = a.HeadingDeg, iasKt = a.IasKt, tasKt = a.TasKt, mach = a.Mach,
            selectedAltitudeFt = a.SelectedAltitudeFt, emergency = a.Emergency, source = a.Source,
        };

        private async Task PruneLoopAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                    var cutoff = DateTime.UtcNow - AircraftTimeout;
                    var acCutoff = DateTime.UtcNow - TimeSpan.FromMinutes(10);
                    foreach (var kv in _modeAc) if (kv.Value.LastSeenUtc < acCutoff) _modeAc.TryRemove(kv.Key, out _);
                    foreach (var kv in _aircraft)
                    {
                        if (kv.Value.LastSeenUtc < cutoff)
                        {
                            _aircraft.TryRemove(kv.Key, out _);
                            _broadcaster.Publish("adsb.removed", new { icao = kv.Key });
                            AircraftRemoved?.Invoke(kv.Key);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task AcceptSbsClientsAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var client = await _sbsListener!.AcceptTcpClientAsync();
                    _sbsClients.Add(client);
                }
            }
            catch (Exception) { /* listener stopped */ }
        }

        private void BroadcastSbs(Aircraft a, ModeSDecoder.ParsedMessage msg)
        {
            if (_sbsClients.IsEmpty) return;

            var now = DateTime.Now;
            var dateStr = now.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
            var timeStr = now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

            string transmissionType = msg.TypeCode switch
            {
                >= 1 and <= 4 when msg.DownlinkFormat is 17 or 18 => "1",
                >= 5 and <= 8 when msg.DownlinkFormat is 17 or 18 => "2",
                (>= 9 and <= 18 or >= 20 and <= 22) when msg.DownlinkFormat is 17 or 18 => "3",
                19 when msg.DownlinkFormat is 17 or 18 => "4",
                _ => msg.DownlinkFormat switch { 0 or 16 => "7", 4 or 20 => "5", 5 or 21 => "6", _ => "8" },
            };

            var fields = new[]
            {
                "MSG", transmissionType, "1", "1", a.Icao, "1",
                dateStr, timeStr, dateStr, timeStr,
                a.Callsign ?? "", a.AltitudeFt?.ToString(CultureInfo.InvariantCulture) ?? "",
                a.GroundSpeedKt?.ToString("F0", CultureInfo.InvariantCulture) ?? "",
                a.TrackDeg?.ToString("F0", CultureInfo.InvariantCulture) ?? "",
                a.Lat?.ToString("F5", CultureInfo.InvariantCulture) ?? "",
                a.Lon?.ToString("F5", CultureInfo.InvariantCulture) ?? "",
                a.VerticalRateFpm?.ToString(CultureInfo.InvariantCulture) ?? "",
                a.Squawk ?? "", a.Alert ? "-1" : "0", a.Emergency != null ? "-1" : "0", a.Spi ? "-1" : "0", a.OnGround == true ? "-1" : "0",
            };
            var line = string.Join(",", fields) + "\r\n";
            var payload = Encoding.ASCII.GetBytes(line);

            foreach (var client in _sbsClients.ToArray())
            {
                try
                {
                    if (!client.Connected) continue;
                    client.GetStream().Write(payload, 0, payload.Length);
                }
                catch { /* client disconnected - dropped from list lazily is fine for this use case */ }
            }
        }

        public void Dispose() => Stop();
    }
}
