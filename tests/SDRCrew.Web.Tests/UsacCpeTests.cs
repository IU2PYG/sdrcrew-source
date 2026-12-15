using System;
using System.IO;
using SDRCrew.Web.Services.Aac.Usac;
using Xunit;

namespace SDRCrew.Web.Tests
{
    /// <summary>
    /// Core of the USAC channel pair element against the Ittiam libxaac reference: streams made with the libxaac encoder (research_notes\xheaac\enc_st*.raw, 48 kHz stereo, 4:1 eSBR),
    /// the reference core output of both channels right before SBR is in enc_st*_core_pcm.f32 (two frames of audio pre-roll first). The tests skip silently without the files.
    /// </summary>
    public class UsacCpeTests
    {
        private readonly Xunit.Abstractions.ITestOutputHelper _out;
        public UsacCpeTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }
        private const string Dir = @"F:\Source\SdrHub\research_notes\xheaac";

        private static short[]? ReadWav16(string path)
        {
            if (!File.Exists(path)) return null;
            var b = File.ReadAllBytes(path); var pos = 12;
            while (pos + 8 <= b.Length)
            {
                var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
                if (id == "data") { var avail = b.Length - pos - 8; var n = (len <= 0 || len > avail ? avail : len) / 2; var w = new short[n]; Buffer.BlockCopy(b, pos + 8, w, 0, n * 2); return w; }
                pos += 8 + len;
            }
            return null;
        }

        /// <summary>Decodes the first <paramref name="aus"/> access units with core + two eSBR channels; the noise phase after the first reset is set per channel.</summary>
        private static float[][] Decode(UsacSbrTestData.Stream s, int aus, int phase0, int phase1, int[]? coupled = null)
        {
            var core = new UsacCoreDecoder(1024, 12000, s.Config.NoiseFilling, 0, true, 1);
            var a = new UsacSbrDecoder(s.Config, 48000) { StartPhaseIndex = phase0 }; var b = new UsacSbrDecoder(s.Config, 48000) { StartPhaseIndex = phase1 };
            var o = new[] { new float[aus * 4096], new float[aus * 4096] };
            for (var au = 0; au < aus; au++)
            {
                var pcm = core.DecodeAccessUnitPair(s.AccessUnits[au], out var sbrBit);
                for (var c = 0; c < 2; c++) for (var i = 0; i < pcm[c].Length; i++) pcm[c][i] *= 32768f;
                UsacSbrDecoder.BeginPair(a, b, s.AccessUnits[au], sbrBit); if (coupled != null && a.Coupled) coupled[0]++;
                a.Analyze(pcm[0]); b.Analyze(pcm[1]);
                Array.Copy(a.End(), 0, o[0], au * 4096, 4096); Array.Copy(b.End(), 0, o[1], au * 4096, 4096);
            }
            return o;
        }

        private static double Err(float[] ours, short[] wav, int channel, int au)
        {
            double num = 0, den = 0, mean = 0;
            for (var i = 0; i < 4096; i++)
            {
                var rr = (double)wav[au * 8192 + 2 * i + channel]; var d = Math.Clamp(ours[au * 4096 + i], -32768f, 32767f) - rr; num += d * d; den += rr * rr; mean += d;
            }
            mean /= 4096;
            return den > 0 ? Math.Sqrt(Math.Max(0, num / 4096 - mean * mean - 1.0 / 3) / (den / 4096)) : 0;
        }

        [Theory]
        [InlineData("enc_st0")]
        [InlineData("enc_st10")]
        public void Stereo_output_matches_libxaac(string name)
        {
            var s = UsacSbrTestData.Load(Path.Combine(Dir, name + ".raw"), Path.Combine(Dir, name + ".meta")); var wav = ReadWav16(Path.Combine(Dir, name + "_ref.wav"));
            if (s == null || wav == null) return;
            // libxaac decoded two pre-roll frames first, which left the noise generator at some phase: find it from the first frames
            var best = new[] { 0, 0 }; var bestErr = new[] { double.MaxValue, double.MaxValue };
            for (var p = 0; p < 512; p++)
            {
                var o = Decode(s, 4, p, p);
                for (var c = 0; c < 2; c++) { var e = Err(o[c], wav, c, 2) + Err(o[c], wav, c, 3); if (e < bestErr[c]) { bestErr[c] = e; best[c] = p; } }
            }
            var coupled = new int[1]; var all = Decode(s, 160, best[0], best[1], coupled);
            double worst = 0, sum = 0; var n = 0; var worstAu = -1;
            for (var au = 8; au < 160; au++)
                for (var c = 0; c < 2; c++)
                {
                    var peak = 0; for (var i = 0; i < 4096; i++) peak = Math.Max(peak, Math.Abs((int)wav[au * 8192 + 2 * i + c]));
                    if (peak >= 32000) continue;
                    var e = Err(all[c], wav, c, au); if (e > worst) { worst = e; worstAu = au; }
                    sum += e; n++;
                }
            _out.WriteLine($"{name}: noise phase {best[0]}/{best[1]}, coupled in {coupled[0]} of 160, {n} channel frames, worst relative error {worst:0.0e+0} (au {worstAu}), mean {sum / n:0.0e+0}");
            Assert.True(n > 200); Assert.True(worst < 1e-2, $"worst relative error {worst} at au {worstAu}");
        }

        /// <summary>The whole <see cref="UsacDecoder"/> on a channel pair stream: interleaved stereo output, no errors.</summary>
        [Fact]
        public void Decoder_class_decodes_a_channel_pair_stream()
        {
            var s = UsacSbrTestData.Load(Path.Combine(Dir, "enc_st10.raw"), Path.Combine(Dir, "enc_st10.meta")); if (s == null) return;
            var dec = new UsacDecoder(s.Config, 48000, 1);
            Assert.Equal(2, dec.Channels);
            for (var au = 0; au < 40; au++)
            {
                var o = dec.DecodeAccessUnit(s.AccessUnits[au]);
                Assert.Equal(8192, o.Length);
                Assert.All(o, v => Assert.False(float.IsNaN(v) || float.IsInfinity(v)));
            }
            Assert.Equal(0, dec.Errors); Assert.Equal("", dec.LastError);
        }

        [Theory]
        [InlineData("enc_st0")]
        [InlineData("enc_st10")]
        public void Core_output_matches_libxaac(string name)
        {
            var s = UsacSbrTestData.Load(Path.Combine(Dir, name + ".raw"), Path.Combine(Dir, name + ".meta")); var corePath = Path.Combine(Dir, name + "_core_pcm.f32");
            if (s == null || !File.Exists(corePath)) return;
            var b = File.ReadAllBytes(corePath); var refPcm = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, refPcm, 0, b.Length);
            var dec = new UsacCoreDecoder(1024, 12000, s.Config.NoiseFilling, 0, true, 1);
            double worst = 0, sum = 0; var compared = 0; var worstAu = -1; var masks = new int[4]; var commons = 0; var cplx = 0; var prevFrame = 0;
            for (var au = 0; au < s.AccessUnits.Count; au++)
            {
                var pcm = dec.DecodeAccessUnitPair(s.AccessUnits[au], out _);
                masks[dec.LastMsMaskPresent]++; if (dec.LastCommonWindow) commons++; if (dec.LastMsMaskPresent == 3 && dec.LastComplexCoef) cplx++; if (dec.LastMsMaskPresent == 3 && dec.LastUsePrevFrame) prevFrame++;
                if (au < 3) continue;
                var baseIdx = (au + 2) * 2048; if (baseIdx + 2048 > refPcm.Length) break;
                for (var c = 0; c < 2; c++)
                {
                    double num = 0, den = 0;
                    for (var i = 0; i < 1024; i++) { var rr = refPcm[baseIdx + c * 1024 + i]; var d = pcm[c][i] * 32768f - rr; num += d * d; den += rr * rr; }
                    if (den < 1e-6) continue;
                    var e = Math.Sqrt(num / den); if (e > worst) { worst = e; worstAu = au; }
                    sum += e; compared++;
                }
            }
            _out.WriteLine($"{name}: ms_mask_present histogram {string.Join("/", masks)}, common window in {commons} of {s.AccessUnits.Count}, complex coefficients in {cplx}, previous frame in {prevFrame}, {compared} channel frames, worst relative error {worst:0.0e+0} (au {worstAu}), mean {sum / Math.Max(compared, 1):0.0e+0}");
            Assert.True(compared > 300);
            Assert.True(worst < 5e-3, $"worst relative error {worst} at access unit {worstAu}");
        }
    }
}
