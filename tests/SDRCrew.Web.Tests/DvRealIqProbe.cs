using System.Numerics;
using SDRCrew.Web.Services.DigitalVoice;
using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

// Manual probe on a real Panadapter IQ recording (set DV_IQ=path to the wav). Skipped when the variable is not set.
public class DvRealIqProbe
{
    private readonly ITestOutputHelper _o; public DvRealIqProbe(ITestOutputHelper o) { _o = o; }

    static void Fft(Complex[] a)
    {
        int n = a.Length;
        for (int i = 1, j = 0; i < n; i++) { int bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit; if (i < j) (a[i], a[j]) = (a[j], a[i]); }
        for (int len = 2; len <= n; len <<= 1) { var w = Complex.FromPolarCoordinates(1, -2 * Math.PI / len); for (int i = 0; i < n; i += len) { Complex u = 1; for (int k = 0; k < len / 2; k++) { var x = a[i + k]; var y = a[i + k + len / 2] * u; a[i + k] = x + y; a[i + k + len / 2] = x - y; u *= w; } } }
    }

    [Fact] public void Probe()
    {
        var path = Environment.GetEnvironmentVariable("DV_IQ"); if (string.IsNullOrEmpty(path)) return;
        const int rate = 2_048_000; var data = File.ReadAllBytes(path); var start = 0x2c + 0; // header is 'auxi' chunk too: find "data"
        for (var k = 12; k < 400; k++) if (data[k] == 'd' && data[k + 1] == 'a' && data[k + 2] == 't' && data[k + 3] == 'a') { start = k + 8; break; }
        var frames = (data.Length - start) / 2; _o.WriteLine($"frames {frames} = {frames / (double)rate:0.0} s");
        // averaged spectrum of the first 20 s
        const int N = 4096; var acc = new double[N]; var cnt = 0;
        for (var off = start; off + N * 2 < start + 20 * rate * 2; off += N * 2 * 8)
        {
            var a = new Complex[N]; for (var k = 0; k < N; k++) { var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * k / N); a[k] = new Complex((data[off + 2 * k] - 127.5) / 127.5 * w, (data[off + 2 * k + 1] - 127.5) / 127.5 * w); }
            Fft(a); for (var k = 0; k < N; k++) acc[(k + N / 2) % N] += a[k].Magnitude * a[k].Magnitude; cnt++;
        }
        var peaks = Enumerable.Range(0, N).Select(k => (k, db: 10 * Math.Log10(acc[k] / cnt + 1e-12))).OrderByDescending(t => t.db).Take(400).ToList();
        var shown = new List<int>();
        foreach (var p in peaks) { if (shown.Any(s => Math.Abs(s - p.k) < 12)) continue; shown.Add(p.k); _o.WriteLine($"carrier at {(p.k - N / 2) * (double)rate / N / 1000.0,9:0.0} kHz  {p.db:0.0} dB"); if (shown.Count >= 8) break; }
        var mean = Enumerable.Range(0, N).Select(k => 10 * Math.Log10(acc[k] / cnt + 1e-12)).OrderBy(x => x).ElementAt(N / 2); _o.WriteLine($"median floor {mean:0.0} dB");

        var offsets = (Environment.GetEnvironmentVariable("DV_OFFSETS") ?? "0").Split(',').Select(s => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture) * 1000).ToArray();
        foreach (var offset in offsets)
        {
            var lines = new Dictionary<string, int>(); long inFrames = 0; var au = new List<(double t, int n)>();
            var dec = new PanadapterDvDecoder(rate, offset, l => { var key = l.Length > 60 ? l[..60] : l; lock (lines) lines[key] = lines.GetValueOrDefault(key) + 1; }, pcm => au.Add((inFrames / (double)rate, pcm.Length)));
            var calls = new List<string>(); long voice = 0, voiceErr = 0; var tStart = new List<double>(); var tEnd = new List<double>(); long gapsOver = 0;
            dec.Pipeline.DStar.HeaderReceived += h => { tStart.Add(inFrames / (double)rate); calls.Add(h.ToString()); };
            dec.Pipeline.DStar.TransmissionEnded += () => tEnd.Add(inFrames / (double)rate);
            dec.Pipeline.DStar.VoiceReceived += v => { voice++; voiceErr += v.Errors; };
            var vb = new List<(double t, int slot, int idx)>(); var syncs = new List<(double t, int slot)>();
            long vbCc = 0; dec.Pipeline.Dmr.VoiceBurstReceived += b => { vb.Add((inFrames / (double)rate, b.Slot, b.Index)); if (b.Index > 0 && b.ColourCode == 1) vbCc++; };
            dec.Pipeline.Dmr.BurstReceived += b => { if (b.Kind == DmrBurstKind.VoiceSync) syncs.Add((inFrames / (double)rate, b.Slot)); };
            var fmOut = Environment.GetEnvironmentVariable("DV_FMWAV");       // writes the FM-demodulated 48 kHz channel, to give the same signal to another decoder (dsd-neo)
            System.IO.MemoryStream? fmPcm = fmOut != null ? new() : null; double pre = 0, pim = 0;
            if (fmPcm != null) dec.BasebandTap = (re, im) =>
            {
                for (var i = 0; i < re.Length; i++)
                {
                    var d = Math.Atan2(im[i] * pre - re[i] * pim, re[i] * pre + im[i] * pim); pre = re[i]; pim = im[i];
                    var hz = d / (2 * Math.PI) * 48000; var s = (short)Math.Clamp(hz / 12000 * 32767, -32767, 32767); fmPcm.WriteByte((byte)(s & 255)); fmPcm.WriteByte((byte)(s >> 8));
                }
            };
            const int block = 65536; var buf = new byte[block * 2]; var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var off = start; off + block * 2 <= data.Length; off += block * 2) { Buffer.BlockCopy(data, off, buf, 0, block * 2); dec.ProcessIq(buf, block); inFrames += block; }
            if (fmPcm != null)
            {
                var pcm = fmPcm.ToArray(); using var fs = System.IO.File.Create(fmOut + "_" + (offset / 1000).ToString("0") + ".wav"); using var bw = new System.IO.BinaryWriter(fs);
                bw.Write("RIFF"u8.ToArray()); bw.Write(36 + pcm.Length); bw.Write("WAVEfmt "u8.ToArray()); bw.Write(16); bw.Write((short)1); bw.Write((short)1); bw.Write(48000); bw.Write(96000); bw.Write((short)2); bw.Write((short)16);
                bw.Write("data"u8.ToArray()); bw.Write(pcm.Length); bw.Write(pcm);
            }
            _o.WriteLine($"offset {offset / 1000:0.0} kHz: frames {dec.Frames}, {sw.Elapsed.TotalSeconds:0.0} s cpu for {frames / (double)rate:0} s of signal");
            if (au.Count > 0)
            {
                double tot = au.Sum(a => a.n) / 8000.0; var gaps = new List<double>(); double end = au[0].t + au[0].n / 8000.0;
                for (var i = 1; i < au.Count; i++) { var gap = au[i].t - end; if (gap > 0.02) gaps.Add(gap); end = Math.Max(end, au[i].t) + au[i].n / 8000.0 - 0; }
                var segs = new List<(double s, double e, double a, int g, double gs)>(); double cs = au[0].t, ce = au[0].t, ca = 0, cg = 0; var cn = 0;
                end = au[0].t;
                for (var i = 0; i < au.Count; i++) { if (i > 0 && au[i].t - end > 1.5) { segs.Add((cs, ce, ca, cn, cg)); cs = au[i].t; ca = 0; cn = 0; cg = 0; } else if (i > 0 && au[i].t - end > 0.02) { cn++; cg += au[i].t - end; } ca += au[i].n / 8000.0; end = Math.Max(end, au[i].t) + au[i].n / 8000.0; ce = end; }
                segs.Add((cs, ce, ca, cn, cg));
                foreach (var sg in segs) _o.WriteLine($"     segment {sg.s:0.0}-{sg.e:0.0} s: audio {sg.a:0.0} s, {sg.g} inner gaps totalling {sg.gs:0.0} s");
                var span = au[^1].t - au[0].t;
                _o.WriteLine($"   audio: {tot:0.0} s in {span:0.0} s of wall time ({tot / Math.Max(span, 1e-9) * 100:0}% fill); {gaps.Count} gaps >20ms, total {gaps.Sum():0.0} s; gaps ms: {string.Join(" ", gaps.OrderByDescending(g => g).Take(15).Select(g => (g * 1000).ToString("0")))}");
            }
            foreach (var (a, b) in new[] { (9.0, 22.0), (29.0, 40.0) })
            {
                var inRange = vb.Where(x => x.t >= a && x.t <= b).ToList(); var sy = syncs.Where(x => x.t >= a && x.t <= b).ToList();
                _o.WriteLine($"   window {a}-{b}s: voice bursts {inRange.Count} (by slot: {string.Join(",", inRange.GroupBy(x => x.slot).OrderBy(g => g.Key).Select(g => g.Key + ":" + g.Count()))}), by index {string.Join(",", inRange.GroupBy(x => x.idx).OrderBy(g => g.Key).Select(g => g.Key + ":" + g.Count()))}; A-syncs {sy.Count} (expected ~{(b - a) / 0.36:0})");
            }
            _o.WriteLine($"   METRIC valid-CC voice bursts (idx>0): {vbCc}");
            _o.WriteLine($"   DMR: frames {dec.Pipeline.DmrFrames}");
            _o.WriteLine($"   D-STAR: {calls.Count} headers, {tEnd.Count} ends, {voice} voice frames ({voice * 0.02:0.0} s), mean AMBE errors/frame {(voice > 0 ? voiceErr / (double)voice : 0):0.00}");
            for (var i = 0; i < calls.Count; i++) _o.WriteLine($"     call {i}: t={tStart[i]:0.0}s {calls[i]}  ended={(i < tEnd.Count ? tEnd.Where(e => e > tStart[i]).DefaultIfEmpty(-1).First().ToString("0.0") : "?")}");
            foreach (var kv in lines.OrderByDescending(k => k.Value).Take(12)) _o.WriteLine($"   {kv.Value,4} x {kv.Key}");
        }
    }
}
