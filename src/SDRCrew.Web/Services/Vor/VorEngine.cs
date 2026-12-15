using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Vor
{
    public class VorSettings
    {
        public int DeviceIndex { get; set; }
        public bool GainAuto { get; set; } = true;
        public int GainTenthsDb { get; set; } = 400;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
        public double FrequencyMHz { get; set; } = 112.0;
    }

    public class VorSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "vor_settings.json");
        private readonly object _lock = new();
        private VorSettings? _cached;

        public VorSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<VorSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    var d = DongleDefaults.FromSpectrum();
                    _cached = new VorSettings { PpmError = d.PpmError, GainAuto = d.GainAuto, GainTenthsDb = d.GainTenthsDb };
                }
                return _cached;
            }
        }

        public void Save(VorSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    /// <summary>A navigation channel found by the band search.</summary>
    public sealed class NavStation
    {
        public double Mhz { get; init; }
        public double CarrierToNoiseDb { get; init; }
        public NavSignal Kind { get; set; }
        public string Ident { get; set; } = "";
        public double? RadialDeg { get; set; }
        public double DdmPercent { get; set; }
    }

    /// <summary>
    /// VOR / ILS localizer receiver on a dongle: listens to one channel (frequency chosen by the user) and measures it every second, or
    /// searches the whole 108-118 MHz band for carriers and looks at each one.
    /// </summary>
    public sealed class VorEngine : IDisposable
    {
        private const int ScanRate = 2_400_000;
        private const int Chunk = VorIlsReceiver.InputRate / 10 * 2;     // 0.1 s of IQ bytes

        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private readonly VorIlsReceiver _rx = new();
        private volatile bool _retune, _scanRequested;
        private double _freqMhz;

        public VorSettingsStore SettingsStore { get; } = new();
        public bool IsRunning { get; private set; }
        public bool IsScanning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public NavReport? LastReport { get; private set; }
        public List<NavStation> Stations { get; private set; } = new();

        public event Action<NavReport>? ReportUpdated;
        public event Action<string>? ScanProgress;
        public event Action? ScanFinished;
        public event Action? StatusChanged;

        public VorEngine() { _rx.Report += r => { LastReport = r; ReportUpdated?.Invoke(r); }; }

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo VOR/ILS è già in esecuzione.", "The VOR/ILS module is already running."));
            DeviceIndex = deviceIndex; LastError = null;
            var st = SettingsStore.Load();
            _freqMhz = st.FrequencyMHz;
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client; _cts = new CancellationTokenSource(); IsRunning = true;
            var token = _cts.Token;
            _ = Task.Run(() => ReadLoopAsync(client, token));
            StatusChanged?.Invoke();
        }

        public void Stop()
        {
            _cts?.Cancel(); IsRunning = false;
            var c = _client; _client = null;
            try { c?.Dispose(); } catch { }
            StatusChanged?.Invoke();
        }

        /// <summary>Listens to another channel (MHz).</summary>
        public void Tune(double mhz)
        {
            _freqMhz = mhz;
            var st = SettingsStore.Load(); st.FrequencyMHz = mhz; SettingsStore.Save(st);
            _retune = true;
        }

        /// <summary>Searches the band for navigation carriers (takes about half a minute).</summary>
        public void StartScan() { if (IsRunning && !IsScanning) _scanRequested = true; }

        private void Setup(NetworkStream stream, int rate)
        {
            var s = SettingsStore.Load();
            RtlTcp.Send(stream, RtlTcp.CmdSampleRate, rate);
            RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
            if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
            RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
            RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
            RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
        }

        private void TuneNarrow(NetworkStream stream)
        {
            RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, (long)Math.Round(_freqMhz * 1e6) - VorIlsReceiver.OffsetHz);
            _rx.Reset();
        }

        private async Task ReadLoopAsync(TcpClient client, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    Setup(stream, VorIlsReceiver.InputRate);
                    TuneNarrow(stream);
                    var buffer = new byte[Chunk];
                    while (!token.IsCancellationRequested)
                    {
                        if (_scanRequested)
                        {
                            _scanRequested = false;
                            await ScanAsync(stream, token);
                            Setup(stream, VorIlsReceiver.InputRate);
                            TuneNarrow(stream);
                            continue;
                        }
                        if (_retune) { _retune = false; TuneNarrow(stream); }
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        _rx.Process(buffer, buffer.Length / 2);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (Exception ex) { LastError = ex.Message; AppLog.Write("VOR", "ERRORE: " + ex); }
            finally { IsRunning = false; IsScanning = false; StatusChanged?.Invoke(); }
        }

        // ---------------------------------------------------------------------------------------------------------
        private async Task ScanAsync(NetworkStream stream, CancellationToken token)
        {
            IsScanning = true; StatusChanged?.Invoke();
            try
            {
                ScanProgress?.Invoke(Loc.T("Ricerca delle portanti nella banda 108-118 MHz…", "Searching the 108-118 MHz band for carriers…"));
                Setup(stream, ScanRate);
                var found = new List<NavStation>();
                const int fft = 4096;
                var window = new double[fft];
                for (var i = 0; i < fft; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (fft - 1));
                var chunk = new byte[fft * 2 * 16];
                var centres = Enumerable.Range(0, 9).Select(k => 108.8 + 1.2 * k).ToArray();
                foreach (var c in centres)
                {
                    token.ThrowIfCancellationRequested();
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, (long)Math.Round(c * 1e6));
                    var warm = new byte[ScanRate / 10 * 2];
                    await RtlTcp.ReadExactAsync(stream, warm, token);          // let the tuner settle, throw the samples away
                    var power = new double[fft];
                    var buf = new Complex[fft];
                    var blocks = 0;
                    for (var rep = 0; rep < 14; rep++)
                    {
                        await RtlTcp.ReadExactAsync(stream, chunk, token);
                        for (var b = 0; b < 16; b++)
                        {
                            for (var i = 0; i < fft; i++)
                                buf[i] = new Complex((chunk[(b * fft + i) * 2] - 127.5) / 127.5 * window[i], (chunk[(b * fft + i) * 2 + 1] - 127.5) / 127.5 * window[i]);
                            Fft.Forward(buf);
                            for (var i = 0; i < fft; i++) power[i] += buf[i].Real * buf[i].Real + buf[i].Imaginary * buf[i].Imaginary;
                            blocks++;
                        }
                    }
                    found.AddRange(FindCarriers(power, ScanRate, c));
                    ScanProgress?.Invoke(Loc.T($"Ricerca… {c + 0.8:0.0} MHz, {found.Count} portanti", $"Searching… {c + 0.8:0.0} MHz, {found.Count} carriers"));
                }
                // the same channel can be seen from two windows: keep the stronger
                found = found.GroupBy(s => s.Mhz).Select(g => g.OrderByDescending(s => s.CarrierToNoiseDb).First()).OrderBy(s => s.Mhz).ToList();
                Stations = found;
                ScanFinished?.Invoke();

                // look at each carrier for a few seconds: VOR, localizer or something else (and the identification when it comes)
                Setup(stream, VorIlsReceiver.InputRate);
                var buffer = new byte[Chunk];
                var i2 = 0;
                foreach (var s in found.ToList())
                {
                    token.ThrowIfCancellationRequested();
                    i2++;
                    ScanProgress?.Invoke(Loc.T($"Controllo {s.Mhz:0.00} MHz ({i2}/{found.Count})…", $"Checking {s.Mhz:0.00} MHz ({i2}/{found.Count})…"));
                    _freqMhz = s.Mhz;
                    TuneNarrow(stream);
                    NavReport? last = null;
                    void Keep(NavReport r) => last = r;
                    _rx.Report += Keep;
                    try
                    {
                        for (var blk = 0; blk < 35; blk++)      // 3.5 s: two full reports
                        {
                            await RtlTcp.ReadExactAsync(stream, buffer, token);
                            _rx.Process(buffer, buffer.Length / 2);
                        }
                    }
                    finally { _rx.Report -= Keep; }
                    if (last != null) { s.Kind = last.Kind; s.RadialDeg = last.RadialDeg; s.DdmPercent = last.DdmPercent; s.Ident = last.Ident; }
                    ScanFinished?.Invoke();
                }
                _freqMhz = SettingsStore.Load().FrequencyMHz;
                ScanProgress?.Invoke(Loc.T($"Fatto: {found.Count(s => s.Kind != NavSignal.None)} stazioni di navigazione su {found.Count} portanti.", $"Done: {found.Count(s => s.Kind != NavSignal.None)} navigation stations out of {found.Count} carriers."));
            }
            finally { IsScanning = false; StatusChanged?.Invoke(); }
        }

        /// <summary>
        /// The 50 kHz channels of the band with a carrier in an averaged power spectrum (FFT order) of a capture centred on `centreMhz`:
        /// the channels inside the flat part of the dongle's passband and away from its DC spike, whose peak stands well above the noise around.
        /// </summary>
        public static List<NavStation> FindCarriers(double[] power, int sampleRate, double centreMhz)
        {
            var found = new List<NavStation>();
            var fft = power.Length;
            var binHz = sampleRate / (double)fft;
            double At(double hz) { var idx = (int)Math.Round(hz / binHz); return power[((idx % fft) + fft) % fft]; }
            for (var ch = (int)Math.Ceiling((centreMhz - 0.8) / 0.05); ch <= (int)Math.Floor((centreMhz + 0.8) / 0.05); ch++)
            {
                var f = Math.Round(ch * 0.05, 2);
                if (f < 108.0 - 1e-6 || f > 117.95 + 1e-6) continue;
                var off = (f - centreMhz) * 1e6;
                if (Math.Abs(off) < 12_000) continue;
                double peak = 0;
                for (var d = -2500.0; d <= 2500.0; d += binHz) peak = Math.Max(peak, At(off + d));
                var neighbours = new List<double>();
                for (var d = -40_000.0; d <= 40_000.0; d += binHz) if (Math.Abs(d) > 9_000) neighbours.Add(At(off + d));
                neighbours.Sort();
                var noise = neighbours[neighbours.Count / 2] + 1e-12;
                var cn = 10 * Math.Log10(peak / noise);
                if (cn > 9) found.Add(new NavStation { Mhz = f, CarrierToNoiseDb = cn });
            }
            return found;
        }

        public void Dispose() => Stop();
    }
}
