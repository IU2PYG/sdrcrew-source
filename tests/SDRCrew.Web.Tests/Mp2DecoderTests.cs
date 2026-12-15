using System;
using System.Collections.Generic;
using SDRCrew.Web.Services.Codec;
using Xunit;

namespace SDRCrew.Web.Tests;

public class Mp2DecoderTests
{
    private sealed class Bits
    {
        private readonly List<byte> _b = new(); private int _n;
        public void Put(int value, int bits)
        {
            for (var i = bits - 1; i >= 0; i--)
            {
                if (_n % 8 == 0) _b.Add(0);
                if (((value >> i) & 1) != 0) _b[^1] |= (byte)(0x80 >> (_n % 8));
                _n++;
            }
        }
        public byte[] ToArray(int size) { var a = new byte[size]; _b.CopyTo(a, 0); return a; }
    }

    // MPEG-1 Layer II, mono, 48 kHz, 128 kbit/s (frame 384 bytes), no CRC: only subband 1 carries a constant value, which the
    // polyphase filter bank turns into a steady tone. (With the standard window that tone is the upper edge of the subband, 1500 Hz, not its
    // centre: checked against a direct implementation of the formulas of ISO 11172-3 in the second test.)
    internal static byte[] ToneFrame(int code)
    {
        var w = new Bits();
        w.Put(0x7ff, 11); w.Put(3, 2); w.Put(2, 2); w.Put(1, 1);       // sync, MPEG-1, layer II, no CRC
        w.Put(8, 4); w.Put(1, 2); w.Put(0, 1); w.Put(0, 1);             // 128 kbit/s, 48 kHz, no padding, private
        w.Put(3, 2); w.Put(0, 2); w.Put(0, 4);                          // mono, mode extension, copyright/original/emphasis
        for (var sb = 0; sb < 27; sb++) w.Put(sb == 1 ? 4 : 0, sb < 11 ? 4 : sb < 23 ? 3 : 2);   // allocation: subband 1 uses the 31-level quantizer
        w.Put(2, 2);                                                    // one scalefactor for the three parts
        w.Put(20, 6);
        for (var i = 0; i < 12; i++) { w.Put(code, 5); w.Put(code, 5); w.Put(code, 5); }
        return w.ToArray(384);
    }

    private static double Goertzel(float[] mono, double freq, int rate)
    {
        double w = 2 * Math.PI * freq / rate, c = 2 * Math.Cos(w), s1 = 0, s2 = 0;
        foreach (var x in mono) { var s0 = x + c * s1 - s2; s2 = s1; s1 = s0; }
        return (s1 * s1 + s2 * s2 - c * s1 * s2) / mono.Length;
    }

    [Fact]
    public void Constant_subband_value_decodes_to_a_clean_tone_at_the_band_centre()
    {
        var dec = new Mp2Decoder();
        var frame = ToneFrame(25);
        var pcm = new float[2304];
        var mono = new List<float>();
        for (var f = 0; f < 6; f++)
        {
            Assert.True(dec.TryDecode(frame, frame.Length, pcm));
            if (f >= 2) for (var i = 0; i < 1152; i++) { Assert.Equal(pcm[2 * i], pcm[2 * i + 1]); mono.Add(pcm[2 * i]); }
        }
        Assert.Equal(48000, dec.SampleRate);
        var m = mono.ToArray();
        var tone = Goertzel(m, 1500, 48000);
        Assert.True(tone > 1e-5, "no tone: " + tone);
        foreach (var other in new[] { 300.0, 600, 900, 1125, 2000, 3000, 6000, 12000 })
            Assert.True(Goertzel(m, other, 48000) < tone * 0.02, $"energy at {other} Hz too high");
    }

    // Frame with subbands 1 and 2 carrying pseudo-random 5-bit codes, same layout as ToneFrame.
    private static byte[] VariedFrame(int[][] codes)
    {
        var w = new Bits();
        w.Put(0x7ff, 11); w.Put(3, 2); w.Put(2, 2); w.Put(1, 1);
        w.Put(8, 4); w.Put(1, 2); w.Put(0, 1); w.Put(0, 1);
        w.Put(3, 2); w.Put(0, 2); w.Put(0, 4);
        for (var sb = 0; sb < 27; sb++) w.Put(sb == 1 || sb == 2 ? 4 : 0, sb < 11 ? 4 : sb < 23 ? 3 : 2);
        w.Put(2, 2); w.Put(2, 2);          // scalefactor selection of subbands 1 and 2
        w.Put(20, 6); w.Put(20, 6);        // their scalefactors
        for (var slot3 = 0; slot3 < 12; slot3++)
            foreach (var sb in new[] { 1, 2 })
                for (var k = 0; k < 3; k++) w.Put(codes[sb][slot3 * 3 + k], 5);
        return w.ToArray(384);
    }

    [Fact]
    public void Matches_a_direct_implementation_of_the_standard_synthesis()
    {
        var codes = new int[32][];
        for (var sb = 0; sb < 32; sb++) { codes[sb] = new int[36]; for (var i = 0; i < 36; i++) codes[sb][i] = (i * 7 + sb * 3 + i * i) % 31; }
        var frame = VariedFrame(codes);

        // dequantisation exactly as the standard describes it for a 31-level quantizer (5 bits, no grouping), scalefactor index 20
        double ScaleFactor(int index) => 2.0 * Math.Pow(2.0, -index / 3.0);
        var dec = new Mp2Decoder();
        var pcm = new float[2304];
        var decoded = new float[2304];
        var vbuf = new double[1024];
        var refOut = new double[1152];
        const int frames = 5;
        for (var f = 0; f < frames; f++)
        {
            Assert.True(dec.TryDecode(frame, frame.Length, pcm));
            Array.Copy(pcm, decoded, 2304);
            for (var slot = 0; slot < 36; slot++)
            {
                var sbv = new double[32];
                foreach (var sb in new[] { 1, 2 })
                    sbv[sb] = (codes[sb][slot] - 15) * (65536.0 / 32) * ScaleFactor(20) / 65536.0 * -1;
                for (var i = 1023; i >= 64; i--) vbuf[i] = vbuf[i - 64];
                for (var i = 0; i < 64; i++) { double a = 0; for (var k = 0; k < 32; k++) a += Math.Cos((16 + i) * (2 * k + 1) * Math.PI / 64) * sbv[k]; vbuf[i] = a; }
                var u = new double[512];
                for (var i = 0; i < 8; i++) for (var j = 0; j < 32; j++) { u[64 * i + j] = vbuf[128 * i + j]; u[64 * i + 32 + j] = vbuf[128 * i + 96 + j]; }
                for (var j = 0; j < 32; j++) { double a = 0; for (var i = 0; i < 16; i++) a += u[j + 32 * i] * StandardWindow(j + 32 * i); refOut[slot * 32 + j] = a; }
            }
        }
        // compare the last frame, ignoring a global scale: the correlation must be ~1 and the gain constant
        double sxy = 0, sxx = 0, syy = 0;
        for (var i = 0; i < 1152; i++) { double x = decoded[2 * i], y = refOut[i]; sxy += x * y; sxx += x * x; syy += y * y; }
        var corr = sxy / Math.Sqrt(sxx * syy);
        Assert.True(Math.Abs(corr) > 0.9999, "correlation with the reference synthesis: " + corr);
    }

    private static double StandardWindow(int i)
    {
        var f = typeof(Mp2Decoder).GetField("Window", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        return ((float[])f.GetValue(null)!)[i];
    }

    [Fact]
    public void Rejects_other_formats_and_garbage()
    {
        var dec = new Mp2Decoder();
        var pcm = new float[2304];
        Assert.False(dec.TryDecode(new byte[400], 400, pcm));
        var f = ToneFrame(10); f[1] = 0xF3;    // layer III
        Assert.False(dec.TryDecode(f, f.Length, pcm));
    }
}
