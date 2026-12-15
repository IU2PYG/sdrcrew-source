using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Ais
{
    public class AisSettings
    {
        public int DeviceIndex { get; set; }
        public bool GainAuto { get; set; } = true;
        public int GainTenthsDb { get; set; } = 400;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
        /// <summary>Every message heard is also sent, as NMEA sentences in UDP packets, to this address (aggregators, OpenCPN, other programs).</summary>
        public bool NmeaUdpEnabled { get; set; }
        public string NmeaUdpHost { get; set; } = "127.0.0.1";
        public int NmeaUdpPort { get; set; } = 10110;
    }

    public class AisSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "ais_settings.json");
        private readonly object _lock = new();
        private AisSettings? _cached;

        public AisSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<AisSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    // first run: start from the dongle calibration of the SDR tab
                    var d = DongleDefaults.FromSpectrum();
                    _cached = new AisSettings { PpmError = d.PpmError, GainAuto = d.GainAuto, GainTenthsDb = d.GainTenthsDb };
                }
                return _cached;
            }
        }

        public void Save(AisSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    /// <summary>A vessel (or base station, or aid to navigation) as known from the AIS messages heard so far.</summary>
    public sealed class AisVessel
    {
        public int Mmsi { get; init; }
        public AisClass Class { get; set; }
        public string? Name { get; set; }
        public string? CallSign { get; set; }
        public string? Destination { get; set; }
        public int? ShipType { get; set; }
        public int? Imo { get; set; }
        public int? Length { get; set; }
        public int? Beam { get; set; }
        public double? DraughtM { get; set; }
        public int? NavStatus { get; set; }
        public int? AidType { get; set; }
        public int? EtaMonth { get; set; }
        public int? EtaDay { get; set; }
        public int? EtaHour { get; set; }
        public int? EtaMinute { get; set; }
        public double? RotDegMin { get; set; }
        public int? AltitudeM { get; set; }
        /// <summary>Name and static data come from the saved ship table, not from a message heard in this session.</summary>
        public bool FromArchive { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? SpeedKnots { get; set; }
        public double? CourseDeg { get; set; }
        public int? HeadingDeg { get; set; }
        public DateTime FirstSeen { get; init; } = DateTime.Now;
        public DateTime LastSeen { get; set; } = DateTime.Now;
        public DateTime? LastPositionAt { get; set; }
        public int MessageCount { get; set; }
        public char Channel { get; set; } = '?';
        public List<(double Lat, double Lon)> Trail { get; private set; } = new();

        public bool HasPosition => Latitude.HasValue && Longitude.HasValue;

        public AisVessel Snapshot()
        {
            var v = (AisVessel)MemberwiseClone();
            v.Trail = new List<(double Lat, double Lon)>(Trail);
            return v;
        }
    }

    /// <summary>
    /// AIS receiver: one dongle tuned between the two AIS channels (161.975 and 162.025 MHz), both demodulated at once.
    /// </summary>
    public class AisEngine : IDisposable
    {
        public const long CenterHz = 162_000_000;
        public const int SampleRate = 960_000;          // 960 kS/s: both channels fit, and it divides down to 48 kHz exactly
        private static readonly (double Hz, char Name)[] Channels = { (161_975_000, 'A'), (162_025_000, 'B') };
        private const int MaxTrailPoints = 60;
        private static readonly TimeSpan VesselTimeout = TimeSpan.FromMinutes(30);

        private readonly ConcurrentDictionary<int, AisVessel> _vessels = new();
        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private long _frames;
        private long _rejected;
        private double? _homeLat, _homeLon;
        // Diagnostic counters for the periodic AppLog summary (reset at every start).
        private long _bytesRead, _undecoded, _msgs, _posMsgs;
        private double _levelSum;
        private long _levelSamples;
        private readonly ConcurrentDictionary<int, int> _typeCounts = new();
        private int _rejectedLogged;

        public AisSettingsStore SettingsStore { get; } = new();
        public AisShipDb ShipDb { get; } = new();

        // ---- NMEA out: the sentences of every accepted message, shown in the tab and sent by UDP when the user asked for it
        private const int MaxNmeaLines = 50;
        private readonly object _nmeaLock = new();
        private readonly List<string> _nmeaLines = new();
        private int _nmeaSeq;
        private System.Net.Sockets.UdpClient? _udp;
        private System.Net.IPEndPoint? _udpTarget;
        private string _udpKey = "";
        public event Action<string>? NmeaProduced;

        /// <summary>The last sentences, oldest first.</summary>
        public IReadOnlyList<string> GetNmeaLines() { lock (_nmeaLock) return _nmeaLines.ToArray(); }

        private void EmitNmea(bool[] bits, char channel)
        {
            var sentences = AisNmea.Encode(bits, channel, _nmeaSeq);
            if (sentences.Count > 1) _nmeaSeq = (_nmeaSeq + 1) % 10;
            lock (_nmeaLock)
            {
                _nmeaLines.AddRange(sentences);
                if (_nmeaLines.Count > MaxNmeaLines) _nmeaLines.RemoveRange(0, _nmeaLines.Count - MaxNmeaLines);
            }
            foreach (var s in sentences) NmeaProduced?.Invoke(s);
            var st = SettingsStore.Load();
            if (!st.NmeaUdpEnabled) return;
            try
            {
                var key = st.NmeaUdpHost + ":" + st.NmeaUdpPort;
                if (_udp == null || key != _udpKey)
                {
                    _udp?.Dispose();
                    var ip = System.Net.IPAddress.TryParse(st.NmeaUdpHost.Trim(), out var parsed) ? parsed : System.Net.Dns.GetHostAddresses(st.NmeaUdpHost.Trim())[0];
                    _udpTarget = new System.Net.IPEndPoint(ip, st.NmeaUdpPort);
                    _udp = new System.Net.Sockets.UdpClient();
                    _udpKey = key;
                }
                foreach (var s in sentences)
                {
                    var data = Encoding.ASCII.GetBytes(s + "\r\n");
                    _udp.Send(data, data.Length, _udpTarget);
                }
            }
            catch (Exception ex)
            {
                _udp?.Dispose(); _udp = null;
                if (Interlocked.Increment(ref _udpErrors) <= 3) AppLog.Write("AIS", "uscita NMEA UDP: " + ex.Message);
            }
        }
        private int _udpErrors;
        private volatile Chain[] _chains = Array.Empty<Chain>();
        private readonly List<double> _cfos = new();
        private double _afcHz;

        /// <summary>
        /// Frequency error of the dongle found from the bursts themselves (all ships and both channels see the same one): the mixers are
        /// moved by it, so that a dongle with a wrong ppm setting still lands in the middle of the channel filter.
        /// </summary>
        public double FrequencyCorrectionHz => _afcHz;

        private void OnCfo(double hz)
        {
            _cfos.Add(hz);
            if (_cfos.Count > 9) _cfos.RemoveAt(0);
            if (_cfos.Count < 4) return;
            var sorted = _cfos.OrderBy(v => v).ToArray();
            var median = sorted[sorted.Length / 2];
            if (Math.Abs(median) < 800) return;
            _afcHz += median;
            foreach (var c in _chains) c.Retune(_afcHz);
            _cfos.Clear();
            AppLog.Write("AIS", $"correzione di frequenza: errore stimato {_afcHz:+0;-0} Hz (ppm del dongle da controllare)");
        }

        /// <summary>Signals strong enough to be tried as a message (both channels), whether or not they decoded.</summary>
        public long BurstsDetected => _chains.Sum(c => c.Bursts);

        public event Action<AisVessel>? VesselUpdated;
        public event Action<AisMessage>? MessageDecoded;
        public event Action? StatusChanged;

        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public long FramesDecoded => Interlocked.Read(ref _frames);
        /// <summary>Frames that passed the CRC but were thrown away as implausible (see AisDecoder.IsPlausible).</summary>
        public long RejectedCount => Interlocked.Read(ref _rejected);

        public void SetReceiverPosition(double? lat, double? lon) { _homeLat = lat; _homeLon = lon; }
        public string? LastError { get; private set; }

        public IReadOnlyList<AisVessel> GetVessels()
        {
            var cutoff = DateTime.Now - VesselTimeout;
            foreach (var kv in _vessels.Where(kv => kv.Value.LastSeen < cutoff).ToList()) _vessels.TryRemove(kv.Key, out _);
            return _vessels.Values.Select(v => v.Snapshot()).ToList();
        }

        public void ClearVessels() => _vessels.Clear();
        public int VesselCount => _vessels.Count;

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo AIS è già in esecuzione.", "The AIS module is already running."));
            DeviceIndex = deviceIndex;
            LastError = null;
            _frames = 0;
            _rejected = 0;
            _bytesRead = _undecoded = _msgs = _posMsgs = _levelSamples = 0;
            _levelSum = 0;
            _rejectedLogged = 0;
            _typeCounts.Clear();
            var st = SettingsStore.Load();
            AppLog.Write("AIS", $"avvio: dongle #{deviceIndex}, centro {CenterHz / 1e6:0.000} MHz, {SampleRate} S/s, " +
                $"guadagno {(st.GainAuto ? "automatico" : (st.GainTenthsDb / 10.0).ToString("0.0") + " dB")}, ppm {st.PpmError}, " +
                $"posizione ricevitore {(_homeLat is double la && _homeLon is double lo ? $"{la:0.000},{lo:0.000}" : "non impostata")}");
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client;
            _cts = new CancellationTokenSource();
            IsRunning = true;
            var token = _cts.Token;
            _ = Task.Run(() => ReadLoopAsync(client, token));
            StatusChanged?.Invoke();
        }

        public void Stop()
        {
            if (IsRunning) AppLog.Write("AIS", "arresto richiesto dall'utente");
            _cts?.Cancel();
            IsRunning = false;
            var client = _client;
            _client = null;
            try { client?.Dispose(); } catch { }
            StatusChanged?.Invoke();
        }

        private async Task ReadLoopAsync(TcpClient client, CancellationToken token)
        {
            var s = SettingsStore.Load();
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, SampleRate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, CenterHz);

                    var chains = Channels.Select(c => new Chain(c.Name, SampleRate, c.Hz - CenterHz, OnFrame, OnCfo)).ToArray();
                    _chains = chains;
                    _cfos.Clear(); _afcHz = 0;
                    var buffer = new byte[16384 * 2];
                    var lastStats = DateTime.UtcNow;
                    while (!token.IsCancellationRequested)
                    {
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        _bytesRead += buffer.Length;
                        // Rough signal level of the raw IQ (0 = dead dongle, ~127 = saturated): sampled sparsely, it is only a hint.
                        for (var i = 0; i < buffer.Length; i += 64) { _levelSum += Math.Abs(buffer[i] - 127.5); _levelSamples++; }
                        foreach (var chain in chains) chain.Process(buffer, buffer.Length / 2);
                        if (DateTime.UtcNow - lastStats >= TimeSpan.FromSeconds(30)) { lastStats = DateTime.UtcNow; LogStats(); }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (Exception ex) { LastError = ex.Message; AppLog.Write("AIS", "ERRORE: " + ex); }
            finally
            {
                LogStats();
                ShipDb.SaveIfDue(force: true);
                AppLog.Write("AIS", "ricezione terminata");
                IsRunning = false;
                StatusChanged?.Invoke();
            }
        }

        // One summary line per 30 s: enough to tell "dongle silent / no AIS heard / heard but rejected / decoded without position".
        private void LogStats()
        {
            ShipDb.SaveIfDue();
            var all = _vessels.Values.ToList();
            var level = _levelSamples > 0 ? _levelSum / _levelSamples : 0;
            var types = string.Join(",", _typeCounts.OrderBy(kv => kv.Key).Select(kv => $"t{kv.Key}={kv.Value}"));
            AppLog.Write("AIS", $"stato: IQ letti {_bytesRead / 1_000_000.0:0.0} MB, livello medio {level:0.0}/127, rumore canali [{string.Join("; ", _chains.Select(c => c.NoiseDb.ToString("0.0")))}] dB, burst rilevati {BurstsDetected}, frame CRC ok {FramesDecoded}, " +
                $"non decodificati {Interlocked.Read(ref _undecoded)}, scartati come implausibili {RejectedCount}, messaggi {Interlocked.Read(ref _msgs)} " +
                $"({Interlocked.Read(ref _posMsgs)} con posizione), tipi [{types}], natanti {all.Count} ({all.Count(v => v.HasPosition)} con posizione)");
        }

        private sealed class Chain
        {
            private readonly ChannelDownconverter _down;
            private readonly double _offsetHz;
            private readonly GmskDemodulator _demod = new(48000);
            private readonly float[] _re, _im;

            public void Retune(double errorHz) => _down.SetOffsetHz(_offsetHz + errorHz);

            public long Bursts => _demod.Bursts;
            public double NoiseDb => _demod.NoiseDb;

            public Chain(char name, int rate, double offsetHz, Action<bool[], char> onFrame, Action<double>? onCfo = null)
            {
                _offsetHz = offsetHz;
                // 960 kS/s -> /5 -> 192 kS/s -> /4 -> 48 kS/s, channel filter 10 kHz
                _down = new ChannelDownconverter(rate, offsetHz, boxcar: 5, firDecimation: 4, cutoffHz: 16_000, taps: 63);
                _re = new float[16384 / 20 + 4];
                _im = new float[16384 / 20 + 4];
                _demod.FrameDecoded += bits => { onCfo?.Invoke(_demod.LastCfoHz); onFrame(bits, name); };
            }

            public void Process(byte[] iq, int frames)
            {
                var n = _down.Process(iq, frames, _re, _im);
                _demod.Process(_re, _im, n);
            }
        }

        // a vessel heard for the first time in this session starts from what the ship table remembers of it
        private AisVessel NewVessel(int mmsi)
        {
            var v = new AisVessel { Mmsi = mmsi };
            var r = ShipDb.Find(mmsi);
            if (r != null)
            {
                v.Name = r.Name; v.CallSign = r.CallSign; v.ShipType = r.ShipType; v.Imo = r.Imo; v.Length = r.Length; v.Beam = r.Beam;
                v.Destination = r.Destination;
                v.FromArchive = !string.IsNullOrWhiteSpace(r.Name);
            }
            return v;
        }

        /// <summary>
        /// Feeds a made-up recording (a few ships on both channels, noise, carrier offsets) through the real receive chain, so that
        /// the receiver can be checked where there are no ships to hear. Returns how many messages were decoded.
        /// </summary>
        public async Task<int> RunSelfTestAsync(double lat, double lon, double dongleErrorHz = 0)
        {
            var before = FramesDecoded;
            await Task.Run(() =>
            {
                var iq = AisSelfTest.Generate(lat, lon, 25, dongleErrorHz);
                var chains = Channels.Select(c => new Chain(c.Name, SampleRate, c.Hz - CenterHz, OnFrame, OnCfo)).ToArray();
                _chains = chains; _cfos.Clear(); _afcHz = 0;
                var chunk = new byte[16384 * 2];
                for (var off = 0; off + chunk.Length <= iq.Length; off += chunk.Length)
                {
                    Buffer.BlockCopy(iq, off, chunk, 0, chunk.Length);
                    foreach (var chain in chains) chain.Process(chunk, chunk.Length / 2);
                }
            });
            return (int)(FramesDecoded - before);
        }

        public void InjectFrame(bool[] bits, char channel = 'A') => OnFrame(bits, channel);

        private void OnFrame(bool[] bits, char channel)
        {
            Interlocked.Increment(ref _frames);
            var msg = AisDecoder.Decode(bits, channel);
            if (msg == null) { Interlocked.Increment(ref _undecoded); return; }
            if (!AisDecoder.IsPlausible(msg, _homeLat, _homeLon))
            {
                Interlocked.Increment(ref _rejected);
                if (Interlocked.Increment(ref _rejectedLogged) <= 15)
                    AppLog.Write("AIS", $"scartato: tipo {msg.Type}, MMSI {msg.Mmsi}, canale {msg.Channel}, " +
                        $"{(msg.HasPosition ? $"pos {msg.Latitude:0.000},{msg.Longitude:0.000}" : "senza posizione")}, " +
                        $"velocità {(msg.SpeedKnots is double sp ? sp.ToString("0.0") + " kn" : "-")}");
                return;
            }
            Interlocked.Increment(ref _msgs);
            if (msg.HasPosition) Interlocked.Increment(ref _posMsgs);
            _typeCounts.AddOrUpdate(msg.Type, 1, (_, n) => n + 1);
            if (Interlocked.Read(ref _msgs) == 1) AppLog.Write("AIS", $"primo messaggio valido: tipo {msg.Type}, MMSI {msg.Mmsi}");
            MessageDecoded?.Invoke(msg);
            EmitNmea(bits, channel);
            if (msg.Mmsi == 0) return;

            var v = _vessels.GetOrAdd(msg.Mmsi, NewVessel);
            lock (v)
            {
                v.LastSeen = msg.Time;
                v.MessageCount++;
                v.Channel = msg.Channel;
                if (msg.Class != AisClass.Other) v.Class = msg.Class;
                if (!string.IsNullOrWhiteSpace(msg.Name)) v.Name = msg.Name;
                if (!string.IsNullOrWhiteSpace(msg.CallSign)) v.CallSign = msg.CallSign;
                if (!string.IsNullOrWhiteSpace(msg.Destination)) v.Destination = msg.Destination;
                if (msg.ShipType is > 0) v.ShipType = msg.ShipType;
                if (msg.Imo is > 0) v.Imo = msg.Imo;
                if (msg.ToBow.HasValue && msg.ToStern.HasValue && msg.ToBow + msg.ToStern > 0) v.Length = msg.ToBow + msg.ToStern;
                if (msg.ToPort.HasValue && msg.ToStarboard.HasValue && msg.ToPort + msg.ToStarboard > 0) v.Beam = msg.ToPort + msg.ToStarboard;
                if (msg.DraughtM is > 0) v.DraughtM = msg.DraughtM;
                if (msg.NavStatus.HasValue) v.NavStatus = msg.NavStatus;
                if (msg.AidType.HasValue) v.AidType = msg.AidType;
                if (msg.EtaMonth.HasValue || msg.EtaDay.HasValue || msg.EtaHour.HasValue)
                { v.EtaMonth = msg.EtaMonth; v.EtaDay = msg.EtaDay; v.EtaHour = msg.EtaHour; v.EtaMinute = msg.EtaMinute; }
                if (msg.RotDegMin.HasValue) v.RotDegMin = msg.RotDegMin;
                if (msg.AltitudeM.HasValue) v.AltitudeM = msg.AltitudeM;
                var staticData = !string.IsNullOrWhiteSpace(msg.Name) || !string.IsNullOrWhiteSpace(msg.CallSign) || msg.ShipType is > 0;
                if (staticData) { v.FromArchive = false; if (!AisSelfTest.IsFake(v.Mmsi)) ShipDb.Learn(v); }
                if (msg.HasPosition)
                {
                    v.Latitude = msg.Latitude; v.Longitude = msg.Longitude;
                    v.SpeedKnots = msg.SpeedKnots; v.CourseDeg = msg.CourseDeg; v.HeadingDeg = msg.HeadingDeg;
                    v.LastPositionAt = msg.Time;
                    var last = v.Trail.Count > 0 ? v.Trail[^1] : default;
                    if (v.Trail.Count == 0 || Math.Abs(last.Lat - msg.Latitude!.Value) > 1e-4 || Math.Abs(last.Lon - msg.Longitude!.Value) > 1e-4)
                    {
                        v.Trail.Add((msg.Latitude!.Value, msg.Longitude!.Value));
                        if (v.Trail.Count > MaxTrailPoints) v.Trail.RemoveAt(0);
                    }
                }
            }
            VesselUpdated?.Invoke(v.Snapshot());
        }

        public void Dispose() => Stop();
    }
}
