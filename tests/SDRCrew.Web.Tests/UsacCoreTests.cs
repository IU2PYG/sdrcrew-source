using SDRCrew.Web.Services.Aac;
using SDRCrew.Web.Services.Aac.Usac;
using SDRCrew.Web.Services.Drm;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>
/// USAC / xHE-AAC frequency domain core decoder against the Ittiam libxaac reference decoder.
/// The reference material lives in research_notes/xheaac (git-ignored); every test skips silently when it is absent.
///
/// * research_notes/xheaac/usac/*.raw|meta|pcm.f32|bits.txt : streams made with the libxaac ENCODER in "usac_fd" mode (the access units without the
///   audio pre-roll unit), decoded with an instrumented libxaac whose core output (time domain, before eSBR) and bit position after the core data were dumped.
///   The real DRM recording (crn1.raw) cannot serve as a FD oracle: every one of its access units is an LPD (ACELP/TCX) frame.
/// </summary>
public class UsacCoreTests
{
    private readonly ITestOutputHelper _out;
    public UsacCoreTests(ITestOutputHelper o) { _out = o; }

    private static string? Dir()
    {
        foreach (var d0 in new[] { @"F:\Source\SdrHub\research_notes\xheaac" })
            if (Directory.Exists(d0)) return d0;
        var d = AppContext.BaseDirectory;
        for (var i = 0; i < 9 && d != null; i++, d = Path.GetDirectoryName(d))
        {
            var q = Path.Combine(d, "research_notes", "xheaac");
            if (Directory.Exists(q)) return q;
        }
        return null;
    }

    private sealed class Stream
    {
        public byte[] Config = Array.Empty<byte>();
        public List<byte[]> Aus = new();
        public float[]? CorePcm;
        public List<int> RemainingBits = new();
    }

    private static Stream? Load(string rawName, string metaName, string? pcmName, string? bitsName)
    {
        var dir = Dir(); if (dir == null) return null;
        string P(string n) => Path.Combine(dir, n);
        if (!File.Exists(P(rawName)) || !File.Exists(P(metaName))) return null;
        var s = new Stream(); var b = File.ReadAllBytes(P(rawName)); var cfgLen = 0; var sizes = new List<int>();
        foreach (var line in File.ReadAllLines(P(metaName)))
        {
            if (line.StartsWith("-dec_info_init:")) cfgLen = int.Parse(line.Substring(15));
            else if (line.StartsWith("-ia_mp4_stsz_size:")) sizes.Add(int.Parse(line.Substring(18)));
        }
        s.Config = b[..cfgLen]; var pos = cfgLen;
        foreach (var n in sizes) { s.Aus.Add(b[pos..(pos + n)]); pos += n; }
        if (pcmName != null)
        {
            if (!File.Exists(P(pcmName))) return null;
            var pb = File.ReadAllBytes(P(pcmName)); s.CorePcm = new float[pb.Length / 4]; Buffer.BlockCopy(pb, 0, s.CorePcm, 0, pb.Length);
        }
        if (bitsName != null)
        {
            if (!File.Exists(P(bitsName))) return null;
            foreach (var line in File.ReadAllLines(P(bitsName))) { var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries); if (p.Length >= 2) s.RemainingBits.Add(int.Parse(p[1])); }
        }
        return s;
    }

    // ---- minimal AudioSpecificConfig (AOT 42) / UsacConfig reader: what the core needs
    private static readonly int[] UsacRates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350, 0, 0, 57600, 51200, 40000, 38400, 34150, 28800, 25600, 20000, 19200, 17075, 14400, 12800, 9600 };

    private sealed class AscInfo { public int OutRate, CoreSbrFrameLengthIndex, ExtBefore, ExtAfter; public bool NoiseFilling, Stereo; }

    private static AscInfo ParseAsc(byte[] asc)
    {
        var pos = 0;
        int Bits(int n) { var v = 0; for (var i = 0; i < n; i++) { v = (v << 1) | ((asc[pos >> 3] >> (7 - (pos & 7))) & 1); pos++; } return v; }
        int Esc(int a, int b, int c) { var v = Bits(a); if (v == (1 << a) - 1) { var w = Bits(b); v += w; if (w == (1 << b) - 1) v += Bits(c); } return v; }
        var aot = Bits(5); if (aot == 31) aot = 32 + Bits(6); Assert.Equal(42, aot);
        var sfi = Bits(4); if (sfi == 15) Bits(24);
        var chCfg = Bits(4);
        var info = new AscInfo { Stereo = chCfg == 2 };
        var usi = Bits(5); info.OutRate = usi == 31 ? Bits(24) : UsacRates[usi];
        info.CoreSbrFrameLengthIndex = Bits(3);
        var sbr = info.CoreSbrFrameLengthIndex >= 2;
        Assert.True(Bits(5) is 1 or 2 or 0);
        var n = Esc(4, 8, 16) + 1; var seenSce = false;
        for (var i = 0; i < n; i++)
        {
            var t = Bits(2);
            if (t == 0 || t == 1)
            {
                Assert.Equal(0, t); Bits(1); info.NoiseFilling = Bits(1) == 1; seenSce = true;
                if (sbr) { Bits(3); Bits(8); var x1 = Bits(1); var x2 = Bits(1); if (x1 == 1) Bits(5); if (x2 == 1) Bits(6); }
            }
            else if (t == 3)
            {
                Esc(4, 8, 16); var len = Esc(4, 8, 16); if (Bits(1) == 1) Esc(8, 16, 0); Bits(1); pos += 8 * len;
                if (seenSce) info.ExtAfter++; else info.ExtBefore++;
            }
            else throw new NotSupportedException();
        }
        return info;
    }

    private static UsacCoreDecoder MakeDecoder(AscInfo a, out int coreRate)
    {
        var cfg = new DrmXheaacConfig { CoreSbrFrameLengthIndex = a.CoreSbrFrameLengthIndex, NoiseFilling = a.NoiseFilling, Stereo = a.Stereo, ExtElements = a.ExtAfter };
        coreRate = cfg.SbrRatioNum switch { 2 => a.OutRate / 2, 4 => a.OutRate / 4, 8 => a.OutRate * 3 / 8, _ => a.OutRate };
        // the same through the DRM configuration constructor when the stream has the DRM element layout, else through the general one
        if (a.ExtBefore == 0 && a.CoreSbrFrameLengthIndex != 0) return new UsacCoreDecoder(cfg, a.OutRate);
        return new UsacCoreDecoder(a.CoreSbrFrameLengthIndex is 0 or 2 ? 768 : 1024, coreRate, a.NoiseFilling, a.ExtAfter, false, a.ExtBefore);
    }

    /// <summary>Decodes a whole stream and compares it with the reference; returns the worst relative RMS error over all access units.</summary>
    private double Compare(string name, bool expectShort, out int[] seqCount) => Compare(name, name + ".raw", name + ".meta", name + ".pcm.f32", name + ".bits.txt", expectShort, out seqCount);

    private double Compare(string name, string rawName, string metaName, string pcmName, string bitsName, bool expectShort, out int[] seqCount, bool report = false)
    {
        var s = Load(rawName, metaName, pcmName, bitsName);
        seqCount = new int[5];
        if (s == null) return -1;
        var asc = ParseAsc(s.Config);
        var dec = MakeDecoder(asc, out var coreRate);
        var ccfl = dec.FrameLength;
        var n = Math.Min(s.Aus.Count, s.CorePcm!.Length / ccfl); Assert.True(n >= 100, "too few access units: " + n);
        double worst = 0; var nfFrames = 0; var sbrMismatch = 0; var tnsFrames = 0; var shapes = new int[2]; var failures = new List<string>(); var gainMax = 0;
        for (var i = 0; i < n; i++)
        {
            var au = s.Aus[i];
            var pcm = dec.DecodeAccessUnit(au, out var sbrStart);
            seqCount[dec.LastWindowSequence]++; shapes[dec.LastWindowShape]++; if (dec.LastTnsActive) tnsFrames++;
            gainMax = Math.Max(gainMax, dec.LastGlobalGain); if (dec.LastNoiseLevel > 0) nfFrames++;
            if (s.RemainingBits.Count > i && sbrStart != 8 * au.Length - s.RemainingBits[i])
            { sbrMismatch++; if (sbrMismatch <= 5) _out.WriteLine($"{name} AU {i}: sbrStartBit {sbrStart} expected {8 * au.Length - s.RemainingBits[i]}"); }
            // the reference dump is in 16 bit PCM units, the decoder delivers full scale = 1.0
            double se = 0, sr = 0, sxy = 0, sxx = 0;
            for (var k = 0; k < ccfl; k++) { var rv = s.CorePcm[i * ccfl + k]; var mine = (double)pcm[k] * 32768.0; var d = mine - rv; se += d * d; sr += (double)rv * rv; sxy += rv * mine; sxx += mine * mine; }
            if (i < 2) _out.WriteLine($"{name} AU {i}: best scale ref/mine = {(sxx > 0 ? sxy / sxx : 0):G6}");
            var rel = sr > 0 ? Math.Sqrt(se / sr) : Math.Sqrt(se);
            worst = Math.Max(worst, rel);
            if (rel >= 1e-3 && failures.Count < 8) failures.Add($"{name} AU {i}: seq {dec.LastWindowSequence} rel rms error {rel:E3} (ref rms {Math.Sqrt(sr / ccfl):E3})");
        }
        _out.WriteLine($"{name}: ccfl {ccfl}, core {coreRate} Hz, {n} access units, worst rel RMS error {worst:E3}, sbrStartBit mismatches {sbrMismatch}, window sequences [{string.Join(",", seqCount)}] (long,start,short,stop,stop-start), shapes sine/kbd [{shapes[0]},{shapes[1]}], TNS frames {tnsFrames}, frames with noise level > 0: {nfFrames}");
        foreach (var f in failures) _out.WriteLine(f);
        Assert.Equal(0, sbrMismatch);
        Assert.Empty(failures);
        if (expectShort) Assert.True(seqCount[2] > 0, "no short windows in this stream");
        return worst;
    }

    [Theory]
    [InlineData("usac/fdA", false)]       // 48 kHz, 1024 lines, music/speech
    [InlineData("usac/fdB", false)]       // 32 kHz
    [InlineData("usac/fdC", true)]        // 48 kHz with added transients (short windows, start/stop)
    [InlineData("usac/fdD", true)]        // 768 lines, 32 kHz with transients
    [InlineData("usac/fdE", false)]       // low bit rate: many bands quantised to zero, noise filling
    [InlineData("usac/fdF", true)]        // 16 kHz core, transients
    [InlineData("usac/fdG", true)]        // 768 lines, 12 kHz, TNS off
    [InlineData("usac/fdH", false)]       // 8 kHz core (scale factor band table of the 8 kHz row)
    [InlineData("usac/fdI", true)]        // 2:1 eSBR configuration (SBR data follows the core data), transients
    [InlineData("usac/fdJ", true)]        // high bit rate, noise filling off
    [InlineData("usac/fdK", true)]        // trains of transients
    [InlineData("usac/fdL", true)]        // trains of transients, 768 lines
    public void Fd_core_matches_libxaac(string name, bool expectShort) => Compare(name, expectShort, out _);

    /// <summary>
    /// fdM is fdK with the window_sequence field of every LONG_STOP frame that follows a short/start frame changed to LONG_START, which makes the
    /// STOP_START window sequence occur (the Ittiam encoder never produces it). The audio is not meaningful but both decoders must agree.
    /// </summary>
    [Fact]
    public void Stop_start_window_sequence_matches_libxaac()
    {
        var worst = Compare("usac/fdM", true, out var seq);
        if (worst < 0) return;
        Assert.True(seq[4] > 5, "no STOP_START windows: " + seq[4]);
    }

    /// <summary>Damaged access units (flipped bits, truncation, noise) must end in AacException or NotSupportedException, never in another exception, and the decoder must go on afterwards.</summary>
    [Fact]
    public void Damaged_access_units_are_reported_cleanly()
    {
        var s = Load("usac/fdC.raw", "usac/fdC.meta", null, null); if (s == null) return;
        var asc = ParseAsc(s.Config); var dec = MakeDecoder(asc, out _);
        var rnd = new Random(5); var errors = 0; var ok = 0;
        for (var i = 0; i < 200; i++)
        {
            var au = (byte[])s.Aus[i].Clone();
            switch (i % 4)
            {
                case 0: for (var k = 0; k < 3; k++) au[rnd.Next(au.Length)] ^= (byte)(1 << rnd.Next(8)); break;
                case 1: au = au[..rnd.Next(1, au.Length)]; break;
                case 2: rnd.NextBytes(au); break;
            }
            try { dec.DecodeAccessUnit(au, out _); ok++; } catch (AacException) { errors++; } catch (NotSupportedException) { errors++; }
        }
        _out.WriteLine($"damaged units: {ok} decoded, {errors} rejected");
        // after the abuse a clean stream decodes again (the first units need the arithmetic context: restart from a reset)
        dec.Reset();
        for (var i = 0; i < 4; i++) dec.DecodeAccessUnit(s.Aus[i], out _);
    }

    /// <summary>Streams of the libxaac encoder in "usac_switched" mode: frequency domain frames and LPD frames alternate (transitions FD -> LPD and LPD -> FD, FAC).</summary>
    [Theory]
    [InlineData("usac/sw7")]
    [InlineData("usac/sw8")]
    [InlineData("usac/sw9")]
    [InlineData("usac/sw10")]
    [InlineData("usac/sw11")]
    [InlineData("usac/sw12")]
    public void Switched_stream_matches_libxaac(string name)
    {
        var s = Load(name + ".raw", name + ".meta", name + ".pcm.f32", name + ".bits.txt"); if (s == null) return;
        UsacLpdDecoder.ReferenceCompat = true; try {
        var asc = ParseAsc(s.Config); var dec = MakeDecoder(asc, out _); var ccfl = dec.FrameLength;
        var n = Math.Min(s.Aus.Count, s.CorePcm!.Length / ccfl); double worst = 0; var sbrMismatch = 0; var lpdFrames = 0; var lines = new List<string>(); var bad = 0;
        string prevKind = "";
        for (var i = 0; i < n; i++)
        {
            string line; double rel = 0; var kind = "";
            try
            {
                var pcm = dec.DecodeAccessUnit(s.Aus[i], out var sbr);
                kind = dec.LastIsLpd ? "LPD" : "FD"; if (dec.LastIsLpd) lpdFrames++;
                if (sbr != 8 * s.Aus[i].Length - s.RemainingBits[i]) sbrMismatch++;
                double se = 0, sr = 0; for (var k = 0; k < ccfl; k++) { var rv = s.CorePcm[i * ccfl + k]; var d = pcm[k] * 32768.0 - rv; se += d * d; sr += (double)rv * rv; }
                rel = sr > 0 ? Math.Sqrt(se / sr) : Math.Sqrt(se);
                line = $"AU {i}: {kind} seq {dec.LastWindowSequence} mod [{string.Join(",", dec.LastLpdMod)}] rel {rel:E3}";
            }
            catch (Exception e) { line = $"AU {i}: {e.GetType().Name} {e.Message}"; rel = 9; kind = "ERR"; }
            // the frame after an FD frame carries the FAC/overlap of the fixed point reference (its FAC signal has a quantisation step of 1/512 amplified by the LPC synthesis): 1e-2
            if (i >= 3) { if (rel >= (prevKind == "FD" && kind == "LPD" ? 1e-2 : 1e-3)) bad++; worst = Math.Max(worst, rel); }
            if (kind != prevKind || rel >= 1e-3) lines.Add(line);
            prevKind = kind;
        }
        _out.WriteLine($"{name}: ccfl {ccfl}, {n} access units ({lpdFrames} LPD), worst rel RMS error {worst:E3}, frames above 1e-3: {bad}, sbrStartBit mismatches {sbrMismatch}");
        foreach (var l in lines.Take(40)) _out.WriteLine(l);
        Assert.Equal(0, sbrMismatch);
        Assert.Equal(0, bad);
        } finally { UsacLpdDecoder.ReferenceCompat = false; }
    }

    /// <summary>
    /// The other DRM recordings (BBC World Service, DRM 6030 kHz) contain damaged access units and libxaac stops early; compared are the access units
    /// before that. They include isolated frequency domain frames between LPD frames (bbc AU 24: ONLY_LONG after an LPD frame).
    /// </summary>
    [Theory]
    [InlineData("bbc", 1, 24)]            // AU 0 starts in the middle of an LPD sequence (state that the reference leaves undefined)
    [InlineData("drm6030", 0, 30)]           // AU 31 is damaged: libxaac drops it (its dump numbering shifts from there)
    [InlineData("crn1_full", 0, 713)]
    public void Real_DRM_recordings_match_libxaac(string name, int first, int last)
    {
        var s = Load(name + ".raw", name + ".meta", name + ".core_pcm.f32", name + ".au_bits.txt"); if (s == null) return;
        var asc = ParseAsc(s.Config); var dec = MakeDecoder(asc, out _);
        var failures = new List<string>(); double worst = 0; var fd = 0;
        for (var i = 0; i <= last; i++)
        {
            float[] pcm; int sbr;
            try { pcm = dec.DecodeAccessUnit(s.Aus[i], out sbr); } catch (Exception e) { throw new Exception($"{name} AU {i}: {e.Message}", e); }
            if (!dec.LastIsLpd) fd++;
            if (i < first) continue;
            double se = 0, sr = 0; for (var k = 0; k < 1024; k++) { var rv = s.CorePcm![i * 1024 + k]; var d = pcm[k] * 32768.0 - rv; se += d * d; sr += rv * (double)rv; }
            var rel = Math.Sqrt(se / sr); worst = Math.Max(worst, rel);
            if (rel >= 1e-3 || sbr != 8 * s.Aus[i].Length - s.RemainingBits[i]) failures.Add($"AU {i}: rel {rel:E3} sbr {sbr} expected {8 * s.Aus[i].Length - s.RemainingBits[i]}");
        }
        _out.WriteLine($"{name}: access units {first}..{last} ({fd} FD frames), worst rel RMS error {worst:E3}");
        foreach (var l in failures.Take(10)) _out.WriteLine(l);
        Assert.Empty(failures);
    }

    /// <summary>
    /// The real DRM xHE-AAC recording CRN1 (13.825 MHz): every access unit is an LPD frame (ACELP and TCX 256/512/1024 sub frames, AVQ coded LPC, FAC, bass post filter).
    /// Reference: the core PCM and bit positions dumped from the instrumented libxaac decoder.
    /// </summary>
    [Fact]
    public void Lpd_core_matches_libxaac_on_the_real_DRM_recording_crn1()
    {
        var s = Load("crn1.raw", "crn1.meta", "crn1_core_pcm.f32", "crn1_au_bits.txt"); if (s == null) return;
        var asc = ParseAsc(s.Config); Assert.Equal(4, asc.CoreSbrFrameLengthIndex); Assert.Equal(38400, asc.OutRate);
        var dec = MakeDecoder(asc, out var rate); Assert.Equal(9600, rate);
        var n = Math.Min(s.Aus.Count, s.CorePcm!.Length / 1024); Assert.True(n >= 100);
        double worst = 0, worstAfterFirst = 0; var sbrMismatch = 0; var modeCount = new int[4]; var acelpModes = new int[8]; var failures = new List<string>();
        for (var i = 0; i < n; i++)
        {
            var pcm = dec.DecodeAccessUnit(s.Aus[i], out var sbr);
            Assert.True(dec.LastIsLpd);
            foreach (var m in dec.LastLpdMod) modeCount[m]++;
            acelpModes[dec.LastAcelpCoreMode]++;
            if (sbr != 8 * s.Aus[i].Length - s.RemainingBits[i]) { sbrMismatch++; if (sbrMismatch < 5) _out.WriteLine($"AU {i}: sbrStartBit {sbr} expected {8 * s.Aus[i].Length - s.RemainingBits[i]}"); }
            double se = 0, sr = 0; for (var k = 0; k < 1024; k++) { var rv = s.CorePcm[i * 1024 + k]; var d = pcm[k] * 32768.0 - rv; se += d * d; sr += (double)rv * rv; }
            var rel = sr > 0 ? Math.Sqrt(se / sr) : Math.Sqrt(se);
            worst = Math.Max(worst, rel); if (i > 0) worstAfterFirst = Math.Max(worstAfterFirst, rel);
            if (rel >= 1e-3 && failures.Count < 8) failures.Add($"AU {i}: mod [{string.Join(",", dec.LastLpdMod)}] rel rms error {rel:E3}");
        }
        _out.WriteLine($"crn1: {n} access units, worst rel RMS error {worst:E3} (without the first {worstAfterFirst:E3}), sbrStartBit mismatches {sbrMismatch}; sub frames ACELP/TCX256/TCX512/TCX1024 = [{string.Join(",", modeCount)}]; ACELP core modes [{string.Join(",", acelpModes)}]");
        foreach (var f in failures) _out.WriteLine(f);
        Assert.Equal(0, sbrMismatch);
        Assert.Empty(failures);
    }

    [Fact]
    public void Extension_element_walker_skips_fill_elements()
    {
        // two fill elements: present, explicit length 3, bytes A5 A5 A5; absent
        var bits = new List<int>();
        void Put(int v, int n) { for (var i = n - 1; i >= 0; i--) bits.Add((v >> i) & 1); }
        Put(0b101, 3);                       // junk before (the position we start at is 3)
        Put(1, 1); Put(0, 1); Put(3, 8); Put(0xA5, 8); Put(0xA5, 8); Put(0xA5, 8);
        Put(0, 1);
        var au = new byte[(bits.Count + 7) / 8]; for (var i = 0; i < bits.Count; i++) if (bits[i] != 0) au[i >> 3] |= (byte)(0x80 >> (i & 7));
        var dec = new UsacCoreDecoder(1024, 9600, true, extElements: 2);
        var rep = new List<UsacExtElementInfo>();
        var end = dec.ParseExtensionElements(au, 3, rep);
        Assert.Equal(bits.Count, end);
        Assert.Equal(2, rep.Count);
        Assert.True(rep[0].Present); Assert.Equal(3, rep[0].PayloadBytes); Assert.True(rep[0].IsFill);
        Assert.False(rep[1].Present);
    }

    [Fact]
    public void A_channel_pair_needs_the_pair_entry_point()
    {
        // stereo is supported now (UsacCpeTests): the mono entry point is still the one for single channel elements, the pair has its own
        var d = new UsacCoreDecoder(1024, 9600, true, 0, stereo: true);
        Assert.ThrowsAny<Exception>(() => new UsacCoreDecoder(1024, 9600, true).DecodeAccessUnitPair(new byte[16], out _));
    }
}
