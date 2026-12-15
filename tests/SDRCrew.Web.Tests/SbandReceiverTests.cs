using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

public class SbandReceiverTests
{
    // Frames of a mission link built with our own encoder and handed to the frame layer as soft symbols (no radio part): the marker, randomizer, Reed-Solomon, NRZ-M and symbol pairing.
    private static float[] Soft(SbandMission m, List<byte[]> sent)
    {
        var rs = new Ccsds.ReedSolomon(); var bits = new List<byte>();
        foreach (var d in sent)
        {
            byte[] body;
            if (m.RsDepth == 0) body = (byte[])d.Clone();
            else
            {
                body = new byte[255 * m.RsDepth];
                for (var c = 0; c < m.RsDepth; c++) { var cw = new byte[223]; for (var i = 0; i < 223; i++) cw[i] = d[i * m.RsDepth + c]; var e = rs.Encode(cw); for (var i = 0; i < 255; i++) body[i * m.RsDepth + c] = e[i]; }
            }
            if (m.Derandomize) Ccsds.Randomize(body);
            var all = new byte[4 + body.Length]; all[0] = (byte)(m.Asm >> 24); all[1] = (byte)(m.Asm >> 16); all[2] = (byte)(m.Asm >> 8); all[3] = (byte)m.Asm; Array.Copy(body, 0, all, 4, body.Length);
            foreach (var b in all) for (var k = 7; k >= 0; k--) bits.Add((byte)((b >> k) & 1));
        }
        var arr = bits.ToArray();
        if (m.NrzM) { byte prev = 0; for (var i = 0; i < arr.Length; i++) { prev ^= arr[i]; arr[i] = prev; } }
        return arr.Select(b => b == 1 ? 1f : -1f).ToArray();
    }

    private static List<byte[]> Data(SbandMission m, int n)
    {
        var rnd = new Random(3); var l = new List<byte[]>();
        for (var i = 0; i < n; i++) { var d = new byte[m.RsDepth == 0 ? m.FrameBytes - 4 : 223 * m.RsDepth]; rnd.NextBytes(d); d[0] = (byte)i; l.Add(d); }
        return l;
    }

    [Theory]
    [InlineData("cloudsat")]
    public void Uncoded_bpsk_frames_without_reed_solomon(string id)
    {
        var m = SbandReceiver.Missions.First(x => x.Id == id); var sent = Data(m, 12);
        var dec = new CcsdsConcatDecoder { Asm = m.Asm, Derandomize = m.Derandomize, PostDifferential = m.NrzM, NoRs = true, FrameSize = m.FrameBytes - 4 };
        var got = dec.DecodeUncoded(Soft(m, sent), qpsk: false);
        Assert.True(got.Count >= 10, $"frames {got.Count}");
        Assert.All(got, g => Assert.Contains(sent, s => s.SequenceEqual(g.Data)));
    }

    [Fact]
    public void Uncoded_qpsk_frames_with_reed_solomon_depth_5_and_a_phase_ambiguity()
    {
        var m = SbandReceiver.Missions.First(x => x.Id == "calipso"); var sent = Data(m, 6); var soft = Soft(m, sent);
        for (var i = 0; i + 1 < soft.Length; i += 2) (soft[i], soft[i + 1]) = (-soft[i + 1], soft[i]);   // a quarter-turn of the constellation
        var dec = new CcsdsConcatDecoder { Asm = m.Asm, Derandomize = true, Depth = 5 };
        var got = dec.DecodeUncoded(soft, qpsk: true);
        Assert.Equal(sent.Count, got.Count);
        for (var i = 0; i < sent.Count; i++) Assert.True(sent[i].SequenceEqual(got[i].Data));
    }

    [Fact]
    public void Frame_file_layout_has_marker_data_and_zero_parity()
    {
        var m = SbandReceiver.Missions.First(x => x.Id == "wsfm"); var data = new byte[892]; data[0] = 7;
        var f = SbandReceiver.FileFrame(m, data);
        Assert.Equal(1024, f.Length); Assert.Equal(new byte[] { 0x1A, 0xCF, 0xFC, 0x1D }, f[..4]); Assert.Equal(7, f[4]); Assert.All(f[(4 + 892)..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Offset_qpsk_baseband_of_MATS_is_recovered_at_a_fractional_samples_per_symbol_rate()
    {
        var m = SbandReceiver.Missions.First(x => x.Id == "mats"); var sent = Data(m, 80); var soft = Soft(m, sent);
        var nsym = soft.Length / 2; const double fs = 6_000_000; var baud = m.Baud; var beta = m.Rolloff;
        double Rrc(double t)
        {
            if (Math.Abs(t) < 1e-9) return 1 - beta + 4 * beta / Math.PI;
            if (Math.Abs(Math.Abs(4 * beta * t) - 1) < 1e-9) return beta / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * beta)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * beta)));
            return (Math.Sin(Math.PI * t * (1 - beta)) + 4 * beta * t * Math.Cos(Math.PI * t * (1 + beta))) / (Math.PI * t * (1 - Math.Pow(4 * beta * t, 2)));
        }
        var n = (int)(nsym / baud * fs); var re = new float[n]; var im = new float[n]; var rnd = new Random(5);
        for (var i = 0; i < n; i++)
        {
            var t = i * baud / fs - 0.37; var k0 = (int)Math.Floor(t); double ar = 0, ai = 0;
            for (var k = k0 - 8; k <= k0 + 9; k++) { if (k < 0 || k >= nsym) continue; ar += soft[2 * k] * Rrc(t - k); ai += soft[2 * k + 1] * Rrc(t - 0.5 - k); }
            var ph = 0.7 + 2 * Math.PI * 9000 * i / fs; var c = Math.Cos(ph); var sn = Math.Sin(ph);
            re[i] = (float)((ar * c - ai * sn) * 0.1 + 0.002 * (rnd.NextDouble() - 0.5)); im[i] = (float)((ar * sn + ai * c) * 0.1 + 0.002 * (rnd.NextDouble() - 0.5));
        }
        var dec = new CcsdsConcatDecoder { Asm = m.Asm, Derandomize = true, Depth = 5 };
        var got = dec.DecodeUncoded(SbandReceiver.Demodulate(re, im, fs, m), qpsk: true);
        Assert.True(got.Count >= sent.Count - 3, $"frames {got.Count}");
        Assert.All(got, g => Assert.Contains(sent, s2 => s2.SequenceEqual(g.Data)));
    }

    [Fact]
    public void Elektro_HRIT_recording_at_2_4_MS_per_second_gives_back_its_frames()
    {   // offset QPSK with the convolutional code, through the same file decoding the app uses; more than one 1 s piece, so the overlap between pieces is exercised
        var m = SbandReceiver.Missions.First(x => x.Id == "elektro_hrit"); var sent = Data(m, 200);
        var bits = Soft(m, sent).Select(v => (byte)(v > 0 ? 1 : 0)).ToArray(); var coded = Ccsds.Conv.Encode(bits);
        var nsym = coded.Length / 2; const double fs = 2_400_000; var baud = m.Baud; var beta = m.Rolloff;
        double Rrc(double t)
        {
            if (Math.Abs(t) < 1e-9) return 1 - beta + 4 * beta / Math.PI;
            if (Math.Abs(Math.Abs(4 * beta * t) - 1) < 1e-9) return beta / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * beta)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * beta)));
            return (Math.Sin(Math.PI * t * (1 - beta)) + 4 * beta * t * Math.Cos(Math.PI * t * (1 + beta))) / (Math.PI * t * (1 - Math.Pow(4 * beta * t, 2)));
        }
        var n = (int)(nsym / baud * fs); var raw = new byte[n * 2]; var rnd = new Random(5);
        for (var i = 0; i < n; i++)
        {
            var t = i * baud / fs - 0.37; var k0 = (int)Math.Floor(t); double ar = 0, ai = 0;
            for (var k = k0 - 8; k <= k0 + 9; k++) { if (k < 0 || k >= nsym) continue; ar += (coded[2 * k] == 1 ? 1 : -1) * Rrc(t - k); ai += (coded[2 * k + 1] == 1 ? 1 : -1) * Rrc(t - 0.5 - k); }
            var ph = 0.7 + 2 * Math.PI * 9000 * i / fs; var c = Math.Cos(ph); var sn = Math.Sin(ph);
            raw[2 * i] = (byte)Math.Clamp(127.5 + 40 * (ar * c - ai * sn) + 6 * (rnd.NextDouble() - 0.5), 0, 255);
            raw[2 * i + 1] = (byte)Math.Clamp(127.5 + 40 * (ar * sn + ai * c) + 6 * (rnd.NextDouble() - 0.5), 0, 255);
        }
        var iq = Path.GetTempFileName(); var cadu = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(iq, raw);
            var res = SbandReceiver.DecodeFile(iq, "cu8", fs, m, cadu, 1);
            // only the first tenth of a second (locking) and the cut last frame may be missing: nothing at the join between the pieces
            Assert.True(res.Frames >= sent.Count - 16, $"frames {res.Frames}");
            var got = File.ReadAllBytes(cadu).Chunk(1024).Select(f => f[4..(4 + 892)]).ToList();
            Assert.All(got, g => Assert.Contains(sent, s => s.SequenceEqual(g)));
        }
        finally { File.Delete(iq); File.Delete(cadu); }
    }
}
