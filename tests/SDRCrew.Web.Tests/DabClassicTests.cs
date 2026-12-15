using System;
using System.Collections.Generic;
using SDRCrew.Web.Models.Dab;
using SDRCrew.Web.Services.Dab;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DabClassicTests
{
    [Fact]
    public void Every_short_form_protection_profile_fits_its_sub_channel()
    {
        foreach (var (length, level, rate) in DabProtectionTables.UepProtLevelTable)
        {
            var table = DabMscProtection.BuildUepIndexTable(rate, level, out var infoBits);
            Assert.NotNull(table);
            Assert.Equal(24 * rate, infoBits);
            Assert.Equal(4 * (infoBits + 6), table!.Length);
            var kept = 0;
            foreach (var b in table) if (b) kept++;
            // a few profiles leave up to 8 padding bits at the end of the sub-channel
            Assert.True(kept <= length * 64 && length * 64 - kept <= 8, $"{rate} kbit/s level {level}: keeps {kept} bits, sub-channel has {length * 64}");
        }
    }

    // Transmit side of the MSC for one classic DAB sub-channel: energy dispersal, rate 1/4 convolutional code with tail, puncturing, time interleaving.
    private static double[][] Encode(byte[][] frames, bool[] indexTable, int infoBits, int keptBits)
    {
        var map = new[] { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 };
        var coded = new List<double[]>();
        foreach (var frame in frames)
        {
            var bits = new byte[infoBits];
            for (var i = 0; i < infoBits; i++) bits[i] = (byte)((frame[i >> 3] >> (7 - (i & 7))) & 1);
            DabEnergyDispersal.Descramble(bits, 0, bits.Length);   // XOR with the same PRBS
            var tx = new double[indexTable.Length];
            var hist = new int[7];                                   // hist[1] = previous input bit ... hist[6] = oldest
            for (var step = 0; step < infoBits + 6; step++)
            {
                var a = step < infoBits ? bits[step] : 0;
                var x0 = a ^ hist[2] ^ hist[3] ^ hist[5] ^ hist[6];
                var x1 = a ^ hist[1] ^ hist[2] ^ hist[3] ^ hist[6];
                var x2 = a ^ hist[1] ^ hist[4] ^ hist[6];
                var x3 = x0;
                var o = new[] { x0, x1, x2, x3 };
                for (var k = 0; k < 4; k++) tx[4 * step + k] = o[k] == 0 ? 1.0 : -1.0;
                for (var h = 6; h > 1; h--) hist[h] = hist[h - 1];
                hist[1] = a;
            }
            var kept = new double[keptBits]; var n = 0;
            for (var i = 0; i < indexTable.Length; i++) if (indexTable[i]) kept[n++] = tx[i];
            Assert.True(n <= keptBits);
            coded.Add(kept);
        }
        var inter = new double[frames.Length + 16][];
        for (var t = 0; t < inter.Length; t++)
        {
            inter[t] = new double[keptBits];
            for (var i = 0; i < keptBits; i++)
            {
                var c = t - map[i & 15];
                inter[t][i] = c >= 0 && c < coded.Count ? coded[c][i] : 0;
            }
        }
        return inter;
    }

    [Fact]
    public void Classic_dab_sub_channel_comes_back_as_the_mp2_frames_that_were_sent()
    {
        var sub = new DabSubChannelInfo { SubChId = 3, StartAddrCu = 40, LengthCu = 96, ShortForm = true, ProtLevel = 3, BitRateKbps = 128, InUse = true };
        var table = DabMscProtection.BuildUepIndexTable(128, 3, out var infoBits)!;
        var frames = new List<byte[]>();
        for (var n = 0; n < 12; n++) frames.Add(Mp2DecoderTests.ToneFrame(5 + 2 * n));
        var cifs = Encode(frames.ToArray(), table, infoBits, sub.LengthCu * 64);

        var dec = new DabMscLiveDecoder(sub, mp2: true);
        Assert.True(dec.IsValid);
        var got = new List<byte[]>();
        var rnd = new Random(3);
        foreach (var cif in cifs)
        {
            var raw = new double[55296];
            for (var i = 0; i < raw.Length; i++) raw[i] = (rnd.NextDouble() - 0.5) * 0.1;      // other sub-channels: noise
            Array.Copy(cif, 0, raw, sub.StartAddrCu * 64, cif.Length);
            got.AddRange(dec.PushCif(raw));
        }
        Assert.Equal(frames.Count, got.Count);
        for (var n = 0; n < frames.Count; n++) Assert.Equal(frames[n], got[n]);
    }

    [Fact]
    public void Listener_turns_mp2_frames_into_48k_stereo_pcm()
    {
        var l = new SDRCrew.Web.Services.DabAudioListener();
        l.Start(0x1234);
        var (_, reader) = l.Subscribe();
        var frame = Mp2DecoderTests.ToneFrame(25);
        for (var i = 0; i < 6; i++) l.FeedMp2Frame(frame);
        byte[]? last = null;
        while (reader.TryRead(out var b)) last = b;
        Assert.NotNull(last);
        Assert.Equal(1152 * 4, last!.Length);
        var peak = 0;
        for (var i = 0; i < last.Length; i += 2) peak = Math.Max(peak, Math.Abs((short)(last[i] | (last[i + 1] << 8))));
        Assert.InRange(peak, 100, 32767);
    }
}
