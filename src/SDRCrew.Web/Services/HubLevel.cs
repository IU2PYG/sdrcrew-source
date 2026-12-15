using System;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// What the dongle's hub sees on the air right now, measured on the IQ it forwards to whichever module is connected
    /// (so it works for every tab, including the ones that hand the IQ to an external decoder). Levels are in dB relative to
    /// the ADC's full scale; the tuner/gain state travels with them so a tab can turn them into an (estimated) dBm.
    /// </summary>
    public sealed record HubReading(double ChannelDbfs, double TotalDbfs, long CenterHz, int SampleRate,
        bool GainAuto, int GainTenthsDb, int DirectSampling, DateTime AtUtc, double DigitalGainDb = 0, float[]? Spectrum = null)
    {
        /// <summary>Spectrum = power (dBFS, same correction as the levels above) of <see cref="HubLevelMeter.Groups"/> equal slices of the passband, lowest frequency first.</summary>
        public const int SpectrumGroups = 128;

        /// <summary>Level of a 25 kHz channel that sits <paramref name="offsetHz"/> away from the dongle's centre (tabs that tune the dongle off the channel to keep
        /// the DC spike away and shift the channel back in software). Falls back to the centre channel when the spectrum is not there.</summary>
        public double ChannelDbfsAt(double offsetHz)
        {
            if (Spectrum is not { Length: SpectrumGroups } sp || SampleRate <= 0 || Math.Abs(offsetHz) < 1) return ChannelDbfs;
            double width = SampleRate / (double)SpectrumGroups, lo = offsetHz - 12_500, hi = offsetHz + 12_500, sum = 0;
            for (var g = 0; g < SpectrumGroups; g++)
            {
                var gLo = (g - SpectrumGroups / 2) * width;
                var overlap = Math.Min(hi, gLo + width) - Math.Max(lo, gLo);
                if (overlap > 0) sum += Math.Pow(10, sp[g] / 10.0) * (overlap / width);
            }
            return sum > 0 ? 10 * Math.Log10(sum) : ChannelDbfs;
        }

        // DigitalGainDb: the servers of the RSP, the Perseus and the SoapySDR receivers keep the stream at a fixed level with a slow digital gain, so the
        // level a client measures on the stream says nothing about the signal; the levels above are already corrected for it (they are those of the receiver's
        // own output), and this is the correction itself, for a client that measures the stream on its own (the SDR tab's S-meter) and has to take it off.
        public string ToLine() => string.Create(CultureInfo.InvariantCulture,
            $"LEVEL {ChannelDbfs:0.0} {TotalDbfs:0.0} {CenterHz} {SampleRate} {(GainAuto ? 1 : 0)} {GainTenthsDb} {DirectSampling} {DigitalGainDb:0.0}")
            + (Spectrum is { } sp ? " " + string.Join(",", Array.ConvertAll(sp, v => v.ToString("0.0", CultureInfo.InvariantCulture))) : "");

        public static HubReading? FromLine(string line)
        {
            var p = line.Split(' ');
            if (p.Length < 8 || p[0] != "LEVEL") return null;
            var c = CultureInfo.InvariantCulture;
            if (!double.TryParse(p[1], NumberStyles.Float, c, out var chan) || !double.TryParse(p[2], NumberStyles.Float, c, out var total)
                || !long.TryParse(p[3], NumberStyles.Integer, c, out var center) || !int.TryParse(p[4], NumberStyles.Integer, c, out var rate)
                || !int.TryParse(p[5], NumberStyles.Integer, c, out var auto) || !int.TryParse(p[6], NumberStyles.Integer, c, out var gain)
                || !int.TryParse(p[7], NumberStyles.Integer, c, out var direct)) return null;
            var dg = p.Length > 8 && double.TryParse(p[8], NumberStyles.Float, c, out var g) ? g : 0;
            float[]? spectrum = null;
            if (p.Length > 9)
            {
                var parts = p[9].Split(',');
                if (parts.Length == SpectrumGroups)
                {
                    var arr = new float[SpectrumGroups]; var ok = true;
                    for (var i = 0; i < arr.Length && ok; i++) ok = float.TryParse(parts[i], NumberStyles.Float, c, out arr[i]);
                    if (ok) spectrum = arr;
                }
            }
            return new HubReading(chan, total, center, rate, auto != 0, gain, direct, DateTime.UtcNow, dg, spectrum);
        }
    }

    // Runs next to the USB reader's socket writer: every ~250 ms it takes 1024 IQ samples of the stream, windows and
    // transforms them, and keeps the power inside the tuned channel (+-12.5 kHz around the centre, without the RTL's DC
    // spike) and the power of the whole passband. Cheap on purpose - the helper process must stay free of allocation.
    internal sealed class HubLevelMeter
    {
        private const int N = 1024;
        private static readonly long Interval = Stopwatch.Frequency / 4;
        private readonly Complex[] _buf = new Complex[N];
        private readonly double[] _window = new double[N];
        private long _next;

        // tuner state mirrored from the commands the client sends
        public long CenterHz;
        public int SampleRate = 2_048_000;
        public bool GainAuto = true;
        public int GainTenthsDb;
        public int DirectSampling;
        /// <summary>The digital gain (dB) the server applied to the stream it is feeding: taken off the levels, so they are those of the receiver's output.</summary>
        public double DigitalGainDb;

        // Diagnostics (alpha testers who agreed, see HubDiag): receiver name, and whether the server takes its own snippets (SDRplay does).
        public string? DiagLabel;
        public bool OwnDiagSnippets;
        private long _diagStart;          // Stopwatch timestamp of the first block seen with collection on (0 = not yet)
        private bool _diagSnippetDone;
        private byte[]? _diagCap; private int _diagFill;
        private long _diagNextLog;
        private int _diagBlocks; private long _diagBytes;

        private volatile HubReading? _reading;
        public HubReading? Reading => _reading;

        public HubLevelMeter()
        {
            for (var i = 0; i < N; i++) _window[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (N - 1)));
        }

        // The latest N complex samples, whatever the size of the blocks that arrive: the RSP delivers ~1000 samples at a time (or fewer once
        // resampled), and a meter that waited for one block of N would never run - the tab then showed "— MHz" and a level of zero.
        private readonly byte[] _tail = new byte[N * 2]; private int _tailFill;

        public void Feed(byte[] iq, int count)
        {
            if (count <= 0) return;
            if (HubDiag.Collect && DiagLabel != null) Diagnose(iq, count);
            var take = Math.Min(count, _tail.Length);
            if (take < _tail.Length) Buffer.BlockCopy(_tail, take, _tail, 0, _tail.Length - take);
            Buffer.BlockCopy(iq, count - take, _tail, _tail.Length - take, take);
            _tailFill = Math.Min(_tail.Length, _tailFill + take);
            var now = Stopwatch.GetTimestamp();
            if (now < _next || _tailFill < _tail.Length) return;
            _next = now + Interval;

            for (var i = 0; i < N; i++)
                _buf[i] = new Complex((_tail[2 * i] - 127.5) / 127.5 * _window[i], (_tail[2 * i + 1] - 127.5) / 127.5 * _window[i]);
            Fft.Forward(_buf);

            var binHz = Math.Max(1, SampleRate) / (double)N;
            var half = Math.Max(3, (int)(12_500 / binHz));
            double total = 0, chan = 0;
            var groupPower = new double[HubReading.SpectrumGroups];
            const int perGroup = N / HubReading.SpectrumGroups;
            for (var k = 0; k < N; k++)
            {
                var p = _buf[k].Real * _buf[k].Real + _buf[k].Imaginary * _buf[k].Imaginary;
                total += p;
                var signed = k < N / 2 ? k : k - N;
                if (Math.Abs(signed) <= half && Math.Abs(signed) >= 2) chan += p;   // |k| < 2: the RTL's DC spike
                if (Math.Abs(signed) >= 2) groupPower[(signed + N / 2) / perGroup] += p;
            }
            // Parseval for a Hann window: mean power = sum(|X|^2) / (N * sum(w^2)), sum(w^2) = 3N/8
            var norm = N * (0.375 * N);
            var dg = DigitalGainDb;
            var spectrum = new float[HubReading.SpectrumGroups];
            for (var g = 0; g < spectrum.Length; g++) spectrum[g] = (float)(10 * Math.Log10(Math.Max(groupPower[g] / norm, 1e-15)) - dg);
            _reading = new HubReading(10 * Math.Log10(Math.Max(chan / norm, 1e-15)) - dg, 10 * Math.Log10(Math.Max(total / norm, 1e-15)) - dg,
                CenterHz, SampleRate, GainAuto, GainTenthsDb, DirectSampling, DateTime.UtcNow, dg, spectrum);
        }

        // Alpha diagnostics: announces the start of a stream, keeps one snippet of what the modules receive a few seconds in, and
        // writes a level line to the app log every 30 s (so the author can compare receivers on the same band).
        private void Diagnose(byte[] iq, int count)
        {
            var now = Stopwatch.GetTimestamp();
            if (_diagStart == 0)
            {
                _diagStart = now; _diagNextLog = now + 30 * Stopwatch.Frequency;
                HubDiag.RaiseStarted(DiagLabel!);
            }
            _diagBlocks++; _diagBytes += count;
            if (!OwnDiagSnippets && !_diagSnippetDone && (now - _diagStart) / (double)Stopwatch.Frequency >= HubDiag.SnippetDelaySeconds)
            {
                _diagCap ??= new byte[500_000];
                var n = Math.Min(count, _diagCap.Length - _diagFill);
                Buffer.BlockCopy(iq, 0, _diagCap, _diagFill, n);
                _diagFill += n;
                if (_diagFill >= _diagCap.Length)
                {
                    _diagSnippetDone = true;
                    var data = _diagCap; _diagCap = null;
                    HubDiag.RaiseSnippet("iq-out", $"{DiagLabel}: module {SampleRate / 1e6:0.###} MS/s, uint8 I/Q interleaved, {CenterHz / 1e6:0.######} MHz", data);
                }
            }
            if (now >= _diagNextLog)
            {
                _diagNextLog = now + 30 * Stopwatch.Frequency;
                var secs = 30.0; var r = _reading;
                AppLog.Write("Hub", $"{DiagLabel}: {CenterHz / 1e6:0.######} MHz, {SampleRate / 1e6:0.###} MS/s, guadagno {(GainAuto ? "auto" : GainTenthsDb / 10.0 + " dB")}" +
                    (r != null ? $", livello canale {r.ChannelDbfs:0.0} dBFS, totale {r.TotalDbfs:0.0} dBFS" : "") +
                    $", {_diagBlocks / secs:0} blocchi/s, {_diagBytes / 2 / secs / 1e6:0.###} MS/s ricevuti");
                _diagBlocks = 0; _diagBytes = 0;
            }
        }
    }
}
