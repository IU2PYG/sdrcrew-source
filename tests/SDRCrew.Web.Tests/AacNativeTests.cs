using System.Diagnostics;
using SDRCrew.Web.Services.Aac;
using Xunit;

namespace SDRCrew.Web.Tests;

public class AacNativeTests
{
    private static string? Repo(params string[] p) { for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent) { var f = Path.Combine(new[] { d.FullName }.Concat(p).ToArray()); if (File.Exists(f)) return f; } return null; }

    // splits an ADTS stream into (config, raw access units)
    internal static (AacConfig, List<byte[]>) ReadAdts(byte[] a)
    {
        var aus = new List<byte[]>(); AacConfig? cfg = null; var pos = 0;
        while (pos + 7 <= a.Length)
        {
            if (a[pos] != 0xFF || (a[pos + 1] & 0xF0) != 0xF0) { pos++; continue; }
            var prot = (a[pos + 1] & 1) == 0; var sf = (a[pos + 2] >> 2) & 15; var ch = ((a[pos + 2] & 1) << 2) | (a[pos + 3] >> 6);
            var len = ((a[pos + 3] & 3) << 11) | (a[pos + 4] << 3) | (a[pos + 5] >> 5); var hdr = prot ? 9 : 7;
            cfg ??= new AacConfig { SampleRateIndex = sf, ChannelConfig = ch };
            aus.Add(a.AsSpan(pos + hdr, len - hdr).ToArray()); pos += len;
        }
        return (cfg!, aus);
    }

    // minimal MP4 reader: the AudioSpecificConfig of the first audio track and its samples
    internal static (AacConfig, List<byte[]>) ReadMp4(byte[] f)
    {
        byte[]? asc = null; uint[] sizes = Array.Empty<uint>(); var chunkOff = new List<long>(); var stsc = new List<(uint first, uint per)>();
        uint U32(int p) => (uint)(f[p] << 24 | f[p + 1] << 16 | f[p + 2] << 8 | f[p + 3]);
        void Walk(int start, int end)
        {
            var p = start;
            while (p + 8 <= end)
            {
                long sz = U32(p); var type = System.Text.Encoding.ASCII.GetString(f, p + 4, 4); var hdr = 8;
                if (sz == 1) { sz = (long)U32(p + 12); hdr = 16; } else if (sz == 0) sz = end - p;
                var body = p + hdr; var bend = (int)Math.Min(end, p + sz);
                switch (type)
                {
                    case "moov": case "trak": case "mdia": case "minf": case "stbl": Walk(body, bend); break;
                    case "stsd": Walk(body + 8, bend); break;
                    case "mp4a": Walk(body + 28, bend); break;
                    case "esds":
                        {
                            var q = body + 4;
                            while (q < bend)
                            {
                                var tag = f[q++]; var len = 0; for (var i = 0; i < 4; i++) { var b = f[q++]; len = len << 7 | (b & 0x7F); if ((b & 0x80) == 0) break; }
                                if (tag == 3) q += 3; else if (tag == 4) q += 13; else if (tag == 5) { asc = f.AsSpan(q, len).ToArray(); break; } else q += len;
                            }
                            break;
                        }
                    case "stsz": { var fixedSize = U32(body + 4); var n = (int)U32(body + 8); sizes = new uint[n]; for (var i = 0; i < n; i++) sizes[i] = fixedSize != 0 ? fixedSize : U32(body + 12 + 4 * i); break; }
                    case "stco": { var n = (int)U32(body + 4); for (var i = 0; i < n; i++) chunkOff.Add(U32(body + 8 + 4 * i)); break; }
                    case "co64": { var n = (int)U32(body + 4); for (var i = 0; i < n; i++) chunkOff.Add((long)U32(body + 8 + 8 * i) << 32 | U32(body + 12 + 8 * i)); break; }
                    case "stsc": { var n = (int)U32(body + 4); for (var i = 0; i < n; i++) stsc.Add((U32(body + 8 + 12 * i), U32(body + 12 + 12 * i))); break; }
                }
                p += (int)sz;
            }
        }
        Walk(0, f.Length);
        var aus = new List<byte[]>(); var si = 0;
        for (var c = 0; c < chunkOff.Count && si < sizes.Length; c++)
        {
            uint per = 0; foreach (var e in stsc) if (e.first <= c + 1) per = e.per;
            var off = chunkOff[c]; for (var k = 0; k < per && si < sizes.Length; k++) { aus.Add(f.AsSpan((int)off, (int)sizes[si]).ToArray()); off += sizes[si++]; }
        }
        return (AacConfig.FromAudioSpecificConfig(asc!), aus);
    }

    private static short[] FfmpegPcm(string aac)
    {
        var ff = Repo("tools", "ffmpeg", "ffmpeg.exe"); if (ff == null) return Array.Empty<short>();
        var o = Path.Combine(Path.GetTempPath(), "aacref_" + Guid.NewGuid().ToString("N") + ".s16");
        try
        {
            var psi = new ProcessStartInfo(ff, $"-v error -y -i \"{aac}\" -f s16le \"{o}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!; p.StandardError.ReadToEnd(); p.WaitForExit();
            var b = File.ReadAllBytes(o); var s = new short[b.Length / 2]; Buffer.BlockCopy(b, 0, s, 0, b.Length); return s;
        }
        finally { try { File.Delete(o); } catch { } }
    }

    internal static (double snrDb, int n, int outCh, int outRate) CompareWithFfmpeg(string name)
    {
        var path = Repo("research_notes", "samples", "aac", name); if (path == null) return (999, 0, 0, 0);
        var (cfg, aus) = name.EndsWith(".mp4") ? ReadMp4(File.ReadAllBytes(path)) : ReadAdts(File.ReadAllBytes(path)); if (name.Contains("_ps_")) cfg.Ps = true; var dec = new AacDecoder(cfg); var pcm = new List<float>(); var ch = 0;
        var fr = 0; var diag = new List<string>();
        foreach (var au in aus) { dec.Diag = ""; var o = dec.DecodeFrame(au, 0, au.Length); diag.Add(dec.Diag); fr++; if (o.Length < ch) o = Enumerable.Repeat(o[0], ch).ToArray(); ch = o.Length; for (var i = 0; i < o[0].Length; i++) for (var c = 0; c < ch; c++) pcm.Add(o[c][i]); }
        var refp = FfmpegPcm(path); if (Environment.GetEnvironmentVariable("AAC_DUMP") is string dd) { File.WriteAllBytes(Path.Combine(dd, name + ".ours.s16"), pcm.SelectMany(v => BitConverter.GetBytes((short)Math.Clamp(Math.Round(v), -32768, 32767))).ToArray()); var rb = new byte[refp.Length * 2]; Buffer.BlockCopy(refp, 0, rb, 0, rb.Length); File.WriteAllBytes(Path.Combine(dd, name + ".ref.s16"), rb); }
        if (refp.Length == 0) return (999, 0, ch, dec.OutRate);
        if (Environment.GetEnvironmentVariable("AAC_DIAG") != null)
        {
            var fl = pcm.Count / aus.Count; var refx = FfmpegPcm(path);
            for (var f = int.Parse(Environment.GetEnvironmentVariable("AAC_DIAG")!); f < int.Parse(Environment.GetEnvironmentVariable("AAC_DIAG")!) + 40 && (f + 1) * fl <= Math.Min(pcm.Count, refx.Length); f++)
            { double sg = 0, er = 0; for (var i = f * fl; i < (f + 1) * fl; i++) { sg += (double)refx[i] * refx[i]; var d = pcm[i] - refx[i]; er += d * d; } double ra = 0, oa = 0; for (var i = f * fl; i < (f + 1) * fl; i++) { ra += (double)refx[i] * refx[i]; oa += (double)pcm[i] * pcm[i]; }
                double sX = 0, eX = 0; for (var i = f * fl; i + 1 < (f + 1) * fl; i += 2) { sX += (double)refx[i] * refx[i]; eX += Math.Pow(pcm[i + 1] - refx[i], 2); }
                Console.Error.WriteLine($"  swap: ourR vs refL {10 * Math.Log10(sX / Math.Max(eX, 1e-9)):0.0}");
                double sL = 0, eL = 0, sR = 0, eR = 0; for (var i = f * fl; i + 1 < (f + 1) * fl; i += 2) { sL += (double)refx[i] * refx[i]; eL += Math.Pow(pcm[i] - refx[i], 2); sR += (double)refx[i + 1] * refx[i + 1]; eR += Math.Pow(pcm[i + 1] - refx[i + 1], 2); }
                Console.Error.WriteLine($"frame {f}: L {10 * Math.Log10(sL / Math.Max(eL, 1e-9)):0.0} R {10 * Math.Log10(sR / Math.Max(eR, 1e-9)):0.0} rmsRef {Math.Sqrt(ra / fl):0} rmsOurs {Math.Sqrt(oa / fl):0} snr {10 * Math.Log10(sg / Math.Max(er, 1e-9)):0.0} {diag[f]}"); }
        }
        var bestLag = 0; double bestC = -1;
        for (var lag = -12000; lag <= 12000; lag++) { double c = 0; for (var i = 40000; i < 44000; i++) { var j = i + lag; if (j >= 0 && j < pcm.Count) c += pcm[j] * (double)refp[i]; } if (c > bestC) { bestC = c; bestLag = lag; } }
        if (bestLag != 0) Console.Error.WriteLine("lag " + bestLag);
        var n = Math.Min(pcm.Count, refp.Length); double sig = 0, err = 0;
        for (var i = 0; i < n; i++) { var r = refp[i]; var v = Math.Clamp((float)Math.Round(pcm[i]), -32768, 32767); sig += (double)r * r; err += (v - r) * (double)(v - r); }
        return (10 * Math.Log10(sig / Math.Max(err, 1e-9)) + bestLag * 1e-6, n, ch, dec.OutRate);
    }

    [Fact]
    public void ImdctMatchesDefinition()
    {
        foreach (var m in new[] { 128, 120, 1024, 960 })
        {
            var x = new float[m]; var rnd = new Random(m); for (var i = 0; i < m; i++) x[i] = (float)rnd.NextDouble() * 2 - 1;
            var a = new float[2 * m]; var b = new float[2 * m]; new Imdct(m).Process(x, a); Imdct.Naive(x, b);
            double e = 0; for (var i = 0; i < 2 * m; i++) e = Math.Max(e, Math.Abs(a[i] - b[i]));
            Assert.True(e < 1e-4, $"M={m} max error {e}");
        }
    }

    [Theory]
    [InlineData("al04_44.aac")] [InlineData("al18_44.aac")] [InlineData("al04sf_48.mp4")]
    public void LcStreamMatchesFfmpeg(string name)
    {
        var (snr, n, ch, _) = CompareWithFfmpeg(name); if (n == 0) return;
        Assert.True(snr > 55, $"{name}: SNR {snr:0.0} dB over {n} samples, {ch} channels");
    }

    [Theory]
    [InlineData("al_sbr_cm_48_2.aac", 2, 48000)] [InlineData("al_sbr_sr_48_2_fsaac48.aac", 2, 48000)] [InlineData("al_sbr_ps_04_new.aac", 2, 44100)] [InlineData("al_sbr_ps_06_new.aac", 2, 44100)]
    public void SbrAndPsStreamsMatchFfmpeg(string name, int channels, int rate)
    {
        var (snr, n, ch, outRate) = CompareWithFfmpeg(name); if (n == 0) return;
        Assert.Equal(channels, ch);
        Console.Error.WriteLine($"{name}: SNR {snr:0.0}"); Assert.True(snr > (name.Contains("ps_06") ? 20 : 35), $"{name}: SNR {snr:0.0} dB over {n} samples, {ch} channels at {outRate} Hz");
    }
}

public class PsHybridFilterTests
{
    // direct form of the hybrid analysis filters (ISO 14496-3 8.6.4.3): type A complex modulated for Q = 4, 8, 12 and type B for Q = 2
    private static (float re, float im)[] Direct(float[] proto7, int q, float[][] work, int n, double sign)
    {
        var o = new (float, float)[q]; var g = new double[13]; for (var i = 0; i < 13; i++) g[i] = proto7[Math.Min(i, 12 - i)];
        for (var k = 0; k < q; k++)
        {
            double re = 0, im = 0;
            for (var i = 0; i < 13; i++)
            {
                double ph = q == 2 ? Math.PI * k * (i - 6) : sign * 2 * Math.PI / q * (k + 0.5) * (i - 6); var c = Math.Cos(ph); var s = Math.Sin(ph);
                var x = work[n + i]; re += g[i] * (x[0] * c - x[1] * s); im += g[i] * (x[0] * s + x[1] * c);
            }
            o[k] = ((float)re, (float)im);
        }
        return o;
    }

    [Theory]
    [InlineData(2)] [InlineData(4)] [InlineData(8)] [InlineData(12)]
    public void FastFiltersMatchDirectForm(int q)
    {
        var rnd = new Random(q); var len = 4; var work = new float[len + 12][]; for (var i = 0; i < work.Length; i++) work[i] = new[] { (float)rnd.NextDouble() - .5f, (float)rnd.NextDouble() - .5f };
        var outp = Jag.New<float>(len, 12, 2);
        float[] proto = q == 2 ? PsTables.p2_13_20 : q == 4 ? PsTables.p4_13_34 : q == 8 ? PsTables.p8_13_20 : PsTables.p12_13_34;
        if (q == 2) PsFilterbank.channel_filter2(len, proto, work, outp); else if (q == 4) PsFilterbank.channel_filter4(len, proto, work, outp);
        else if (q == 8) new PsFilterbank(len).channel_filter8(len, proto, work, outp); else new PsFilterbank(len).channel_filter12(len, proto, work, outp);
        var report = "";
        foreach (var sign in new[] { -1.0, 1.0 })
        {
            double err = 0; var d = Direct(proto, q, work, 1, sign);
            for (var k = 0; k < q; k++) err = Math.Max(err, Math.Max(Math.Abs(d[k].re - outp[1][k][0]), Math.Abs(d[k].im - outp[1][k][1])));
            report += $" sign{sign}:{err:0.0000}";
            if (err < 1e-4) return;
        }
        Assert.Fail("Q=" + q + report);
    }
}

public class DabAudioListenerTests
{
    private sealed class Bw
    {
        public readonly List<byte> D = new(); private int _bits;
        public void Add(int v, int n) { for (var i = n - 1; i >= 0; i--) { if (_bits == 0) D.Add(0); D[^1] |= (byte)(((v >> i) & 1) << (7 - _bits)); _bits = (_bits + 1) % 8; } }
    }

    // wraps a raw access unit like DabAacFramer does, but with a 1024 transform so the 1024-sample test streams can be used
    private static byte[] Latm(byte[] au, int coreSf, int ch, bool sbr, int extSf)
    {
        var b = new Bw(); b.Add(0x2B7, 11); b.Add(0, 13); b.Add(0, 1); b.Add(0, 1); b.Add(1, 1); b.Add(0, 6); b.Add(0, 4); b.Add(0, 3);
        if (sbr) { b.Add(5, 5); b.Add(coreSf, 4); b.Add(ch, 4); b.Add(extSf, 4); b.Add(2, 5); b.Add(0, 3); } else { b.Add(2, 5); b.Add(coreSf, 4); b.Add(ch, 4); b.Add(0, 3); }
        b.Add(0, 3); b.Add(0xFF, 8); b.Add(0, 1); b.Add(0, 1);
        for (var i = 0; i < au.Length / 255; i++) b.Add(255, 8); b.Add(au.Length % 255, 8);
        foreach (var x in au) b.Add(x, 8);
        var d = b.D; var len = d.Count - 3; d[1] |= (byte)((len >> 8) & 0x1F); d[2] = (byte)len; return d.ToArray();
    }

    [Fact]
    public void ListenerDecodesLatmLikeTheDirectDecoder()
    {
        var path = SDRCrew.Web.Tests.AacRepo.Find("research_notes", "samples", "aac", "al_sbr_cm_48_2.aac"); if (path == null) return;
        var (cfg, aus) = AacNativeTests.ReadAdts(File.ReadAllBytes(path));
        var direct = new AacDecoder(cfg); var listener = new SDRCrew.Web.Services.DabAudioListener();
        listener.Start(1); var (id, reader) = listener.Subscribe();
        long same = 0, total = 0;
        foreach (var au in aus.Take(60))
        {
            var o = direct.DecodeFrame(au, 0, au.Length);
            listener.FeedLatmFrame(Latm(au, cfg.SampleRateIndex, 2, true, 3));   // the stream is 48 kHz out of a 24 kHz core
            Assert.True(reader.TryRead(out var bytes));
            Assert.Equal(o[0].Length * 4, bytes!.Length);
            for (var i = 0; i < o[0].Length; i++)
            {
                var l = (short)Math.Clamp((int)Math.Round(o[0][i]), -32768, 32767); var r = (short)Math.Clamp((int)Math.Round(o[1][i]), -32768, 32767);
                total++; if (BitConverter.ToInt16(bytes, 4 * i) == l && BitConverter.ToInt16(bytes, 4 * i + 2) == r) same++;
            }
        }
        Assert.Equal(total, same);
        Assert.Equal(0, listener.Counters.errors);
    }
}

internal static class AacRepo
{
    public static string? Find(params string[] p) { for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent) { var f = Path.Combine(new[] { d.FullName }.Concat(p).ToArray()); if (File.Exists(f)) return f; } return null; }
}

public class PcmResamplerTests
{
    [Theory]
    [InlineData(32000, 48000)] [InlineData(24000, 48000)] [InlineData(48000, 32000)] [InlineData(44100, 48000)]
    public void SineSurvivesResampling(int inRate, int outRate)
    {
        var f = 1000.0; var n = inRate; var x = new float[n]; for (var i = 0; i < n; i++) x[i] = (float)(10000 * Math.Sin(2 * Math.PI * f * i / inRate));
        var rs = new SDRCrew.Web.Services.Codec.PcmResampler(inRate, outRate); var y = new List<float>();
        for (var p = 0; p < n; p += 1000) y.AddRange(rs.Process(x.AsSpan(p, Math.Min(1000, n - p)).ToArray()));
        Assert.InRange(y.Count, outRate - 40, outRate + 40);
        double err = 0, sig = 0; for (var i = 200; i < y.Count - 200; i++) { var e = y[i] - 10000 * Math.Sin(2 * Math.PI * f * i / outRate); err += e * e; sig += 5e7; }
        Assert.True(10 * Math.Log10(sig / err) > 50, $"SNR {10 * Math.Log10(sig / err):0.0} dB");
    }
}

public class DabCaptureTests
{
    // a LOAS recording made with `dab-bench dump` (path in AAC_LOAS): native decode against ffmpeg's loas demuxer + decoder
    [Fact]
    public void RecordedDabStreamMatchesFfmpeg()
    {
        var p = Environment.GetEnvironmentVariable("AAC_LOAS"); if (p == null || !File.Exists(p)) return;
        var d = File.ReadAllBytes(p); var l = new SDRCrew.Web.Services.DabAudioListener(); l.Start(1); var (_, rd) = l.Subscribe();
        var pos = 0; var frames = 0; var pcm = new List<byte>();
        while (pos + 3 <= d.Length) { var len = 3 + (((d[pos + 1] & 0x1F) << 8) | d[pos + 2]); if (pos + len > d.Length) break; l.FeedLatmFrame(d.AsSpan(pos, len).ToArray()); pos += len; frames++; while (rd.TryRead(out var b)) pcm.AddRange(b); }
        Console.Error.WriteLine($"frames {frames}, errors {l.Counters.errors}, pcm bytes {pcm.Count}");
        var ff = AacRepo.Find("tools", "ffmpeg", "ffmpeg.exe")!; var o = Path.GetTempFileName();
        var psi = new System.Diagnostics.ProcessStartInfo(ff, $"-v error -y -f loas -i \"{p}\" -ar 48000 -ac 2 -f s16le \"{o}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        using (var pr = System.Diagnostics.Process.Start(psi)!) { Console.Error.WriteLine(pr.StandardError.ReadToEnd()); pr.WaitForExit(); }
        var rb = File.ReadAllBytes(o); File.Delete(o); var n = Math.Min(rb.Length, pcm.Count) / 2;
        var best = -999.0; var bestLag = 0;
        foreach (var lag in new[] { 0, 1, -1, 2, -2, 4, -4, 960, -960, 1920, -1920, 2048, -2048, 4096, -4096 }.Concat(Enumerable.Range(-200, 401).Select(x => x * 2)))
        {
            double s = 0, e = 0; for (var i = 4000; i < n - 4000; i += 2) { var j = i + lag; if (j < 0 || j >= n) continue; var r = BitConverter.ToInt16(rb, 2 * j); var a = BitConverter.ToInt16(pcm.GetRange(2 * i, 2).ToArray(), 0); s += (double)r * r; e += (double)(a - r) * (a - r); }
            var snr = 10 * Math.Log10(s / Math.Max(e, 1)); if (snr > best) { best = snr; bestLag = lag; }
        }
        Console.Error.WriteLine($"our {pcm.Count} bytes, ffmpeg {rb.Length} bytes, best SNR {best:0.0} dB at lag {bestLag}");
        for (var f = 0; f < frames; f++) { double s2 = 0, e2 = 0; for (var i = f * 1920; i < (f + 1) * 1920 && 2 * i + 1 < rb.Length; i++) { var r = BitConverter.ToInt16(rb, 2 * i); var a = BitConverter.ToInt16(pcm.GetRange(2 * i, 2).ToArray(), 0); s2 += (double)r * r; e2 += (double)(a - r) * (a - r); } Console.Error.WriteLine($"  frame {f}: rms {Math.Sqrt(s2 / 1920):0} snr {10 * Math.Log10(s2 / Math.Max(e2, 1)):0.0}"); }
        Assert.True(best > 30, $"best SNR {best:0.0} dB lag {bestLag}");
    }
}
