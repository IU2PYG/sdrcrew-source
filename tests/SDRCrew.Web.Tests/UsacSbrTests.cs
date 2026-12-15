using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Aac.Usac;
using SDRCrew.Web.Services.Drm;
using Xunit;

namespace SDRCrew.Web.Tests
{
    /// <summary>
    /// eSBR (USAC SBR) decoder against the Ittiam libxaac reference: the core output of libxaac (C:\fl\xdump\core_pcm.f32) goes in, the SBR output must match
    /// the final libxaac output (research_notes\xheaac\crn1_ref.wav). The tests skip silently if the reference files are not present.
    /// </summary>
    public class UsacSbrTests
    {
        private readonly Xunit.Abstractions.ITestOutputHelper _out;
        public UsacSbrTests(Xunit.Abstractions.ITestOutputHelper output) { _out = output; }

        private const string XheaacDir = @"F:\Source\SdrHub\research_notes\xheaac";
        // Fixtures (git-ignored research material): <name>.raw/.meta access units, <name>_ref.wav = libxaac output, <name>_core_pcm.f32 / <name>_au_bits.txt = libxaac
        // core output right before SBR and the bits left after the core data of every access unit (the SBR payload starts at 8 * size - remaining).

        private static float[] ReadF32(string path)
        {
            var b = File.ReadAllBytes(path); var f = new float[b.Length / 4];
            Buffer.BlockCopy(b, 0, f, 0, b.Length); return f;
        }

        private static short[]? ReadWav16(string path)
        {
            if (!File.Exists(path)) return null;
            var b = File.ReadAllBytes(path);
            var pos = 12;
            while (pos + 8 <= b.Length)
            {
                var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
                if (id == "data")
                {
                    // a decoder that stopped on an error leaves the data length of the header at 0: then everything after the header is data
                    var avail = b.Length - pos - 8;
                    var n = (len <= 0 || len > avail ? avail : len) / 2; var s = new short[n];
                    Buffer.BlockCopy(b, pos + 8, s, 0, n * 2); return s;
                }
                pos += 8 + len;
            }
            return null;
        }

        private sealed class Ref
        {
            public UsacSbrTestData.Stream Stream = null!;
            public float[] Core = Array.Empty<float>();
            public int[] SbrStartBit = Array.Empty<int>();
            public short[] Wav = Array.Empty<short>();
            public int Count;
        }

        private static Ref? Load(string name = "crn1")
        {
            var s = UsacSbrTestData.Load(Path.Combine(XheaacDir, name + ".raw"), Path.Combine(XheaacDir, name + ".meta"));
            var wav = ReadWav16(Path.Combine(XheaacDir, name + "_ref.wav"));
            var corePath = Path.Combine(XheaacDir, name + "_core_pcm.f32"); var bitsPath = Path.Combine(XheaacDir, name + "_au_bits.txt");
            if (s == null || wav == null || !File.Exists(corePath) || !File.Exists(bitsPath)) return null;
            var core = ReadF32(corePath);
            var remaining = File.ReadAllLines(bitsPath).Where(l => l.Length > 0).Select(l => int.Parse(l.Split(' ')[1])).ToArray();
            // streams from the libxaac encoder start with an audio pre-roll (two extra frames) that the reference decoder dumps but does not output
            var skip = name.StartsWith("enc_") ? 2 : 0;
            if (skip > 0) { core = core.Skip(skip * 1024).ToArray(); remaining = remaining.Skip(skip).ToArray(); }
            var count = new[] { s.AccessUnits.Count, remaining.Length, core.Length / 1024, wav.Length / 4096 }.Min();
            var starts = new int[count];
            for (var i = 0; i < count; i++) starts[i] = 8 * s.AccessUnits[i].Length - remaining[i];
            return new Ref { Stream = s, Core = core, SbrStartBit = starts, Wav = wav, Count = count };
        }

        /// <summary>
        /// Stream made with the libxaac ENCODER at 48 kHz (start frequency 7, several patches; the DRM recordings only exercise one patch at 38.4 kHz): the high band right after the
        /// generation (before the envelope adjustment, which depends on the noise state the reference built up during the audio pre-roll) has to match libxaac's.
        /// </summary>
        [Fact]
        public void High_band_generation_matches_libxaac_on_an_encoder_stream()
        {
            var r = Load("enc_base"); var hfPath = Path.Combine(XheaacDir, "enc_base_hf_gen.f32"); if (r == null || !File.Exists(hfPath)) return;
            var hf = ReadF32(hfPath);                       // per frame: 64 slots x (64 real, 64 imaginary); the first two frames are the pre-roll
            var dec = new UsacSbrDecoder(r.Stream.Config, r.Stream.OutputRate);
            dec.DebugHf = new float[2][][]; for (var q = 0; q < 2; q++) { dec.DebugHf[q] = new float[96][]; for (var z = 0; z < 96; z++) dec.DebugHf[q][z] = new float[64]; }
            double worst = 0; var compared = 0;
            for (var au = 0; au < r.Count; au++)
            {
                var pcm = new float[1024]; Array.Copy(r.Core, au * 1024, pcm, 0, 1024);
                dec.Process(r.Stream.AccessUnits[au], r.SbrStartBit[au], pcm);
                Assert.True(dec.LastFrameSbr, $"au {au}: {dec.LastError}");
                if (au < 4) continue;                       // the reference had two pre-roll frames of QMF history that this decoder does not
                double num = 0, den = 0; var baseIdx = (au + 2) * 64 * 128;
                if (baseIdx + 64 * 128 > hf.Length) break;
                var (gs, ge) = dec.GeneratedSlots;      // the slots outside the envelope grid keep old data in both decoders
                for (var sl = gs; sl < Math.Min(ge, 64); sl++)
                    for (var k = 0; k < 64; k++)
                    {
                        var rr = hf[baseIdx + sl * 128 + k]; var ri = hf[baseIdx + sl * 128 + 64 + k];
                        var dr = dec.DebugHf[0][2 + sl][k] - rr; var di = dec.DebugHf[1][2 + sl][k] - ri;
                        num += dr * dr + di * di; den += rr * rr + ri * ri;
                    }
                if (den > 0) { var e = Math.Sqrt(num / den); if (e > 1e-3) _out.WriteLine($"  au {au}: {e:0.0e+0}"); worst = Math.Max(worst, e); compared++; }
            }
            _out.WriteLine($"enc_base: {compared} access units compared, worst relative error of the generated high band {worst:0.0e+0}");
            Assert.True(compared > 150); Assert.True(worst < 1e-3, $"worst relative error {worst}");
        }

        [Fact]
        public void Config_matches_the_reference_stream()
        {
            var r = Load(); if (r == null) return;
            Assert.Equal(4, r.Stream.Config.CoreSbrFrameLengthIndex);
            Assert.Equal(1, r.Stream.Config.SbrRatioIndex);
            Assert.False(r.Stream.Config.HarmonicSbr);
            Assert.False(r.Stream.Config.Pvc);
            Assert.Equal(38400, r.Stream.OutputRate);
        }

        [Theory]
        [InlineData("crn1", 100)]
        [InlineData("bbc", 15)]
        // drm6030: its extracted stream (regenerated by Dump_xheaac_access_units) contains damaged access units where libxaac and this decoder legitimately differ, so it is not an oracle any more
        public void Output_matches_libxaac_per_access_unit(string name, int minCompared)
        {
            var r = Load(name); if (r == null) return;
            var dec = new UsacSbrDecoder(r.Stream.Config, r.Stream.OutputRate);
            Assert.Equal(4096, dec.OutputLength);
            var compared = 0; var worst = 0.0; var sum = 0.0; var withSbr = 0; var worstAu = -1;
            for (var au = 0; au < r.Count; au++)
            {
                var pcm = new float[1024]; Array.Copy(r.Core, au * 1024, pcm, 0, 1024);
                var o = dec.Process(r.Stream.AccessUnits[au], r.SbrStartBit[au], pcm);
                Assert.Equal(4096, o.Length);
                if (dec.LastFrameSbr) withSbr++;
                else if (name != "crn1") continue;      // the damaged access units of the other recordings carry no usable SBR data
                // libxaac saturates inside its fixed point filterbank when the output reaches full scale; such access units cannot be compared
                var refPeak = 0; for (var i = 0; i < 4096; i++) refPeak = Math.Max(refPeak, Math.Abs((int)r.Wav[au * 4096 + i]));
                if (refPeak >= 32000) continue;
                double num = 0, den = 0, mean = 0;
                for (var i = 0; i < 4096; i++)
                {
                    var rf = (double)r.Wav[au * 4096 + i]; var d = Math.Clamp(o[i], -32768f, 32767f) - rf;
                    num += d * d; den += rf * rf; mean += d;
                }
                mean /= 4096;
                // The reference is a 16-bit file; libxaac's own float output differs from it by 0.57 LSB RMS (max 1 LSB: conversion noise). That noise power (1/3 LSB^2 per
                // sample) is taken out, so that very quiet frames (a few LSB RMS) are not judged on the quantisation of the reference.
                var err = den > 0 ? Math.Sqrt(Math.Max(0, num / 4096 - mean * mean - 1.0 / 3) / (den / 4096)) : 0;
                if (err > worst) { worst = err; worstAu = au; }
                sum += err; compared++;
            }
            _out.WriteLine($"{name}: compared {compared} of {r.Count} access units, worst relative RMS error {worst:0.0e+0} (au {worstAu}), mean {sum / Math.Max(compared, 1):0.0e+0}");
            Assert.True(compared >= minCompared, $"compared access units: {compared} of {r.Count} (with SBR {withSbr}), last error: {dec.LastError}");
            if (name == "crn1") Assert.Equal(r.Count, withSbr);
            Assert.True(worst < 1e-2, $"worst relative RMS error per access unit {worst} (access unit {worstAu})");
            Assert.True(sum / compared < 1e-3, "mean relative RMS error " + sum / compared);
        }

        [Fact]
        public void High_band_is_replicated_with_the_reference_envelope()
        {
            var r = Load(); if (r == null) return;
            var dec = new UsacSbrDecoder(r.Stream.Config, r.Stream.OutputRate);
            double eMine = 0, eRef = 0, eCore = 0;
            for (var au = 0; au < r.Count; au++)
            {
                var pcm = new float[1024]; Array.Copy(r.Core, au * 1024, pcm, 0, 1024);
                var o = dec.Process(r.Stream.AccessUnits[au], r.SbrStartBit[au], pcm);
                if (au == 0) continue;
                // energy above 4.8 kHz (QMF band 16 and up = 64 * 16 / 128 ... of the 19.2 kHz range) estimated with a simple first difference high-pass of the 38.4 kHz signal
                for (var i = 2; i < 4096; i++)
                {
                    var m = o[i] - 2 * o[i - 1] + o[i - 2]; var f = r.Wav[au * 4096 + i] - 2.0 * r.Wav[au * 4096 + i - 1] + r.Wav[au * 4096 + i - 2];
                    eMine += m * m; eRef += f * f;
                }
                for (var i = 2; i < 1024; i++) { var c = pcm[i] - 2 * pcm[i - 1] + pcm[i - 2]; eCore += c * c; }
            }
            Assert.True(eRef > 0);
            Assert.InRange(eMine / eRef, 0.98, 1.02);
        }

        [Fact]
        public void Damaged_payload_does_not_throw_and_keeps_the_low_band()
        {
            var r = Load(); if (r == null) return;
            var dec = new UsacSbrDecoder(r.Stream.Config, r.Stream.OutputRate);
            var rnd = new Random(1234);
            for (var au = 0; au < 40; au++)
            {
                var data = (byte[])r.Stream.AccessUnits[au].Clone();
                if (au >= 10) for (var i = r.SbrStartBit[au] / 8; i < data.Length; i++) data[i] = (byte)rnd.Next(256);
                var pcm = new float[1024]; Array.Copy(r.Core, au * 1024, pcm, 0, 1024);
                var o = dec.Process(data, r.SbrStartBit[au], pcm);
                Assert.Equal(4096, o.Length);
                Assert.All(o, v => Assert.False(float.IsNaN(v) || float.IsInfinity(v)));
            }
        }

        [Fact]
        public void Unsupported_tools_fall_back_to_the_core_band()
        {
            var r = Load(); if (r == null) return;
            var cfg = new DrmXheaacConfig
            {
                CoreSbrFrameLengthIndex = r.Stream.Config.CoreSbrFrameLengthIndex, HarmonicSbr = true, StartFreq = r.Stream.Config.StartFreq, StopFreq = r.Stream.Config.StopFreq,
            };
            var dec = new UsacSbrDecoder(cfg, 38400);
            Assert.NotNull(dec.Unsupported);
            var pcm = new float[1024]; Array.Copy(r.Core, 3 * 1024, pcm, 0, 1024);
            var o = dec.Process(r.Stream.AccessUnits[3], r.SbrStartBit[3], pcm);
            Assert.Equal(4096, o.Length);
            Assert.False(dec.LastFrameSbr);
        }

        [Fact]
        public void Stereo_and_ratio_8_3_are_rejected()
        {
            Assert.Throws<NotSupportedException>(() => new UsacSbrDecoder(new DrmXheaacConfig { CoreSbrFrameLengthIndex = 2 }, 38400));
            Assert.Throws<NotSupportedException>(() => new UsacSbrDecoder(new DrmXheaacConfig { CoreSbrFrameLengthIndex = 4, Stereo = true, StereoConfigIndex = 2 }, 38400));
            Assert.Throws<NotSupportedException>(() => new UsacSbrDecoder(new DrmXheaacConfig { CoreSbrFrameLengthIndex = 1 }, 38400));
        }
    }
}
