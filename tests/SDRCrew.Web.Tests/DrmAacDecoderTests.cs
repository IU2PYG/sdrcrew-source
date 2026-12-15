using System.Numerics;
using SDRCrew.Web.Services.Aac;
using SDRCrew.Web.Services.Drm;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>
/// Classic DRM audio (ES 201 980 clause 5.4): frames come from the native receiver on the real recordings (tests skip when the recordings are absent); the faad2 comparisons
/// are offline tools (set DRMAAC_DUMP to a directory that holds the output of the faad2 harness) and a small golden file with faad2's output keeps the result under test.
/// </summary>
public class DrmAacDecoderTests
{
    private readonly ITestOutputHelper _out; private int _diag;
    public DrmAacDecoderTests(ITestOutputHelper o) { _out = o; }

    private const string PosFile = "test/Test_Mode_B_10kHz_IQ_Pos_26dB_SNR.wav", ZeroFile = "test/Test_Mode_B_10kHz_IQ_Pos_Zero_Split_26dB_SNR.wav";

    internal static string? Samples()
    {
        var d = DrmFrontEndTests.SamplesDir(); if (d != null) return d;
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 14 && dir != null; i++, dir = Path.GetDirectoryName(dir))        // a worktree sits deeper than the main checkout
        {
            var p = Path.Combine(dir, "research_notes", "samples", "drm");
            if (Directory.Exists(p)) return p;
        }
        return null;
    }

    private static readonly Dictionary<string, (List<DrmAacFrame> frames, DrmAudioInfo audio)?> Cache = new();

    /// <summary>All AAC frames of a recording, taken from the native receiver (null when the file is absent).</summary>
    internal static (List<DrmAacFrame> frames, DrmAudioInfo audio)? Frames(string file)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(file, out var c)) return c;
            var dir = Samples(); if (dir == null) return Cache[file] = null;
            var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return Cache[file] = null;
            var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); DrmSdcInfo? sdc = null; DrmAudioInfo? audio = null; var all = new List<DrmAacFrame>();
            rx.SdcDecoded += s => sdc = s;
            rx.MscFrameDecoded += f =>
            {
                var a = sdc?.Audio.Values.FirstOrDefault(); if (a == null || a.Coding != 0) return; audio = a;
                var frames = DrmAacSuperframe.Split(f.Streams[0], DrmAacSuperframe.FramesPerSuperframe(a.SampleRateHz), a.TextFlag);
                if (frames != null) all.AddRange(frames);
            };
            for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
            return Cache[file] = audio == null ? null : (all, audio);
        }
    }

    private static List<(byte[] data, byte crc)> Pairs(List<DrmAacFrame> f) => f.Select(x => (x.Data, x.Crc)).ToList();

    // ------------------------------------------------------------------------------------------------- the real recordings

    [Theory]
    [InlineData(PosFile)]
    [InlineData(ZeroFile)]
    public void Mono_recording_decodes_with_valid_crc(string file)
    {
        var r = Frames(file); if (r == null) return;
        var dec = new DrmAacDecoder(r.Value.audio.SampleRateHz, false, false, false); var bad = 0; double energy = 0; var finite = true; var peak = 0f;
        foreach (var f in r.Value.frames)
        {
            var pcm = dec.DecodeFrame(f.Data, f.Crc, out var ok); if (!ok) bad++; Assert.Equal(960, pcm.Length);
            foreach (var v in pcm) { if (!float.IsFinite(v)) finite = false; energy += v * (double)v; peak = Math.Max(peak, Math.Abs(v)); }
        }
        _out.WriteLine($"{file}: {r.Value.frames.Count} frames, {bad} rejected, TNS in {dec.TnsFrames}, short windows in {dec.ShortFrames}, peak {peak:0}, rms {Math.Sqrt(energy / (960.0 * r.Value.frames.Count)):0}");
        Assert.True(finite); Assert.True(r.Value.frames.Count > 1000);
        Assert.True(bad <= 12, $"{bad} frames failed the CRC");                       // the first super frames of the recording are only partly received
        Assert.True(dec.TnsFrames > 5 && dec.ShortFrames > 50);                      // the recording exercises TNS and window switching
        Assert.True(peak > 1000 && peak < 32768 * 1.2);
        Assert.True(dec.SyntaxErrors <= bad);
    }

    /// <summary>A single flipped bit in the protected part must be caught by the CRC (and the frame concealed instead of decoded).</summary>
    [Fact]
    public void A_corrupted_frame_fails_the_crc_and_is_concealed()
    {
        var r = Frames(PosFile); if (r == null) return;
        var dec = new DrmAacDecoder(24000, false, false, false); var checkedFrames = 0;
        for (var i = 0; i < 300; i++)
        {
            var f = r.Value.frames[i]; var pcm = dec.DecodeFrame(f.Data, f.Crc, out var ok);
            if (!ok || f.Data.Length < 20 || i < 200) continue;
            var bad = (byte[])f.Data.Clone(); bad[3] ^= 0x10; var pcm2 = new DrmAacDecoder(24000, false, false, false).DecodeFrame(bad, f.Crc, out var ok2);
            Assert.False(ok2); Assert.All(pcm2, v => Assert.Equal(0f, v)); checkedFrames++;
            if (checkedFrames > 20) break;
        }
        Assert.True(checkedFrames > 5);
    }

    // ------------------------------------------------------------------------------------------------- stereo: built from the mono frames

    private sealed class Bits
    {
        private readonly List<bool> _b = new(); public int Count => _b.Count;
        public void Append(byte[] src, int from, int to) { for (var i = from; i < to; i++) _b.Add((src[i >> 3] >> (7 - (i & 7)) & 1) != 0); }
        public void Write(int v, int n) { for (var i = n - 1; i >= 0; i--) _b.Add((v >> i & 1) != 0); }
        public byte[] ToBytes() { var o = new byte[(_b.Count + 7) / 8]; for (var i = 0; i < _b.Count; i++) if (_b[i]) o[i >> 3] |= (byte)(0x80 >> (i & 7)); return o; }
    }

    /// <summary>
    /// Makes a stereo frame (stereo1..stereo7, ES 201 980 5.4.1) out of two mono frames that have the same header (window sequence, shape, max_sfb, grouping): the common header
    /// with an ms_mask, then the side info, the TNS data and the spectral data of the two channels one after the other, and the CRC over stereo1..stereo5.
    /// </summary>
    private static (byte[] data, byte crc) BuildStereo(byte[] l, int[] ml, byte[] r, int[] mr, int msMask, Random rnd)
    {
        var w = new Bits(); w.Append(l, 0, ml[0]); w.Write(msMask, 2);
        if (msMask == 1) for (var i = 0; i < ml[4]; i++) w.Write(rnd.Next(2), 1);
        w.Append(l, ml[0], ml[1]); w.Append(r, mr[0], mr[1]);
        w.Append(l, ml[1], ml[2]); w.Append(r, mr[1], mr[2]);
        var crcBits = w.Count; w.Append(l, ml[2], ml[3]); w.Append(r, mr[2], mr[3]);
        var bytes = w.ToBytes(); return (bytes, DrmAacDecoder.ComputeCrc(bytes, 0, crcBits));
    }

    /// <summary>Stereo test frames: every good mono frame paired with the next one that has the same header; the M/S mask cycles through none, per band, all.</summary>
    internal static List<(byte[] data, byte crc)> StereoFrames(List<DrmAacFrame> mono, int max)
    {
        var dec = new DrmAacDecoder(24000, false, false, false); var info = new List<(int[] marks, bool ok, string header)>();
        foreach (var f in mono)
        {
            dec.DecodeFrame(f.Data, f.Crc, out var ok); var m = (int[])dec.Marks.Clone();
            var hdr = ok ? string.Concat(Enumerable.Range(0, m[0]).Select(i => f.Data[i >> 3] >> (7 - (i & 7)) & 1)) : "";
            info.Add((m, ok, hdr));
        }
        var res = new List<(byte[], byte)>(); var rnd = new Random(1234);
        for (var i = 0; i + 1 < mono.Count && res.Count < max; i++)
        {
            if (!info[i].ok) continue; var j = -1;
            for (var k = i + 1; k < Math.Min(mono.Count, i + 60); k++) if (info[k].ok && info[k].header == info[i].header) { j = k; break; }
            if (j < 0) continue;
            res.Add(BuildStereo(mono[i].Data, info[i].marks, mono[j].Data, info[j].marks, res.Count % 3, rnd));
        }
        return res;
    }

    /// <summary>The same mono frame in both channels: with no M/S the two output channels are the mono output; with M/S on every band L = 2 x mono and R = 0.</summary>
    [Fact]
    public void Stereo_of_identical_channels_matches_the_mono_decoder()
    {
        var r = Frames(PosFile); if (r == null) return;
        var mono = new DrmAacDecoder(24000, false, false, false); var st0 = new DrmAacDecoder(24000, true, false, false); var st2 = new DrmAacDecoder(24000, true, false, false); var probe = new DrmAacDecoder(24000, false, false, false);
        var rnd = new Random(1); var compared = 0; double worst = 0;
        foreach (var f in r.Value.frames.Skip(200).Take(400))
        {
            var m = mono.DecodeFrame(f.Data, f.Crc, out var ok); probe.DecodeFrame(f.Data, f.Crc, out _); var marks = (int[])probe.Marks.Clone();
            var (d0, c0) = BuildStereo(f.Data, marks, f.Data, marks, 0, rnd); var (d2, c2) = BuildStereo(f.Data, marks, f.Data, marks, 2, rnd);
            var s0 = st0.DecodeFrame(d0, c0, out var ok0); var s2 = st2.DecodeFrame(d2, c2, out var ok2);
            if (!ok) continue; Assert.True(ok0 && ok2); Assert.Equal(1920, s0.Length);
            for (var k = 0; k < 960; k++)
            {
                worst = Math.Max(worst, Math.Abs(s0[2 * k] - m[k])); worst = Math.Max(worst, Math.Abs(s0[2 * k + 1] - m[k]));
                worst = Math.Max(worst, Math.Abs(s2[2 * k] - 2 * m[k])); worst = Math.Max(worst, Math.Abs(s2[2 * k + 1]));
            }
            compared++;
        }
        _out.WriteLine($"{compared} frames, largest deviation {worst:0.0000}");
        Assert.True(compared > 300); Assert.True(worst < 0.05, $"deviation {worst}");
    }

    // ------------------------------------------------------------------------------------------------- golden file: faad2's output

    private sealed record GoldenSection(int Kind, int Rate, int Skip, List<(byte[] data, byte crc)> Frames, byte[] Flags, short[] Ref);

    /// <summary>TestData/drm_aac_golden.bin: sections of (kind 1 mono, 2 stereo, 3 SBR mono, rate, frames to skip, frames, per-frame flags, faad2's 16-bit output at every fourth sample); null when absent.</summary>
    private static List<GoldenSection>? LoadGolden()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "drm_aac_golden.bin"); if (!File.Exists(path)) return null;
        var b = File.ReadAllBytes(path); var p = 4; Assert.Equal("DAG1", System.Text.Encoding.ASCII.GetString(b, 0, 4)); var nSec = b[p++]; var res = new List<GoldenSection>();
        for (var s = 0; s < nSec; s++)
        {
            var kind = b[p++]; var rate = BitConverter.ToInt32(b, p); p += 4; var n = BitConverter.ToUInt16(b, p); p += 2; var skip = b[p++];
            var frames = new List<(byte[], byte)>();
            for (var i = 0; i < n; i++) { var len = BitConverter.ToUInt16(b, p); p += 2; var crc = b[p++]; frames.Add((b.AsSpan(p, len).ToArray(), crc)); p += len; }
            var flags = b.AsSpan(p, n).ToArray(); p += n;                          // 1 = faad2 rejected this frame (CRC or syntax): so must we; 2 = accepted, but faad2 gives no output for its first frames
            var dec = new DrmAacDecoder(rate, kind == 2 || kind == 4, kind >= 3, kind == 5); var perFrame = dec.FrameSamples / 4 * dec.OutputChannels;
            var refs = new short[n * perFrame]; Buffer.BlockCopy(b, p, refs, 0, refs.Length * 2); p += refs.Length * 2;
            res.Add(new GoldenSection(kind, rate, skip, frames, flags, refs));
        }
        return res;
    }

    /// <summary>
    /// The golden file holds runs of real DRM AAC frames (mono, stereo, SBR) and every fourth output sample that the reference decoder faad2 produced for them (16-bit);
    /// decoding must stay within one LSB (rms) of it, and frames that faad2 rejects (CRC, syntax) must be rejected too. Written by <c>Write_golden_file</c> from the offline faad2 output.
    /// </summary>
    [Fact]
    public void Golden_frames_decode_like_faad2()
    {
        var sections = LoadGolden(); if (sections == null) return; var report = new List<string>(); var s = 0;
        foreach (var sec in sections)
        {
            var dec = new DrmAacDecoder(sec.Rate, sec.Kind == 2 || sec.Kind == 4, sec.Kind >= 3, sec.Kind == 5); var outCh = dec.OutputChannels; var perFrame = dec.FrameSamples / 4 * outCh; double worst = 0;
            for (var i = 0; i < sec.Frames.Count; i++)
            {
                var pcm = dec.DecodeFrame(sec.Frames[i].data, sec.Frames[i].crc, out var ok);
                Assert.True((sec.Flags[i] != 1) == ok, $"section {s} (kind {sec.Kind}) frame {i}: faad2 rejected {sec.Flags[i] == 1}, ours ok {ok} ({dec.LastError})");
                if (i < sec.Skip || sec.Flags[i] != 0) continue; double num = 0;
                for (var k = 0; k < dec.FrameSamples / 4; k++) for (var c = 0; c < outCh; c++) { var d = pcm[4 * k * outCh + c] - sec.Ref[i * perFrame + k * outCh + c]; num += d * d; }
                worst = Math.Max(worst, Math.Sqrt(num / perFrame));
            }
            report.Add($"section {s} (kind {sec.Kind}, {sec.Frames.Count} frames): worst rms difference {worst:0.000} LSB");
            Assert.True(worst < 1.0, report[^1]); s++;
        }
        _out.WriteLine(string.Join("\n", report));
    }

    /// <summary>Audio mode "parametric stereo" before any PS data has arrived (or with a stream that has none): both output channels carry the mono SBR signal.</summary>
    [Fact]
    public void Parametric_stereo_mode_without_ps_data_repeats_the_mono_signal()
    {
        var sbr = LoadGolden()?.FirstOrDefault(x => x.Kind == 3); if (sbr == null) return;
        var mono = new DrmAacDecoder(sbr.Rate, false, true, false); var ps = new DrmAacDecoder(sbr.Rate, false, true, true); Assert.Equal(2, ps.OutputChannels); Assert.Equal(1920, ps.FrameSamples);
        foreach (var (d, c) in sbr.Frames)
        {
            var m = mono.DecodeFrame(d, c, out var ok1); var s = ps.DecodeFrame(d, c, out var ok2); Assert.Equal(ok1, ok2); Assert.Equal(1920, m.Length); Assert.Equal(3840, s.Length);
            for (var k = 0; k < 1920; k++) { Assert.Equal(m[k], s[2 * k]); Assert.Equal(m[k], s[2 * k + 1]); }
        }
    }

    /// <summary>Damaged frames (random bytes, flipped bits in the spectral data, flipped bits in the SBR data) must never throw or hang: they are rejected or decoded to something finite.</summary>
    [Fact]
    public void Damaged_frames_never_throw()
    {
        var rnd = new Random(99); var golden = LoadGolden(); var tested = 0;
        // random bytes with a CRC that is right for a random prefix: mostly syntax errors, sometimes a deep parse
        foreach (var (stereo, sbr) in new[] { (false, false), (true, false), (false, true) })
        {
            var dec = new DrmAacDecoder(24000, stereo, sbr, false);
            for (var t = 0; t < 600; t++)
            {
                var d = new byte[20 + rnd.Next(300)]; rnd.NextBytes(d); d[0] &= 0x7F; var bitsForCrc = rnd.Next(10, 160); var crc = DrmAacDecoder.ComputeCrc(d, 0, bitsForCrc);
                var pcm = dec.DecodeFrame(d, rnd.Next(4) == 0 ? crc : (byte)rnd.Next(256), out _); Assert.Equal(dec.FrameSamples * dec.OutputChannels, pcm.Length); Assert.All(pcm, v => Assert.True(float.IsFinite(v))); tested++;
            }
        }
        if (golden == null) { _out.WriteLine($"{tested} random frames"); return; }
        foreach (var sec in golden)
        {
            var dec = new DrmAacDecoder(sec.Rate, sec.Kind == 2, sec.Kind == 3, false); var probe = new DrmAacDecoder(sec.Rate, sec.Kind == 2, sec.Kind == 3, false);
            for (var round = 0; round < 12; round++)
                for (var i = 0; i < sec.Frames.Count; i++)
                {
                    var d = (byte[])sec.Frames[i].data.Clone(); probe.DecodeFrame(d, sec.Frames[i].crc, out var good); if (!good) continue;
                    var from = (round & 1) == 0 ? probe.Marks[2] / 8 : Math.Max(0, d.Length - 12);                   // behind the CRC-protected part (spectral data) or at the end (SBR data)
                    for (var k = 0; k < 1 + round % 4; k++) { var p = from + rnd.Next(Math.Max(1, d.Length - from)); if (p < d.Length) d[p] ^= (byte)(1 << rnd.Next(8)); }
                    var pcm = dec.DecodeFrame(d, sec.Frames[i].crc, out _); Assert.Equal(dec.FrameSamples * dec.OutputChannels, pcm.Length); Assert.All(pcm, v => Assert.True(float.IsFinite(v))); tested++;
                }
        }
        _out.WriteLine($"{tested} damaged frames decoded without an exception");
    }

    // ------------------------------------------------------------------------------------------------- offline tools (environment controlled)

    /// <summary>Reads the output of the faad2 harness (C:\fl\aacdrm\ref.c): per frame error, channels, sample count and the floats (scaled to 16-bit).</summary>
    internal static List<(int err, int ch, float[] pcm)> ReadRef(string path)
    {
        var b = File.ReadAllBytes(path); var list = new List<(int, int, float[])>(); var p = 0;
        while (p + 12 <= b.Length)
        {
            var e = BitConverter.ToInt32(b, p); var c = BitConverter.ToInt32(b, p + 4); var n = BitConverter.ToInt32(b, p + 8); p += 12;
            var f = new float[n]; Buffer.BlockCopy(b, p, f, 0, 4 * n); p += 4 * n; for (var i = 0; i < n; i++) f[i] *= 32768f; list.Add((e, c, f));
        }
        return list;
    }

    /// <summary>Frame log of the faad shim: init records (0xFFFF, 0, mode, rate) and frame records (u16 length, crc, data).</summary>
    internal static List<(int mode, int rate, List<(byte[] data, byte crc)> frames)> ReadFrameLog(string path)
    {
        var b = File.ReadAllBytes(path); var p = 0; var res = new List<(int, int, List<(byte[], byte)>)>();
        while (p + 2 <= b.Length)
        {
            var len = b[p] | b[p + 1] << 8;
            if (len == 0xFFFF) { if (p + 8 > b.Length) break; res.Add((b[p + 3], b[p + 4] | b[p + 5] << 8 | b[p + 6] << 16, new())); p += 8; continue; }
            if (p + 3 + len > b.Length || res.Count == 0) break;
            res[^1].Item3.Add((b.AsSpan(p + 3, len).ToArray(), b[p + 2])); p += 3 + len;
        }
        return res;
    }

    /// <summary>Compares the decoder's output with the faad2 output frame by frame (all channels); returns a one-line summary.</summary>
    internal string CompareWithRef(string name, List<(byte[] data, byte crc)> frames, DrmAacDecoder dec, List<(int err, int ch, float[] pcm)> refs, int skipFirst = 1)
    {
        _diag = 0; var headers = ""; var hdrCount = 0; var rejected = ""; int crcBad = 0, compared = 0, errMismatch = 0; double worst = 0; var worstAt = -1; var hist = new int[6]; var nOut = dec.OutputChannels;
        for (var i = 0; i < frames.Count && i < refs.Count; i++)
        {
            var pcm = dec.DecodeFrame(frames[i].data, frames[i].crc, out var ok); if (!ok) { crcBad++; if (crcBad <= 30) rejected += i + " "; } if (dec.LastSbrHeader && hdrCount++ < 40) headers += i + " ";
            var (err, ch, rp) = refs[i];
            if ((err != 0) == ok) { errMismatch++; if (errMismatch < 6) _out.WriteLine($"{name} frame {i}: ours ok={ok} ({dec.LastError}), faad error {err}"); }
            if (err != 0 || rp.Length == 0 || !ok || i < skipFirst) continue;
            double num = 0, den = 0;
            for (var k = 0; k < pcm.Length / nOut; k++)
                for (var c = 0; c < nOut; c++) { var x = (double)rp[k * ch + Math.Min(c, ch - 1)]; var y = pcm[k * nOut + c]; num += (x - y) * (x - y); den += x * x; }
            var rel = den > 0 ? Math.Sqrt(num / den) : (num > 0 ? 1 : 0); compared++;
            hist[rel < 1e-6 ? 0 : rel < 1e-5 ? 1 : rel < 1e-4 ? 2 : rel < 1e-3 ? 3 : rel < 1e-2 ? 4 : 5]++;
            if (rel > worst) { worst = rel; worstAt = i; }
            if (rel > 1e-3 && _diag++ < 8) _out.WriteLine($"{name} frame {i} len {frames[i].data.Length}: rel {rel:0.000e+0} tns {dec.TnsFrames}");
        }
        _out.WriteLine($"{name}: rejected frames: {rejected}; frames with an SBR header: {headers}");
        return $"{name}: {frames.Count} frames, ours rejected {crcBad}, compared {compared}, error status differs {errMismatch}; relative rms <1e-6 {hist[0]}, <1e-5 {hist[1]}, <1e-4 {hist[2]}, <1e-3 {hist[3]}, <1e-2 {hist[4]}, more {hist[5]}; worst {worst:0.0e+0} at frame {worstAt}; TNS frames {dec.TnsFrames}, short-window frames {dec.ShortFrames}, SBR failed {dec.SbrFailures}";
    }

    private static string? DumpDir() { var d = Environment.GetEnvironmentVariable("DRMAAC_DUMP"); return string.IsNullOrEmpty(d) ? null : d; }

    [Theory]
    [InlineData(PosFile, "pos")]
    [InlineData(ZeroFile, "zero")]
    public void Dump_frames_for_the_reference_decoder(string file, string name)
    {
        var dir = DumpDir(); if (dir == null) return; var r = Frames(file); if (r == null) return;
        using (var fs = File.Create(Path.Combine(dir, name + ".bin")))
            foreach (var f in r.Value.frames) { fs.WriteByte((byte)(f.Data.Length & 255)); fs.WriteByte((byte)(f.Data.Length >> 8)); fs.WriteByte(f.Crc); fs.Write(f.Data); }
        if (name == "pos")
        {
            using var fs = File.Create(Path.Combine(dir, "stereo.bin"));
            foreach (var f in StereoFrames(r.Value.frames, 600)) { fs.WriteByte((byte)(f.data.Length & 255)); fs.WriteByte((byte)(f.data.Length >> 8)); fs.WriteByte(f.crc); fs.Write(f.data); }
        }
        _out.WriteLine($"{name}: {r.Value.frames.Count} frames; {r.Value.audio}");
    }

    [Theory]
    [InlineData(PosFile, "pos")]
    [InlineData(ZeroFile, "zero")]
    public void Compare_mono_with_faad2(string file, string name)
    {
        var dir = DumpDir(); if (dir == null) return; var refPath = Path.Combine(dir, name + ".ref"); if (!File.Exists(refPath)) return;
        var r = Frames(file); if (r == null) return;
        _out.WriteLine(CompareWithRef(name, Pairs(r.Value.frames), new DrmAacDecoder(r.Value.audio.SampleRateHz, false, false, false), ReadRef(refPath)));
    }

    [Fact]
    public void Compare_stereo_with_faad2()
    {
        var dir = DumpDir(); if (dir == null) return; var refPath = Path.Combine(dir, "stereo.ref"); if (!File.Exists(refPath)) return;
        var r = Frames(PosFile); if (r == null) return; var frames = StereoFrames(r.Value.frames, 600);
        _out.WriteLine(CompareWithRef("stereo", frames, new DrmAacDecoder(24000, true, false, false), ReadRef(refPath)));
    }

    /// <summary>Frame logs written by Dream's decoder library shim (one directory per recording and input mode): decodes every init segment and compares with faad2's output.</summary>
    [Fact]
    public void Compare_dream_logs_with_faad2()
    {
        var dir = DumpDir(); if (dir == null) return; var logs = Path.Combine(dir, "logs"); if (!Directory.Exists(logs)) return;
        foreach (var f in Directory.GetFiles(logs, "*.log").OrderBy(x => x))
        {
            var segs = ReadFrameLog(f); var seg = 0;
            foreach (var (mode, rate, frames) in segs)
            {
                var refPath = f + "." + seg + ".ref"; seg++; if (!File.Exists(refPath) || frames.Count < 5) continue;
                var dec = new DrmAacDecoder(rate, mode == 2 || mode == 4, mode >= 3, mode == 5);
                _out.WriteLine(CompareWithRef(Path.GetFileName(f) + "#" + (seg - 1) + $" mode {mode} {rate} Hz", frames, dec, ReadRef(refPath)));
            }
        }
    }

    /// <summary>Finds a run of <paramref name="n"/> frames from which a fresh decoder reproduces faad2's output (after <paramref name="skip"/> warm-up frames) and that uses TNS / short windows.</summary>
    private int FindWindow(List<(byte[] data, byte crc)> frames, List<(int err, int ch, float[] pcm)> refs, int kind, int rate, int n, int skip, int from, out int tns, out int shorts)
    {
        tns = shorts = 0;
        for (var a = from; a + n < frames.Count && a < from + 600; a++)
        {
            var dec = new DrmAacDecoder(rate, kind == 2 || kind == 4, kind >= 3, kind == 5); var good = true;
            for (var i = 0; i < n && good; i++)
            {
                var pcm = dec.DecodeFrame(frames[a + i].data, frames[a + i].crc, out var ok); var (err, ch, rp) = refs[a + i];
                if (!ok || err != 0 || rp.Length == 0 || dec.LastSbrFailed) { good = false; if (kind == 3 && a % 10 == 0 && a < 120) _out.WriteLine($"  window {a}: frame {i} ok {ok} err {err} sbrFailed {dec.LastSbrFailed}"); break; }
                if (i < skip) continue; double num = 0, den = 0;
                for (var k = 0; k < pcm.Length / dec.OutputChannels; k++) for (var c = 0; c < dec.OutputChannels; c++) { var x = (double)rp[k * ch + Math.Min(c, ch - 1)]; var y = pcm[k * dec.OutputChannels + c]; num += (x - y) * (x - y); den += x * x; }
                if (den == 0 || Math.Sqrt(num / den) > 1e-5) { good = false; if (kind == 3 && a % 10 == 0 && a < 120) _out.WriteLine($"  window {a}: frame {i} rel {Math.Sqrt(num / den):0.0e+0}"); }
            }
            if (good && dec.TnsFrames >= (kind == 3 ? 3 : 2) && dec.ShortFrames >= (kind == 3 ? 0 : 2)) { tns = dec.TnsFrames; shorts = dec.ShortFrames; return a; }
        }
        return -1;
    }

    /// <summary>Builds TestData/drm_aac_golden.bin from the offline faad2 output (see <see cref="Golden_frames_decode_like_faad2"/>): DRMAAC_FIXTURE_OUT is the file to write.</summary>
    [Fact]
    public void Write_golden_file()
    {
        var outPath = Environment.GetEnvironmentVariable("DRMAAC_FIXTURE_OUT"); var dir = DumpDir(); if (string.IsNullOrEmpty(outPath) || dir == null) return;
        var sections = new List<(int kind, int rate, int skip, List<(byte[] data, byte crc)> frames, List<(int err, int ch, float[] pcm)> refs)>();
        var mono = Frames(PosFile); if (mono == null) return;
        sections.Add((1, 24000, 3, Pairs(mono.Value.frames), ReadRef(Path.Combine(dir, "pos.ref"))));
        sections.Add((2, 24000, 3, StereoFrames(mono.Value.frames, 600), ReadRef(Path.Combine(dir, "stereo.ref"))));
        var hiLog = Path.Combine(dir, "logs", "TestA_c8.log");               // a mode A recording at a high bit rate: virtual codebooks with an escape that does not fit its segment
        if (File.Exists(hiLog + ".3.ref")) { var seg = ReadFrameLog(hiLog)[3]; sections.Add((1, seg.rate, 3, seg.frames, ReadRef(hiLog + ".3.ref"))); }
        var sbrLog = Path.Combine(dir, "logs", "DW_ModeB_10kHz_c0_notext.log"); var sbrRef = sbrLog + ".0.ref";          // AAC + SBR mono; the 4 text bytes that Dream leaves on every tenth frame are taken off
        if (File.Exists(sbrLog) && File.Exists(sbrRef)) { var seg = ReadFrameLog(sbrLog)[0]; sections.Add((3, seg.rate, 6, seg.frames, ReadRef(sbrRef))); }
        using var fs = File.Create(outPath); fs.Write("DAG1"u8); fs.WriteByte((byte)sections.Count);
        foreach (var (kind, rate, skip, frames, refs) in sections)
        {
            // an SBR run has to start at the beginning of the stream (the SBR envelopes are coded relative to the previous frames); the others start anywhere
            var n = kind == 3 ? 60 : 50; int tns = 0, shorts = 0; var a = kind == 3 ? 0 : FindWindow(frames, refs, kind, rate, n, skip, 20, out tns, out shorts); Assert.True(a >= 0, $"no window for kind {kind}");
            var dec = new DrmAacDecoder(rate, kind == 2 || kind == 4, kind >= 3, kind == 5); var outCh = dec.OutputChannels;
            fs.WriteByte((byte)kind); fs.Write(BitConverter.GetBytes(rate)); fs.Write(BitConverter.GetBytes((ushort)n)); fs.WriteByte((byte)skip);
            for (var i = 0; i < n; i++) { var f = frames[a + i]; fs.Write(BitConverter.GetBytes((ushort)f.data.Length)); fs.WriteByte(f.crc); fs.Write(f.data); }
            for (var i = 0; i < n; i++) fs.WriteByte((byte)(refs[a + i].err != 0 ? 1 : refs[a + i].pcm.Length == 0 ? 2 : 0));
            for (var i = 0; i < n; i++)
            {
                var (_, ch, rp) = refs[a + i]; var buf = new short[dec.FrameSamples / 4 * outCh];
                if (rp.Length > 0) for (var k = 0; k < dec.FrameSamples / 4; k++) for (var c = 0; c < outCh; c++) buf[k * outCh + c] = (short)Math.Clamp((int)Math.Round(rp[4 * k * ch + Math.Min(c, ch - 1)]), short.MinValue, short.MaxValue);
                var bytes = new byte[buf.Length * 2]; Buffer.BlockCopy(buf, 0, bytes, 0, bytes.Length); fs.Write(bytes);
            }
            _out.WriteLine($"section kind {kind}: frames {a}..{a + n - 1} ({tns} with TNS, {shorts} short-window)");
        }
    }

    // ------------------------------------------------------------------------------------------------- tests that need no recording

    [Fact]
    public void Crc_is_the_inverted_g8_remainder()
    {
        // the receiver's bit-wise CRC (DrmCoding.Crc, used for the FAC) and the byte-wise table version here must agree on any bit string
        var rnd = new Random(7);
        for (var t = 0; t < 50; t++)
        {
            var data = new byte[1 + rnd.Next(40)]; rnd.NextBytes(data); var nBits = rnd.Next(1, data.Length * 8 + 1);
            var bits = new byte[nBits]; for (var i = 0; i < nBits; i++) bits[i] = (byte)(data[i >> 3] >> (7 - (i & 7)) & 1);
            var expected = (byte)DrmCoding.Crc(bits, nBits, 8);
            Assert.Equal(expected, DrmAacDecoder.ComputeCrc(data, 0, nBits)); Assert.True(DrmAacDecoder.CheckCrc(data, 0, nBits, expected));
            Assert.False(DrmAacDecoder.CheckCrc(data, 0, nBits, (byte)(expected ^ 1)));
        }
    }

    [Fact]
    public void Super_frame_with_unequal_error_protection_is_split_into_the_frames()
    {
        var rnd = new Random(11);
        foreach (var (numFrames, text) in new[] { (10, true), (10, false), (5, true) })
        {
            var frames = Enumerable.Range(0, numFrames).Select(_ => { var d = new byte[60 + rnd.Next(80)]; rnd.NextBytes(d); return d; }).ToArray(); var crcs = new byte[numFrames]; rnd.NextBytes(crcs);
            var headerBytes = ((numFrames - 1) * 12 + (numFrames == 10 ? 4 : 0) + 7) / 8; var higher = 9; var lengthPartA = headerBytes + numFrames * (higher + 1);
            // header with the borders, then part A: [first bytes of frame f][crc f], then part B: the rest of every frame, then the text message bytes
            var sf = new List<byte>(); var bits = new Bits(); var border = 0;
            for (var f = 0; f < numFrames - 1; f++) { border += frames[f].Length; bits.Write(border & 0xFFF, 12); }
            if (numFrames == 10) bits.Write(0, 4);
            sf.AddRange(bits.ToBytes());
            for (var f = 0; f < numFrames; f++) { sf.AddRange(frames[f].Take(higher)); sf.Add(crcs[f]); }
            for (var f = 0; f < numFrames; f++) sf.AddRange(frames[f].Skip(higher));
            if (text) sf.AddRange(new byte[] { 1, 2, 3, 4 });
            var split = DrmAacSuperframe.Split(sf.ToArray(), numFrames, text, lengthPartA); Assert.NotNull(split); Assert.Equal(numFrames, split!.Count);
            for (var f = 0; f < numFrames; f++) { Assert.Equal(frames[f], split[f].Data); Assert.Equal(crcs[f], split[f].Crc); }
            // the same frames in the equal error protection layout
            var eep = new List<byte>(sf.Take(headerBytes)); eep.AddRange(crcs); foreach (var fr in frames) eep.AddRange(fr); if (text) eep.AddRange(new byte[] { 1, 2, 3, 4 });
            var split2 = DrmAacSuperframe.Split(eep.ToArray(), numFrames, text); Assert.NotNull(split2);
            for (var f = 0; f < numFrames; f++) { Assert.Equal(frames[f], split2![f].Data); Assert.Equal(crcs[f], split2[f].Crc); }
            Assert.Equal(split2!.Select(x => x.Data.Length), DrmAacSuperframe.Split(eep.ToArray(), numFrames, text, 0)!.Select(x => x.Data.Length));
        }
    }

    [Fact]
    public void Drm_parametric_stereo_tables_have_the_sizes_the_algorithm_expects()
    {
        Assert.Equal(14, DrmPsTables.f_huffman_sa.Length / 2); Assert.Equal(14, DrmPsTables.t_huffman_sa.Length / 2);
        Assert.Equal(28, DrmPsTables.f_huffman_pan.Length / 2); Assert.Equal(28, DrmPsTables.t_huffman_pan.Length / 2);
        Assert.Equal(16, DrmPsTables.sa_quant.Length); Assert.Equal(16, DrmPsTables.sa_sqrt_1_minus.Length); Assert.Equal(46, DrmPsTables.g_decayslope.Length);
        foreach (var t in new[] { DrmPsTables.pan_pow_2_pos, DrmPsTables.pan_pow_2_neg, DrmPsTables.pan_pow_2_30_pos, DrmPsTables.pan_pow_2_30_neg }) Assert.Equal(40, t.Length);
        Assert.Equal(20, DrmPsTables.pan_quant_class.Length); Assert.Equal(64, DrmPsTables.pan_inv_freq.Length); Assert.Equal(46, DrmPsTables.sa_inv_freq.Length); Assert.Equal(9, DrmPsTables.sa_freq_scale.Length);
        Assert.Equal(192, DrmPsTables.Q_Fract_allpass_Re.Length); Assert.Equal(192, DrmPsTables.Q_Fract_allpass_Im.Length); Assert.Equal(64, DrmPsTables.Phi_Fract_Re.Length); Assert.Equal(3, DrmPsTables.delay_length.Length);
        // every Huffman tree ends in leaves (negative entries; the symbol is the entry + 15, i.e. -14..14) and every internal node is reachable
        foreach (var t in new[] { DrmPsTables.f_huffman_sa, DrmPsTables.t_huffman_sa, DrmPsTables.f_huffman_pan, DrmPsTables.t_huffman_pan })
        {
            var leaves = new HashSet<int>(); var reached = new HashSet<int> { 0 };
            for (var i = 0; i < t.Length; i++) { if (t[i] < 0) { Assert.InRange(t[i] + 15, -14, 14); leaves.Add(t[i]); } else { Assert.InRange((int)t[i], 1, t.Length / 2 - 1); reached.Add(t[i]); } }
            Assert.Equal(t.Length / 2, reached.Count); Assert.Equal(t.Length / 2 + 1, leaves.Count);
        }
    }

    /// <summary>The DRM parametric stereo tool turns a mono QMF signal into two channels whose sum is close to the input and that differ when ambience / panorama data say so.</summary>
    [Fact]
    public void Drm_parametric_stereo_pans_and_adds_ambience_to_a_mono_signal()
    {
        var rnd = new Random(3); var ps = new DrmPs();
        float[][][] NewX() => Jag.New<float>(38, 64, 2);
        var data = new List<byte>(); var w = new Bits();
        // SA on, PAN on; both frequency differential: SA index 4 in band 0 then constant (code 0 = "0"), PAN index +3 in band 0 (positive: code "1110"?) -> use the tables to write codes
        byte[] Code(sbyte[] tree, int symbol) { var path = new List<byte>(); bool Find(int node, List<byte> p) { for (var b = 0; b < 2; b++) { var e = tree[2 * node + b]; p.Add((byte)b); if (e < 0 ? e + 15 == symbol : Find(e, p)) return true; p.RemoveAt(p.Count - 1); } return false; } Assert.True(Find(0, path)); return path.ToArray(); }
        void Put(byte[] code) { foreach (var b in code) w.Write(b, 1); }
        w.Write(1, 1); w.Write(1, 1);                                              // enable SA, enable PAN
        w.Write(0, 1); Put(Code(DrmPsTables.f_huffman_sa, 4)); for (var b = 1; b < 8; b++) Put(Code(DrmPsTables.f_huffman_sa, 0));   // SA, df: index 4 then a delta of 0 in every other band
        w.Write(0, 1); Put(Code(DrmPsTables.f_huffman_pan, 3)); for (var b = 1; b < 20; b++) Put(Code(DrmPsTables.f_huffman_pan, 0));
        var bytes = w.ToBytes(); var br = new AacBitReader(bytes, 0, bytes.Length); var read = ps.Decode(new SbrBits(br));
        Assert.True(read > 20 && read <= bytes.Length * 8, $"read {read} of {bytes.Length * 8} bits");
        double eIn = 0, eL = 0, eR = 0; var xl = NewX(); var xr = NewX();
        for (var frame = 0; frame < 3; frame++)
        {
            xl = NewX(); xr = NewX();
            for (var s = 0; s < 30; s++) for (var b = 0; b < 64; b++) { xl[s][b][0] = (float)(rnd.NextDouble() * 2 - 1) * 1000; xl[s][b][1] = (float)(rnd.NextDouble() * 2 - 1) * 1000; }
            for (var s = 0; s < 30; s++) for (var b = 0; b < 64; b++) eIn += xl[s][b][0] * (double)xl[s][b][0] + xl[s][b][1] * (double)xl[s][b][1];
            if (frame > 0) { br = new AacBitReader(bytes, 0, bytes.Length); ps.Decode(new SbrBits(br)); }   // the same parameters again: time-differential would need another stream
            ps.Process(false, xl, xr);
            for (var s = 0; s < 30; s++) for (var b = 0; b < 64; b++) { eL += xl[s][b][0] * (double)xl[s][b][0] + xl[s][b][1] * (double)xl[s][b][1]; eR += xr[s][b][0] * (double)xr[s][b][0] + xr[s][b][1] * (double)xr[s][b][1]; Assert.True(float.IsFinite(xl[s][b][0]) && float.IsFinite(xr[s][b][1])); }
        }
        _out.WriteLine($"energy in {eIn:0.0e+0}, left {eL:0.0e+0}, right {eR:0.0e+0}");
        Assert.True(eL > 0 && eR > 0 && Math.Abs(eL - eR) / (eL + eR) > 0.01, $"in {eIn:0.0e+0} left {eL:0.0e+0} right {eR:0.0e+0}");      // a panorama index of +3 moves the energy to one side
        Assert.InRange((eL + eR) / eIn, 0.3, 3.0);
        // without data nothing changes: both channels are copies of the mono signal
        var plain = new DrmPs(); var a = NewX(); var b2 = NewX(); a[5][7][0] = 3; plain.Process(false, a, b2); Assert.Equal(3f, b2[5][7][0]);
    }

    [Fact]
    public void Survey_which_recordings_carry_aac()
    {
        if (Environment.GetEnvironmentVariable("DRMAAC_SURVEY") != "1") return; var dir = Samples(); if (dir == null) return;
        foreach (var path in Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).OrderBy(p => p))
        {
            try
            {
                var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); DrmSdcInfo? sdc = null; var msc = 0; var aac = 0; DrmAudioInfo? a = null;
                rx.SdcDecoded += s => { sdc = s; a = s.Audio.Values.FirstOrDefault() ?? a; };
                rx.MscFrameDecoded += f => { msc++; var au = sdc?.Audio.Values.FirstOrDefault(); if (au != null && au.Coding == 0) aac++; };
                for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
                _out.WriteLine($"{Path.GetFileName(path)}: MSC {msc}, AAC superframes {aac}, locked {rx.Locked} {rx.Mode}; audio {(a != null ? a.ToString() : "-")}; SDC {(sdc != null ? "yes" : "no")}");
            }
            catch (Exception e) { _out.WriteLine(Path.GetFileName(path) + ": " + e.GetType().Name + " " + e.Message); }
        }
    }
}
