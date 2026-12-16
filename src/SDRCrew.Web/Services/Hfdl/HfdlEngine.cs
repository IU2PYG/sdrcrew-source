using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Hfdl
{
    /// <summary>One HFDL channel group the dongle can take in at once (all of them lie within ~200 kHz).</summary>
    public record HfdlBand(string Name, double[] FreqsKHz)
    {
        public double CenterKHz => (FreqsKHz.Min() + FreqsKHz.Max()) / 2;

        /// <summary>The HFDL frequency plan (ICAO / ARINC, as in the bundled system table), grouped into the aeronautical HF bands.</summary>
        public static readonly IReadOnlyList<HfdlBand> All = new[]
        {
            new HfdlBand("3 MHz (2941 – 3016)", new[] { 2941.0, 2944, 2986, 2992, 2998, 3007, 3016 }),
            new HfdlBand("3.5 MHz (3455 – 3497)", new[] { 3455.0, 3497 }),
            new HfdlBand("4.6 MHz (4654 – 4687)", new[] { 4654.0, 4660, 4681, 4687 }),
            new HfdlBand("5.5 MHz (5451 – 5655)", new[] { 5451.0, 5502, 5508, 5514, 5529, 5538, 5544, 5547, 5583, 5589, 5622, 5652, 5655 }),
            new HfdlBand("6.5 MHz (6529 – 6712)", new[] { 6529.0, 6532, 6535, 6559, 6565, 6589, 6596, 6619, 6628, 6646, 6652, 6661, 6712 }),
            new HfdlBand("8.9 MHz (8825 – 8977)", new[] { 8825.0, 8834, 8843, 8885, 8886, 8894, 8912, 8921, 8927, 8936, 8939, 8942, 8948, 8957, 8977 }),
            new HfdlBand("10 MHz (10027 – 10093)", new[] { 10027.0, 10030, 10060, 10063, 10066, 10081, 10084, 10087, 10093 }),
            new HfdlBand("11 MHz (11184 – 11387)", new[] { 11184.0, 11306, 11312, 11318, 11321, 11327, 11348, 11354, 11384, 11387 }),
            new HfdlBand("13 MHz (13264 – 13351)", new[] { 13264.0, 13270, 13276, 13303, 13312, 13315, 13321, 13324, 13342, 13351 }),
            new HfdlBand("15 MHz (15025)", new[] { 15025.0 }),
            new HfdlBand("18 MHz (17901 – 17985)", new[] { 17901.0, 17912, 17916, 17919, 17922, 17928, 17934, 17958, 17967, 17985 }),
            new HfdlBand("22 MHz (21928 – 21997)", new[] { 21928.0, 21931, 21934, 21937, 21949, 21955, 21982, 21990, 21997 }),
        };
    }

    public class HfdlSettings
    {
        public int DeviceIndex { get; set; }
        public int BandIndex { get; set; } = 5;        // 8.9 MHz: busiest band in Europe in the evening
        public bool GainAuto { get; set; }
        public int GainTenthsDb { get; set; } = 364;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
        /// <summary>0 = tuner (V3/V4 with the built-in upconverter), 1 = direct sampling I, 2 = direct sampling Q.</summary>
        public int DirectSamplingMode { get; set; } = 1;
    }

    public class HfdlSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "hfdl_settings.json");
        private readonly object _lock = new();
        private HfdlSettings? _cached;

        public HfdlSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<HfdlSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    var d = DongleDefaults.FromSpectrum();
                    var sw = new SpectrumSettingsStore().Load();
                    _cached = new HfdlSettings { PpmError = d.PpmError, DirectSamplingMode = sw.DirectSamplingMode };
                }
                return _cached;
            }
        }

        public void Save(HfdlSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    /// <summary>One decoded HFDL frame (ground station or aircraft transmission), reduced to what the tab shows.</summary>
    public sealed class HfdlMessage
    {
        public DateTime TimeUtc { get; init; }
        public double FrequencyKHz { get; init; }
        public int BitRate { get; init; }
        public double? SigLevel { get; init; }
        public double? NoiseLevel { get; init; }
        public string SrcType { get; init; } = "";
        public int? SrcId { get; init; }
        public string SrcName { get; init; } = "";
        public string DstType { get; init; } = "";
        public int? DstId { get; init; }
        public string DstName { get; init; } = "";
        public string Icao { get; init; } = "";
        public string Type { get; init; } = "";
        public string Summary { get; init; } = "";
        public string AcarsText { get; init; } = "";
        public double? Latitude { get; init; }
        public double? Longitude { get; init; }
        public string Flight { get; init; } = "";
        public string Registration { get; init; } = "";
        public string Raw { get; init; } = "";

        public bool FromAircraft => SrcType.StartsWith("Aircraft", StringComparison.OrdinalIgnoreCase);
        public bool HasPosition => Latitude.HasValue && Longitude.HasValue;
    }

    /// <summary>
    /// HFDL (High Frequency Data Link, the HF data link of airliners on 3-22 MHz), entirely native: the dongle's IQ for one band is split into the channels of the frequency plan, each channel is
    /// taken to baseband and read by a HfdlSyncReceiver (the signal chain of dumphfdl: symbol synchroniser, Costas loop, equalizer trained on the probe symbols, search of the A and M1 sequences; then PSK demodulation, Viterbi, CRC); the squitters
    /// and message PDUs found are shown as HfdlMessage objects. No other program is started.
    /// </summary>
    public class HfdlEngine : IDisposable
    {
        private const int SampleRate = 300_000;
        private const double CarrierOffsetHz = 1440;            // the HFDL sub-carrier lies 1440 Hz above the dial frequency

        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private long _frames;
        private volatile float _level;
        private readonly List<Channel> _channels = new();

        private sealed class Channel
        {
            public double FreqKHz; public Dsp.ChannelDownconverter Down = null!; public Native.HfdlSyncReceiver Rx = null!;
            public float[] Re = Array.Empty<float>(), Im = Array.Empty<float>();
        }

        public HfdlSettingsStore SettingsStore { get; } = new();
        public event Action<HfdlMessage>? MessageDecoded;
        public event Action? StatusChanged;
        public event Action<string>? LogLine;

        public static bool IsAvailable => true;
        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public long FrameCount => Interlocked.Read(ref _frames);
        public int AircraftCount => _aircraftSeen.Count;
        public float Level => _level;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _aircraftSeen = new();

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo HFDL è già in esecuzione.", "The HFDL module is already running."));
            DeviceIndex = deviceIndex; LastError = null; _frames = 0; _aircraftSeen.Clear();
            Native.HfdlSystable.LoadDefault();
            var s = SettingsStore.Load();
            var band = HfdlBand.All[Math.Clamp(s.BandIndex, 0, HfdlBand.All.Count - 1)];
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client;

            // the channels that fit in the dongle's passband (the plan is up to 200 kHz wide)
            var freqs = band.FreqsKHz.Where(f => Math.Abs(f - band.CenterKHz) <= SampleRate / 2000.0 - 8).ToArray();
            _channels.Clear();
            foreach (var f in freqs)
            {
                var offset = (f - band.CenterKHz) * 1000 + CarrierOffsetHz;
                var down = new Dsp.ChannelDownconverter(SampleRate, offset, boxcar: 20, firDecimation: 2, cutoffHz: 2200, taps: 63);
                var rx = new Native.HfdlSyncReceiver(down.OutputRate);
                var ch = new Channel { FreqKHz = f, Down = down, Rx = rx, Re = new float[32768 / 40 + 8], Im = new float[32768 / 40 + 8] };
                rx.BurstReceived += b => OnBurst(ch, b);
                _channels.Add(ch);
            }
            _cts = new CancellationTokenSource();
            IsRunning = true;
            var token = _cts.Token;
            _ = Task.Run(() => FeedAsync(client, s, band, token));
            StatusChanged?.Invoke();
        }

        public void Stop()
        {
            _cts?.Cancel();
            IsRunning = false;
            var client = _client; _client = null;
            try { client?.Dispose(); } catch { }
            StatusChanged?.Invoke();
        }

        private async Task FeedAsync(TcpClient client, HfdlSettings s, HfdlBand band, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, SampleRate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, s.DirectSamplingMode);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, (long)Math.Round(band.CenterKHz * 1000));

                    var buffer = new byte[65536];                  // 32768 IQ pairs
                    var frames = buffer.Length / 2;
                    var chans = _channels.ToArray();
                    while (!token.IsCancellationRequested)
                    {
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        float peak = 0;
                        for (var i = 0; i < buffer.Length - 1; i += 16) { var m = Math.Max(Math.Abs(buffer[i] - 127.5f), Math.Abs(buffer[i + 1] - 127.5f)); if (m > peak) peak = m; }
                        _level = Math.Min(peak / 127.5f * 2, 1f);
                        Parallel.ForEach(chans, ch =>
                        {
                            var n = ch.Down.Process(buffer, frames, ch.Re, ch.Im);
                            ch.Rx.Process(ch.Re.AsSpan(0, n), ch.Im.AsSpan(0, n));
                        });
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (Exception ex) { LastError = ex.Message; }
            finally
            {
                IsRunning = false;
                StatusChanged?.Invoke();
            }
        }

        private void OnBurst(Channel ch, Native.HfdlBurst b)
        {
            var f = Native.HfdlFrames.Parse(b.Octets); if (f == null) return;
            var m = ToMessage(f, ch.FreqKHz, b);
            Interlocked.Increment(ref _frames);
            MessageDecoded?.Invoke(m);
        }

        /// <summary>A burst that was read -> the message the tab shows.</summary>
        public static HfdlMessage ToMessage(Native.HfdlFrame f, double freqKHz, Native.HfdlBurst b)
        {
            string gs = Native.HfdlSystable.NameOf(f.GroundStationId);
            string ac = f.AircraftIds.Count == 0 ? "" : string.Join(", ", f.AircraftIds.Select(a => a == 255 ? Loc.T("tutti", "all") : a.ToString()));
            var type = f.Kind == "SPDU" ? "Squitter" : f.Lpdus.Count == 0 ? "MPDU" : string.Join(", ", f.Lpdus.Select(l => l.TypeName).Distinct());
            var summary = f.Kind == "SPDU" ? Loc.T("Segnale di una stazione a terra", "Ground station beacon") + ": " + f.Summary : f.Summary;
            // what the data units carried: the network layer PDU (position, flight), the ACARS block, the ICAO address
            var withNet = f.Lpdus.FirstOrDefault(l => l.HfnpduType.Length > 0 && l.CrcOk);
            var withPos = f.Lpdus.FirstOrDefault(l => l.Latitude.HasValue);
            var withAcars = f.Lpdus.FirstOrDefault(l => l.Acars != null);
            var icao = f.Lpdus.Select(l => l.Icao).FirstOrDefault(x => x.Length > 0) ?? "";
            if (withAcars != null) { type = "ACARS"; summary = (withAcars.Acars!.Registration.Length > 0 ? withAcars.Acars.Registration + " · " : "") + Loc.T("etichetta", "label") + " " + withAcars.Acars.Label; }
            else if (withNet != null) { type = withNet.HfnpduType; summary = withNet.HfnpduType + (withPos != null ? $" · {withPos.Latitude:0.000}, {withPos.Longitude:0.000}" : ""); }
            return new HfdlMessage
            {
                Icao = icao, Flight = withNet?.FlightId ?? withAcars?.FlightId ?? "", Registration = withAcars?.Acars?.Registration ?? "", AcarsText = withAcars?.Acars?.Text ?? "",
                Latitude = withPos?.Latitude, Longitude = withPos?.Longitude,
                TimeUtc = DateTime.UtcNow, FrequencyKHz = freqKHz, BitRate = b.BitRate, SigLevel = b.SnrDb,
                SrcType = f.Uplink ? "Ground station" : "Aircraft", SrcId = f.Uplink ? f.GroundStationId : f.AircraftIds.FirstOrDefault(), SrcName = f.Uplink ? gs : (f.AircraftIds.Count > 0 ? (icao.Length > 0 ? icao : "Aircraft " + f.AircraftIds[0]) : ""),
                DstType = f.Kind == "SPDU" ? "" : f.Uplink ? "Aircraft" : "Ground station", DstId = f.Kind == "SPDU" ? null : f.Uplink ? f.AircraftIds.FirstOrDefault() : f.GroundStationId, DstName = f.Kind == "SPDU" ? "" : f.Uplink ? (icao.Length > 0 ? icao : ac) : gs,
                Type = type, Summary = summary, Raw = Convert.ToHexString(b.Octets.AsSpan(0, Math.Min(b.Octets.Length, 80))),
            };
        }

        /// <summary>One line of dumphfdl's JSON output -> message (null for anything else).</summary>
        public static HfdlMessage? Parse(string line)
        {
            if (line.Length == 0 || line[0] != '{') return null;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("hfdl", out var h)) return null;
                var t = h.TryGetProperty("t", out var tt) ? DateTimeOffset.FromUnixTimeSeconds(tt.TryGetProperty("sec", out var sec) ? sec.GetInt64() : 0).UtcDateTime : DateTime.UtcNow;
                (string Type, int? Id, string Name, string Icao) Station(string key)
                {
                    // src / dst sit inside the frame body ("lpdu" or "spdu"), not at the top level
                    JsonElement e;
                    if (h.TryGetProperty("lpdu", out var lp) && lp.TryGetProperty(key, out e)) { }
                    else if (h.TryGetProperty("spdu", out var sp0) && sp0.TryGetProperty(key, out e)) { }
                    else if (!h.TryGetProperty(key, out e)) return ("", null, "", "");
                    var type = e.TryGetProperty("type", out var ty) ? ty.GetString() ?? "" : "";
                    int? id = e.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt32() : null;
                    var name = e.TryGetProperty("name", out var n) ? n.GetString() ?? "" : (e.TryGetProperty("gs", out var g) && g.TryGetProperty("name", out var gn) ? gn.GetString() ?? "" : "");
                    var icao = e.TryGetProperty("ac_info", out var ai) && ai.TryGetProperty("icao", out var ic) ? ic.GetString() ?? "" : "";
                    return (type, id, name, icao);
                }
                var src = Station("src"); var dst = Station("dst");
                double? lat = null, lon = null; var acars = ""; var flight = ""; var type2 = ""; var summary = ""; var reg = "";
                Describe(h, ref type2, ref summary, ref acars, ref flight, ref lat, ref lon, ref reg);
                return new HfdlMessage
                {
                    TimeUtc = t,
                    FrequencyKHz = h.TryGetProperty("freq", out var f) ? f.GetDouble() / 1000.0 : 0,
                    BitRate = h.TryGetProperty("bit_rate", out var br) ? br.GetInt32() : 0,
                    SigLevel = h.TryGetProperty("sig_level", out var sl) ? sl.GetDouble() : null,
                    NoiseLevel = h.TryGetProperty("noise_level", out var nl) ? nl.GetDouble() : null,
                    SrcType = src.Type, SrcId = src.Id, SrcName = src.Name, DstType = dst.Type, DstId = dst.Id, DstName = dst.Name,
                    Icao = src.Icao.Length > 0 ? src.Icao : dst.Icao.Length > 0 ? dst.Icao : LpduIcao(h),
                    Type = type2, Summary = summary, AcarsText = acars, Flight = flight, Registration = reg, Latitude = lat, Longitude = lon, Raw = line,
                };
            }
            catch { return null; }
        }

        // ICAO address given directly in the logon / logoff LPDUs ("ac_info" next to src / dst)
        private static string LpduIcao(JsonElement h) =>
            h.TryGetProperty("lpdu", out var l) && l.TryGetProperty("ac_info", out var ai) && ai.TryGetProperty("icao", out var ic) ? ic.GetString() ?? "" : "";

        // Frame body: lpdu (link layer) or spdu (squitter); inside, an HFNPDU that may carry an ACARS message or a position report.
        private static void Describe(JsonElement h, ref string type, ref string summary, ref string acars, ref string flight, ref double? lat, ref double? lon, ref string registration)
        {
            if (h.TryGetProperty("spdu", out var sp))
            {
                type = "Squitter";
                summary = Loc.T("Segnale di una stazione a terra", "Ground station beacon");
                // the other ground stations announced in it, with their active channels
                if (sp.TryGetProperty("gs_status", out var gss))
                {
                    var parts = new List<string>();
                    foreach (var g in gss.EnumerateArray())
                    {
                        var nm = g.TryGetProperty("gs", out var gg) && gg.TryGetProperty("name", out var gn) ? gn.GetString() ?? "" : "";
                        var fr = g.TryGetProperty("freqs", out var ff) ? string.Join("/", ff.EnumerateArray().Select(x => x.TryGetProperty("freq", out var q) ? q.GetDouble().ToString("0", CultureInfo.InvariantCulture) : "")) : "";
                        parts.Add($"{nm} ({fr} kHz)");
                    }
                    if (parts.Count > 0) summary += ": " + string.Join(" · ", parts);
                }
                return;
            }
            if (!h.TryGetProperty("lpdu", out var l)) return;
            type = l.TryGetProperty("type", out var lt) && lt.TryGetProperty("name", out var ltn) ? ltn.GetString() ?? "" : "LPDU";
            summary = type;
            if (l.TryGetProperty("hfnpdu", out var n))
            {
                var nt = n.TryGetProperty("type", out var ntt) && ntt.TryGetProperty("name", out var ntn) ? ntn.GetString() ?? "" : "";
                if (nt.Length > 0) { type = nt; summary = nt; }
                if (n.TryGetProperty("flight_id", out var fl)) flight = fl.GetString() ?? "";
                if (n.TryGetProperty("pos", out var pos) && pos.TryGetProperty("lat", out var la) && pos.TryGetProperty("lon", out var lo)) { lat = la.GetDouble(); lon = lo.GetDouble(); summary += $" · {lat:0.000}, {lon:0.000}"; }
                if (n.TryGetProperty("acars", out var ac))
                {
                    if (ac.TryGetProperty("reg", out var reg)) { registration = (reg.GetString() ?? "").Trim('.'); summary += " · " + registration; }
                    if (ac.TryGetProperty("flight", out var fn)) flight = fn.GetString() ?? flight;
                    if (ac.TryGetProperty("msg_text", out var txt)) acars = txt.GetString() ?? "";
                    type = "ACARS";
                }
            }
        }

        public void Dispose() => Stop();
    }
}
