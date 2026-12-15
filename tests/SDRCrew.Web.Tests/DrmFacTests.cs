using System.Numerics;
using SDRCrew.Web.Services.Drm;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class DrmFacTests
{
    private readonly ITestOutputHelper _out;
    public DrmFacTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Crc8_of_a_known_block_roundtrips()
    {
        var rnd = new Random(5); var bits = new byte[72]; for (var i = 0; i < 64; i++) bits[i] = (byte)rnd.Next(2);
        var c = DrmCoding.Crc(bits, 64, 8); for (var i = 0; i < 8; i++) bits[64 + i] = (byte)((c >> (7 - i)) & 1);
        Assert.Equal(0u, DrmCoding.Crc(bits, 64, 8) ^ c);
        // flipping a bit changes it
        bits[10] ^= 1; Assert.NotEqual(c, DrmCoding.Crc(bits, 64, 8));
    }

    [Fact]
    public void Viterbi_decodes_what_the_encoder_makes_even_with_noise()
    {
        var steps = DrmCoding.PunctureSteps(0, 72, 0, DrmMlcTables.CodRateCombFDC4SM, true, 0, 0, 0);
        var rnd = new Random(9); var bits = new byte[78]; for (var i = 0; i < 72; i++) bits[i] = (byte)rnd.Next(2);
        var coded = DrmCoding.Encode(bits, steps); Assert.Equal(130, coded.Length);
        var llr = coded.Select(b => (b == 0 ? 1.0 : -1.0) + (rnd.NextDouble() - .5) * 1.2).ToArray();
        var dec = DrmCoding.Viterbi(llr, steps, out _);
        Assert.Equal(bits.Take(72), dec);
    }

    private static (Complex[][] y, DrmCellMap map, DrmAcquisition acq, int first) Prepare(string file, int symbols)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return default;
        var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return default;
        var (x, rate) = DrmFrontEndTests.ReadIq(path);
        var acq = DrmFrontEnd.Acquire(x, rate);
        var xs = DrmFrontEnd.Shift(x, acq.FracFreqHz, rate);
        var y = DrmFrontEnd.Demodulate(xs, acq.GuardStart, acq.Mode, rate, symbols);
        var occ = DrmCells.FindOccupancy(y, acq.Mode, rate, acq.CarrierShift, acq.FramePhase, out _); if (occ < 0) occ = 3;
        var map = new DrmCellMap(acq.Mode, occ, rate);
        return (y, map, acq, DrmCells.FirstFrame(map, acq.FramePhase));
    }

    private static List<Complex[]> FacCells(Complex[][] y, DrmCellMap map, int shift, int first)
    {
        var res = new List<Complex[]>();
        for (var s0 = first; s0 + map.SymbolsPerFrame <= y.Length; s0 += map.SymbolsPerFrame) { var c = DrmCells.Frame(y, map, shift, s0, DrmCellMap.Fac, map.SymbolsPerFrame, DrmCellMap.NumFacCells); if (c != null) res.Add(c); }
        return res;
    }

    [Theory]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav", 5)]
    [InlineData("good/DRM_6030.000_iq.wav", 5)]
    [InlineData("good/FMGold_DRM_iq.wav", 4)]
    [InlineData("good/CRN1_13825kHz_iq.wav", 7)]
    public void Fac_blocks_pass_the_crc_on_real_recordings(string file, int minimum)
    {
        var (y, map, acq, first) = Prepare(file, 150); if (y == null) return;
        var frames = FacCells(y, map, acq.CarrierShift, first);
        var infos = new List<DrmFacInfo>();
        foreach (var f in frames) if (DrmFac.TryDecode(f, out var info, out _)) infos.Add(info!);
        _out.WriteLine($"{file}: {acq}; {infos.Count}/{frames.Count} FAC blocks valid");
        foreach (var i in infos.Take(3)) _out.WriteLine("  " + i);
        Assert.True(infos.Count >= minimum, $"{infos.Count} valid FAC blocks, expected at least {minimum}");
        // a valid block describes the same channel every time (the service part differs: the FAC carries one service per frame)
        Assert.All(infos, i => { Assert.Equal(infos[0].Occupancy, i.Occupancy); Assert.Equal(infos[0].MscMode, i.MscMode); Assert.Equal(infos[0].SdcIs4Qam, i.SdcIs4Qam); });
    }

    [Theory]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav")]
    [InlineData("good/DRM_6030.000_iq.wav")]
    [InlineData("good/FMGold_DRM_iq.wav")]
    [InlineData("good/CRN1_13825kHz_iq.wav")]
    public void Sdc_blocks_pass_the_crc_on_real_recordings(string file)
    {
        var (y, map, acq, first) = Prepare(file, 150); if (y == null) return;
        var spf = map.SymbolsPerFrame; var ok = 0; var tried = 0; DrmSdcInfo? last = null;
        _out.WriteLine($"{file}: {map.NumSdcCellsPerSuperframe} SDC cells");
        for (var s0 = first; s0 + spf <= y.Length; s0 += spf)
        {
            var c = DrmCells.Frame(y, map, acq.CarrierShift, s0, DrmCellMap.Sdc, 3, map.NumSdcCellsPerSuperframe); if (c == null) continue; tried++;
            if (DrmSdc.TryDecode4Qam(c, out var info)) { ok++; last = info; _out.WriteLine($"  frame at row {s0}: {info}"); }
        }
        _out.WriteLine($"  {ok}/{tried} frames carry a valid SDC");
        Assert.True(ok >= 1);
    }

    [Theory]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav")]
    [InlineData("good/DRM_6030.000_iq.wav")]
    [InlineData("good/CRN1_13825kHz_iq.wav")]
    public void Msc_xheaac_superframe_headers_pass_the_crc(string file)
    {
        var (y, map, acq, first) = Prepare(file, 700); if (y == null) return;
        var spf = map.SymbolsPerFrame; var sf = 3 * spf;
        // FAC: interleaver depth and MSC mode; SDC: stream layout and where the superframe starts
        DrmFacInfo? fac = null; DrmSdcInfo? sdc = null; var sdcRow = -1;
        for (var s0 = first; s0 + spf <= y.Length && (fac == null || sdc == null); s0 += spf)
        {
            var fc = DrmCells.Frame(y, map, acq.CarrierShift, s0, DrmCellMap.Fac, spf, DrmCellMap.NumFacCells);
            if (fac == null && fc != null && DrmFac.TryDecode(fc, out var fi, out _)) fac = fi;
            var sc = DrmCells.Frame(y, map, acq.CarrierShift, s0, DrmCellMap.Sdc, 3, map.NumSdcCellsPerSuperframe);
            if (sdc == null && sc != null && DrmSdc.TryDecode4Qam(sc, out var si)) { sdc = si; sdcRow = s0; }
        }
        Assert.NotNull(fac); Assert.NotNull(sdc); Assert.Equal(3, fac!.MscMode);
        var sumA = sdc!.Streams.Sum(t => t.lenA);
        var layout = DrmMlcSm.MakeMscLayout(2, map.NumMscCellsPerFrame, sumA, sdc.ProtectionA, sdc.ProtectionB); Assert.NotNull(layout);
        _out.WriteLine($"{file}: {fac}; {sdc}; N0={layout!.N0} N1={layout.N1}, bits A {layout.BitsA} B {layout.BitsB}");
        Assert.InRange(layout.BitsA - sumA * 8, 0, 7);
        Assert.InRange(layout.BitsB - sdc.Streams.Sum(t => t.lenB) * 8, 0, 7);        // the stream lengths are whole bytes, the frame may keep a few spare bits
        var deint = new DrmMscDeinterleaver(map.NumMscCellsPerFrame, fac.LongInterleaver);
        var start = sdcRow % sf; if (start < 3) start += sf;
        int frames = 0, ok = 0;
        for (var s0 = start; DrmCells.Msc(y, map, acq.CarrierShift, s0, out var zs, out var ws); s0 += sf)
        {
            for (var f = 0; f < 3; f++)
            {
                deint.Process(zs[f], ws[f], out var z, out var w); frames++;
                if (frames < 5) continue;
                var bits = DrmMlcSm.Decode(z, w, layout);
                // stream 0: its part A bytes then its part B bytes
                var a = sdc.Streams[0]; var bytes = new List<byte>();
                var bBase = layout.BitsA; byte[] Slice(int bitStart, int nBytes) { var r = new byte[nBytes]; for (var i = 0; i < nBytes; i++) { var v = 0; for (var k = 0; k < 8; k++) v = v << 1 | bits[bitStart + 8 * i + k]; r[i] = (byte)v; } return r; }
                var sb = new byte[8 * (a.lenA + a.lenB)]; var sbl = 0;
                foreach (var b in Slice(0, a.lenA).Concat(Slice(bBase, a.lenB))) for (var k = 0; k < 8; k++) sb[sbl++] = (byte)(b >> (7 - k) & 1);
                var crc = DrmCoding.Crc(sb, 8, 8); var got = 0u; for (var k = 8; k < 16; k++) got = got << 1 | sb[k];
                if (crc == got) ok++;
                _out.WriteLine($"  frame {frames}: header {sb[0]}{sb[1]}{sb[2]}{sb[3]}|{sb[4]}{sb[5]}{sb[6]}{sb[7]} crc {(crc == got ? "OK" : "bad")}");
            }
        }
        _out.WriteLine($"  {ok} valid headers of {Math.Max(0, frames - 4)} decoded frames");
        Assert.True(ok >= 1, "no audio superframe header CRC passed");
    }

    [Fact]
    public void Survey_all_recordings()
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return;
        foreach (var path in Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).OrderBy(x => x))
        {
            var rel = Path.GetRelativePath(dir, path).Replace(Path.DirectorySeparatorChar, '/');
            try
            {
                var (y, map, acq, first) = Prepare(rel, 450); if (y == null) { _out.WriteLine(rel + ": not read"); continue; }
                var frames = FacCells(y, map, acq.CarrierShift, first); var ok = 0; DrmFacInfo? fac = null;
                foreach (var f in frames) if (DrmFac.TryDecode(f, out var fi, out _)) { ok++; fac ??= fi; }
                DrmSdcInfo? sdc = null; var spf = map.SymbolsPerFrame;
                for (var s0 = first; s0 + spf <= y.Length && sdc == null; s0 += spf) { var c = DrmCells.Frame(y, map, acq.CarrierShift, s0, DrmCellMap.Sdc, 3, map.NumSdcCellsPerSuperframe); if (c != null && fac != null) { if (fac.SdcIs4Qam) DrmSdc.TryDecode4Qam(c, out sdc); else DrmSdc.TryDecode16Qam(c, out sdc); } }
                _out.WriteLine($"{rel}: mode {acq.Mode} coh {acq.Coherence:0.00} occ {map.Occupancy} FAC {ok}/{frames.Count} {(fac != null ? "msc" + fac.MscMode + " sdc4=" + fac.SdcIs4Qam : "")} SDC {(sdc != null ? string.Join("; ", sdc.Audio.Values) : "-")}");
            }
            catch (Exception e) { _out.WriteLine(rel + ": " + e.GetType().Name + " " + e.Message); }
        }
    }

    [Fact]
    public void Snr_of_the_fac_cells_per_recording()
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return;
        foreach (var path in Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).OrderBy(x => x))
        {
            var rel = Path.GetRelativePath(dir, path).Replace(Path.DirectorySeparatorChar, '/');
            var (y, map, acq, first) = Prepare(rel, 450); if (y == null) continue;
            double err = 0; var n = 0; var r = 1 / Math.Sqrt(2);
            foreach (var f in FacCells(y, map, acq.CarrierShift, first)) foreach (var c in f) { var d = new Complex(Math.Sign(c.Real) * r, Math.Sign(c.Imaginary) * r) - c; err += d.Real * d.Real + d.Imaginary * d.Imaginary; n++; }
            _out.WriteLine($"{rel}: FAC cell SNR {(n > 0 ? -10 * Math.Log10(err / n) : double.NaN):0.0} dB");
        }
    }

    private static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    [Theory]
    [InlineData(2, 0, 0, 0, 24.0)]      // 16-QAM MSC, all in part B
    [InlineData(2, 1, 0, 0, 24.0)]
    [InlineData(3, 0, 0, 0, 26.0)]      // 64-QAM
    [InlineData(3, 2, 0, 0, 26.0)]
    [InlineData(3, 1, 3, 3, 26.0)]      // 64-QAM with a protected part A (500 bytes) of its own level
    [InlineData(2, 1, 0, 1, 24.0)]
    public void Multilevel_msc_roundtrips_with_noise(int levels, int protB, int bytesA, int protA, double snrDb)
    {
        var cells = 2337; var l = DrmMlcSm.MakeMscLayout(levels, cells, bytesA > 0 ? 200 : 0, protA, protB); Assert.NotNull(l);
        var rnd = new Random(levels * 10 + protB); var data = new byte[l!.BitsA + l.BitsB]; for (var i = 0; i < data.Length; i++) data[i] = (byte)rnd.Next(2);
        var tx = DrmMlcSm.Encode(data, l); Assert.Equal(cells, tx.Length);
        var sigma = Math.Sqrt(0.5 / Math.Pow(10, snrDb / 10)); var rx = tx.Select(c => c + new Complex(Gauss(rnd) * sigma, Gauss(rnd) * sigma)).ToArray();
        var w = new double[cells]; Array.Fill(w, 1.0);
        var dec = DrmMlcSm.Decode(rx, w, l);
        var errors = 0; for (var i = 0; i < data.Length; i++) if (dec[i] != data[i]) errors++;
        _out.WriteLine($"levels {levels} protB {protB} protA {protA}: N0 {l.N0} N1 {l.N1}, {data.Length} bits, errors {errors}");
        Assert.Equal(0, errors);
    }

    [Fact]
    public void Sdc_16qam_roundtrips_with_noise()
    {
        var cells = 322; var l = DrmMlcSm.MakeSdc16Layout(cells); var rnd = new Random(3); var data = new byte[l.BitsB];
        // a real SDC block: AFS 5, an end tag... build the CRC-16 over AFS (as a byte) and the data field
        var dataBytes = (data.Length - 20) / 8; for (var i = 4; i < 4 + dataBytes * 8; i++) data[i] = (byte)rnd.Next(2);
        for (var k = 0; k < 4; k++) data[k] = (byte)(5 >> (3 - k) & 1);
        var buf = new byte[8 + dataBytes * 8]; Array.Copy(data, 0, buf, 4, 4 + dataBytes * 8); var crc = DrmCoding.Crc(buf, buf.Length, 16);
        for (var k = 0; k < 16; k++) data[4 + dataBytes * 8 + k] = (byte)(crc >> (15 - k) & 1);
        data[4] = 0; data[5] = 0; data[6] = 0; data[7] = 0; data[8] = 0; data[9] = 0; data[10] = 0;       // length 0 = end of the entities
        buf = new byte[8 + dataBytes * 8]; Array.Copy(data, 0, buf, 4, 4 + dataBytes * 8); crc = DrmCoding.Crc(buf, buf.Length, 16);
        for (var k = 0; k < 16; k++) data[4 + dataBytes * 8 + k] = (byte)(crc >> (15 - k) & 1);
        var tx = DrmMlcSm.Encode(data, l);
        var sigma = Math.Sqrt(0.5 / Math.Pow(10, 22.0 / 10)); var rx = tx.Select(c => c + new Complex(Gauss(rnd) * sigma, Gauss(rnd) * sigma)).ToArray();
        Assert.True(DrmSdc.TryDecode16Qam(rx, out var info)); Assert.Equal(5, info!.AfsIndex);
    }

    /// <summary>The bytes of stream 0 of every decoded MSC logical frame of a recording (null where the frame could not be decoded), plus the SDC audio description.</summary>
    internal static (List<byte[]?> frames, DrmAudioInfo? audio, int framesLost) Stream0Frames(string file, int symbols)
    {
        var (y, map, acq, first) = Prepare(file, symbols); if (y == null) return (new(), null, 0);
        var spf = map.SymbolsPerFrame; var sf = 3 * spf; DrmFacInfo? fac = null; DrmSdcInfo? sdc = null; var sdcRow = -1; DrmAudioInfo? audio = null;
        for (var s0 = first; s0 + spf <= y.Length; s0 += spf)
        {
            var fc = DrmCells.Frame(y, map, acq.CarrierShift, s0, DrmCellMap.Fac, spf, DrmCellMap.NumFacCells);
            if (fac == null && fc != null && DrmFac.TryDecode(fc, out var fi, out _)) fac = fi;
            var sc = DrmCells.Frame(y, map, acq.CarrierShift, s0, DrmCellMap.Sdc, 3, map.NumSdcCellsPerSuperframe);
            if (sc != null && DrmSdc.TryDecode4Qam(sc, out var si)) { if (sdc == null) { sdc = si; sdcRow = s0; } foreach (var a in si!.Audio.Values) audio ??= a; }
        }
        if (fac == null || sdc == null) return (new(), audio, 0);
        var layout = DrmMlcSm.MakeMscLayout(2, map.NumMscCellsPerFrame, sdc.Streams.Sum(t => t.lenA), sdc.ProtectionA, sdc.ProtectionB)!;
        var deint = new DrmMscDeinterleaver(map.NumMscCellsPerFrame, fac.LongInterleaver);
        var start = sdcRow % sf; if (start < 3) start += sf;
        var res = new List<byte[]?>(); var n = 0; var st = sdc.Streams[0];
        for (var s0 = start; DrmCells.Msc(y, map, acq.CarrierShift, s0, out var zs, out var ws); s0 += sf)
            for (var f = 0; f < 3; f++)
            {
                deint.Process(zs[f], ws[f], out var z, out var w); n++; if (n < 5) continue;
                var bits = DrmMlcSm.Decode(z, w, layout); var bytes = new byte[st.lenA + st.lenB];
                for (var i = 0; i < bytes.Length; i++) { var bitPos = i < st.lenA ? 8 * i : layout.BitsA + 8 * (i - st.lenA); var v = 0; for (var k = 0; k < 8; k++) v = v << 1 | bits[bitPos + k]; bytes[i] = (byte)v; }
                res.Add(bytes);
            }
        return (res, audio, 0);
    }

    [Theory]
    [InlineData("good/CRN1_13825kHz_iq.wav", "crn1")]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav", "bbc")]
    [InlineData("good/DRM_6030.000_iq.wav", "drm6030")]
    public void Dump_xheaac_access_units(string file, string name)
    {
        var (frames, audio, _) = Stream0Frames(file, 700); if (audio == null) return;
        _out.WriteLine($"{name}: {audio}; config {BitConverter.ToString(audio.Config)}");
        var sfp = new DrmXheaacSuperframe(); var aus = new List<byte[]>(); var bad = 0;
        foreach (var f in frames.Take(3)) if (f != null) _out.WriteLine("  sf: " + BitConverter.ToString(f.Take(8).ToArray()) + " ... " + BitConverter.ToString(f.Skip(f.Length - 12).ToArray()) + " len " + f.Length);
        foreach (var f in frames)
        {
            var list = f == null ? null : sfp.Parse(f, audio.TextFlag);
            if (list == null) { if (bad < 3) _out.WriteLine("  unusable: " + sfp.LastError); bad++; sfp.Reset(); continue; }
            aus.AddRange(list);
        }
        _out.WriteLine($"  {frames.Count} super frames, {bad} unusable, {aus.Count} access units, sizes {string.Join(",", aus.Take(12).Select(a => a.Length))}");
        var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "research_notes", "xheaac"); Directory.CreateDirectory(dir);
        var xc = DrmXheaacConfig.Parse(audio.Config, audio.Mode == 2)!; var asc = xc.ToAudioSpecificConfig(DrmXheaacConfig.UsacRateIndex(audio.SampleRateHz), audio.SampleRateHz);
        _out.WriteLine($"  config: frameLenIdx {xc.CoreSbrFrameLengthIndex} nf {xc.NoiseFilling} hsbr {xc.HarmonicSbr} ites {xc.InterTes} pvc {xc.Pvc} start {xc.StartFreq} stop {xc.StopFreq} ext {xc.ExtElements}; ASC {BitConverter.ToString(asc)}");
        using (var fs = File.Create(Path.Combine(dir, name + ".raw"))) { fs.Write(asc); foreach (var a in aus) fs.Write(a); }
        File.WriteAllLines(Path.Combine(dir, name + ".meta"), new[] { "-dec_info_init:" + asc.Length, "-ia_mp4_stsz_entries:" + aus.Count }.Concat(aus.Select(a => "-ia_mp4_stsz_size:" + a.Length)));
        Assert.True(aus.Count > 20);
    }
}
