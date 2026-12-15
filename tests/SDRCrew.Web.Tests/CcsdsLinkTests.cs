using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

/// <summary>The links of the SatDump table through our own transmitter (LinkTransmitter): SIMULATED ONLY. All of them: SbandBench links.</summary>
public class CcsdsLinkTests
{
    [Theory]
    [InlineData("aws_pfm")]          // QPSK, convolutional, RS depth 5
    [InlineData("jpss_hrd")]         // offset QPSK, convolutional, NRZ-M
    [InlineData("aim_dump")]         // BPSK, no convolutional code, NRZ-M, shortened RS
    [InlineData("cloudsat_link")]    // BPSK, no Reed-Solomon, own sync marker
    [InlineData("mats_dump")]        // offset QPSK, no convolutional code
    [InlineData("adityal1_tlm_link")]// PM with a subcarrier
    [InlineData("elektro_ggak")]     // PM, NRZ directly on the carrier
    [InlineData("gcom_s_band")]      // frame shorter than a full codeword
    [InlineData("terra_db")]         // derandomized after Reed-Solomon, BPSK rotated
    [InlineData("aqua_db")]          // NRZ-M on each rail
    [InlineData("metop_dump")]
    [InlineData("orion_link")]       // LDPC AR4JA 1/2
    [InlineData("iris_dump")]        // LDPC 7/8 with its own frames inside
    [InlineData("tgo_link")]         // turbo 1/2 on a subcarrier
    [InlineData("stereo_hr")]        // turbo, BPSK
    [InlineData("fengyun3_g_ahrpt")] // a code on each rail, 3/4
    [InlineData("fengyun3_abc_mpt")] // the same, 1/2
    public void Frames_of_a_link_come_back(string id)
    {
        var link = CcsdsLinks.Get(id)!; Assert.NotNull(link);
        var signal = LinkTransmitter.Build(link, 40);
        var iq = Path.GetTempFileName(); var output = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(iq, signal.Cu8);
            var res = SbandReceiver.DecodeFile(iq, "cu8", signal.SampleRate, link, output);
            var bytes = File.Exists(output) ? File.ReadAllBytes(output) : Array.Empty<byte>();
            var got = bytes.Chunk(link.CaduBytes).Select(c => c[4..]).ToList();
            var found = signal.Data.Count(d => got.Any(g => g.Take(d.Length).SequenceEqual(d)));
            Assert.True(found >= signal.Data.Count * 3 / 5, $"{found}/{signal.Data.Count} frames ({res.Case})");   // the first ones are lost while the demodulator locks
        }
        finally { File.Delete(iq); File.Delete(output); }
    }

    [Theory]
    [InlineData("2/3")]
    [InlineData("3/4")]
    [InlineData("5/6")]
    [InlineData("7/8")]
    public void Punctured_codes_are_put_back_together(string rate)
    {
        var link = CcsdsLinks.Get("aws_pfm")! with { Rate = rate };
        var rnd = new Random(4); var bits = Enumerable.Range(0, 6000).Select(_ => (byte)rnd.Next(2)).ToArray();
        var full = Ccsds.Conv.Encode(bits);
        var pattern = rate switch { "2/3" => new[] { 0, 1, 0 }, "3/4" => new[] { 0, 1, 0, 1 }, "5/6" => new[] { 0, 1, 0, 1, 2, 1 }, _ => new[] { 0, 1, 1, 1, 0, 1, 2, 1 } };
        var sent = new List<float>(); var at = 0;
        for (var i = 0; at + 1 < full.Length; i++)
        {
            var p = pattern[i % pattern.Length];
            sent.Add((p == 2 ? full[at + 1] : full[at]) == 1 ? 1f : -1f); at += p == 0 ? 1 : 2;
        }
        var decoded = Ccsds.Conv.Decode(CcsdsFrameDecoder.Depuncture(sent.ToArray(), rate, 0));
        var wrong = 0; for (var i = 100; i < Math.Min(decoded.Length, bits.Length) - 100; i++) if (decoded[i] != bits[i]) wrong++;
        Assert.Equal(0, wrong);
        Assert.Equal(link.Rate, rate);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void DvbS_gives_the_transport_stream_back(int rate)
    {
        var link = CcsdsLinks.Get("iss_hamtv")!;
        var signal = LinkTransmitter.Dvbs(link, 300, 14, 6, rate);
        var iq = Path.GetTempFileName(); var output = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(iq, signal.Cu8);
            var res = SbandReceiver.DecodeFile(iq, "cu8", signal.SampleRate, link, output);
            var got = File.ReadAllBytes(output).Chunk(188).ToList();
            Assert.All(got, g => Assert.Equal(0x47, g[0]));
            var found = signal.Data.Count(d => got.Any(g => g.Skip(4).SequenceEqual(d)));
            Assert.True(found >= 240, $"{found}/300 packets ({res.Case})");
        }
        finally { File.Delete(iq); File.Delete(output); }
    }

    [Fact]
    public void Svissr_frames_come_back_and_make_pictures()
    {
        var link = CcsdsLinks.Get("fengyun_svissr")!;
        var signal = LinkTransmitter.SvissrFrames(link, 6, 14, 3);
        var iq = Path.GetTempFileName(); var output = Path.GetTempFileName(); var pictures = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllBytes(iq, signal.Cu8);
            SbandReceiver.DecodeFile(iq, "cu8", signal.SampleRate, link, output);
            var got = File.ReadAllBytes(output).Chunk(Svissr.FrameBytes).ToList();
            var found = signal.Data.Count(d => got.Any(g => g.SequenceEqual(d)));
            Assert.True(found >= 5, $"{found}/6 frames, {got.Count} written");
            var files = Svissr.Images(output, pictures);
            Assert.Equal(5, files.Count);
        }
        finally { File.Delete(iq); File.Delete(output); Directory.Delete(pictures, true); }
    }

    [Theory]
    [InlineData("inspiresat7_tlm")] // BPSK
    [InlineData("veronika_link")]   // FSK
    public void Ax25_packets_come_back_as_kiss(string id)
    {
        var link = CcsdsLinks.Get(id)!;
        var signal = LinkTransmitter.Ax25(link, 40, 16, 4);
        var iq = Path.GetTempFileName(); var output = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(iq, signal.Cu8);
            var res = SbandReceiver.DecodeFile(iq, "cu8", signal.SampleRate, link, output);
            Assert.True(res.Frames >= 36, $"{res.Frames}/40 packets");
        }
        finally { File.Delete(iq); File.Delete(output); }
    }

    [Fact]
    public void Gvar_frames_come_back()
    {
        var link = CcsdsLinks.Get("goes_gvar")!;
        var signal = LinkTransmitter.GvarFrames(link, 8, 14, 5);
        var iq = Path.GetTempFileName(); var output = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(iq, signal.Cu8);
            SbandReceiver.DecodeFile(iq, "cu8", signal.SampleRate, link, output);
            var got = File.ReadAllBytes(output).Chunk(Gvar.FrameBytes).ToList();
            var found = signal.Data.Count(d => got.Any(g => g.SequenceEqual(d)));
            Assert.True(found >= 7, $"{found}/8 frames, {got.Count} written");
        }
        finally { File.Delete(iq); File.Delete(output); }
    }

    [Theory]
    [InlineData("noaa_gac", 4159)]
    [InlineData("noaa_dsb", 104)]
    [InlineData("goesn_sd", 60)]
    [InlineData("goes_mdl", 464)]
    public void Raw_frames_come_back(string id, int bytes)
    {
        var link = CcsdsLinks.Get(id)!;
        var signal = LinkTransmitter.Raw(link, 30, 16, 8);
        var iq = Path.GetTempFileName(); var output = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(iq, signal.Cu8);
            SbandReceiver.DecodeFile(iq, "cu8", signal.SampleRate, link, output);
            var got = File.ReadAllBytes(output).Chunk(bytes).ToList();
            // SD frames come out with their sequence removed: compare with it put back
            var sd = id == "goesn_sd" ? got.Select(g => g.Zip(RawLinks.SdNoise, (a, b) => (byte)(a ^ b)).ToArray()).ToList() : got;
            var found = signal.Data.Count(d => sd.Any(g => g.SequenceEqual(d)));
            Assert.True(found >= 27, $"{found}/30 frames, {got.Count} written");
        }
        finally { File.Delete(iq); File.Delete(output); }
    }

    [Fact]
    public void Geoscan_packets_reach_the_amateur_bank()
    {
        var link = CcsdsLinks.Get("horizon_uhf")!;
        var rnd = new Random(12); var bits = new List<byte>(); var sent = new List<byte[]>();
        void Byte(int v) { for (var i = 7; i >= 0; i--) bits.Add((byte)(v >> i & 1)); }
        for (var p = 0; p < 6; p++)
        {
            for (var i = 0; i < 40; i++) Byte(0x55);
            foreach (var b in new[] { 0x93, 0x0B, 0x51, 0xDE }) Byte(b);
            var data = new byte[74]; rnd.NextBytes(data); var crc = SatBits.Crc16(data.AsSpan(0, 72), 0x8005, 0xFFFF, false, 0);
            data[72] = (byte)(crc >> 8); data[73] = (byte)crc; sent.Add(data[..72]);
            var pn = SatBits.Pn9Bytes(74);
            for (var i = 0; i < 74; i++) Byte(data[i] ^ pn[i]);
            for (var i = 0; i < 40; i++) Byte(0x55);
        }
        var signal = LinkTransmitter.Fsk(link, bits.ToArray(), sent, 18, rnd);
        var iq = Path.GetTempFileName(); var output = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(iq, signal.Cu8);
            SbandReceiver.DecodeFile(iq, "cu8", signal.SampleRate, link, output);
            var text = File.ReadAllText(output);
            var found = sent.Count(d => text.Contains(Convert.ToHexString(d)));
            Assert.True(found >= 5, $"{found}/6 packets");
        }
        finally { File.Delete(iq); File.Delete(output); }
    }

    [Fact]
    public void Spino_packets_and_frames_in_baseband_data()
    {
        var bits = new List<byte>(); var rnd = new Random(2);
        void Byte(int v) { for (var i = 7; i >= 0; i--) bits.Add((byte)(v >> i & 1)); }
        for (var i = 0; i < 100; i++) bits.Add((byte)rnd.Next(2));
        foreach (var b in new[] { 0x2E, 0xFC, 0x98, 0x27 }) Byte(b);
        var data = new byte[60]; rnd.NextBytes(data); data[16] = 60 - 16; data[17] = 0;
        var crc = 0; for (var k = 0; k < 58; k++) { crc ^= data[k] << 8; for (var i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? (crc << 1 ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF; }
        data[58] = (byte)crc; data[59] = (byte)(crc >> 8);
        foreach (var b in data) Byte(b);
        var stx = new byte[RawLinks.StxBytes]; rnd.NextBytes(stx); stx[0] = 0x65; stx[1] = 0xA8; stx[2] = 0xF9;     // the sync word with its bits reversed
        var onAir = stx.SelectMany(b => Enumerable.Range(0, 8).Select(k => (b >> k & 1) != 0 ? 1f : -1f)).ToArray();
        Assert.Equal(stx, RawLinks.Stx(onAir)[0].Data);
        Assert.Equal(stx, RawLinks.Stx(onAir.Select(v => -v).ToArray())[0].Data);

        var frames = RawLinks.Spino(bits.Select(b => b != 0 ? 1f : -1f).ToArray());
        Assert.Single(frames); Assert.Equal(data, frames[0].Data.Skip(6));

        var cadu = new byte[2048]; rnd.NextBytes(cadu); cadu[0] = 0x1A; cadu[1] = 0xCF; cadu[2] = 0xFC; cadu[3] = 0x1D;
        var stream = new List<byte> { 1, 2, 3 }; stream.AddRange(cadu); stream.AddRange(cadu); stream.Add(0x1A);
        using var o = new MemoryStream();
        Assert.Equal(2, DvbS2Links.TakeCadus(stream, o)); Assert.Equal(cadu, o.ToArray().Take(2048)); Assert.Single(stream);
    }

    [Fact]
    public void Oceansat_frames_and_ocm_pictures()
    {
        var rnd = new Random(4); var noise = RawLinks.OceansatNoise(); var sent = new List<byte[]>(); var bits = new List<byte>();
        for (var i = 0; i < 1000; i++) bits.Add((byte)rnd.Next(2));
        for (var f = 0; f < 3; f++)
        {
            var frame = new byte[RawLinks.OceansatBytes]; rnd.NextBytes(frame);
            var air = frame.Select((b, i) => (byte)(b ^ noise[i])).ToArray();
            var sync = 0b0000000111111011111000010011001101UL;
            for (var k = 0; k < 34; k++) { var bit = (int)(sync >> (33 - k) & 1); air[k >> 3] = (byte)(bit != 0 ? air[k >> 3] | 0x80 >> (k & 7) : air[k >> 3] & ~(0x80 >> (k & 7))); }
            sent.Add(air.Select((b, i) => (byte)(b ^ noise[i])).ToArray());
            foreach (var b in air) for (var i = 7; i >= 0; i--) bits.Add((byte)(b >> i & 1));
        }
        // differential QPSK: the symbol number grows by the two bits; 0..3 = (++), (-+), (--), (+-)
        var soft = new float[bits.Count & ~1]; var s = 0;
        for (var i = 0; i < soft.Length; i += 2)
        {
            s = (s + (bits[i] << 1 | bits[i + 1])) & 3;
            (soft[i], soft[i + 1]) = s switch { 0 => (1f, 1f), 1 => (-1f, 1f), 2 => (-1f, -1f), _ => (1f, -1f) };
        }
        var frames = RawLinks.Oceansat(soft);
        Assert.Equal(3, frames.Count); Assert.Equal(sent[1], frames[1].Data);
        var file = Path.GetTempFileName(); var pictures = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllBytes(file, frames.SelectMany(x => x.Data).ToArray());
            Assert.Equal(8, RawLinks.OcmImages(file, pictures).Count);
        }
        finally { File.Delete(file); Directory.Delete(pictures, true); }
    }

    [Theory]
    [InlineData(MeteorXBand.Mode.Mtvza)]
    [InlineData(MeteorXBand.Mode.KmssBpsk)]
    [InlineData(MeteorXBand.Mode.KmssQpsk)]
    public void Meteor_xband_dumps_give_their_frames_back(MeteorXBand.Mode mode)
    {
        var rnd = new Random(6);
        var (sync, syncBits, frameBytes) = mode == MeteorXBand.Mode.Mtvza ? (0x38FB456AUL, 32, 380) : mode == MeteorXBand.Mode.KmssBpsk ? (0xAF5FFF50AA5AA0UL, 56, 60160) : (0x3DCD25621E46B8UL, 56, 60160);
        var inner = new List<byte>();
        for (var f = 0; f < 3; f++)
        {
            var frame = new byte[frameBytes]; rnd.NextBytes(frame);
            for (var k = 0; k < syncBits / 8; k++) frame[k] = (byte)(sync >> (syncBits - 8 - 8 * k));
            inner.AddRange(frame);
        }
        inner.AddRange(new byte[6000]);
        var bits = new List<byte>(); var at = 0;
        byte Next() => at < inner.Count ? inner[at++] : (byte)0;
        void Add(byte[] outer) { foreach (var b in outer) for (var i = 7; i >= 0; i--) bits.Add((byte)(b >> i & 1)); }
        while (at < inner.Count)
        {
            if (mode == MeteorXBand.Mode.Mtvza)
            {
                var o = new byte[384];
                for (var k = 0; k < 8; k++) for (var i = 0; i < 46; i++) o[2 + 48 * k + i] = (byte)(Next() ^ 0xAA);
                o[0] = 0xB3; o[48] = 0xE3; o[96] = 0x75; o[240] = 0; o[241] &= 0x7F;
                Add(o);
            }
            else if (mode == MeteorXBand.Mode.KmssBpsk)
            {
                var o = new byte[1536];
                for (var k = 0; k < 8; k++) for (var i = 0; i < 188; i++) o[2 + 192 * k + i] = Next();
                o[0] = 0; o[1] = 0x35; Array.Clear(o, 382, 4);
                Add(o);
            }
            else
            {
                var y = new byte[3072];
                for (var k = 0; k < 16; k++) for (var i = 0; i < 188; i++) y[192 * k + 4 + i] = (byte)(Next() ^ 0xF0);
                var half = new[] { new byte[1536], new byte[1536] };
                for (var c = 0; c < 384; c++) { Array.Copy(y, c * 8, half[0], c * 4, 4); Array.Copy(y, c * 8 + 4, half[1], c * 4, 4); }
                var o = new byte[3072];
                for (var k = 0; k < 1536; k++) { o[2 * k] = (byte)((half[0][k] & 0xF0) | half[1][k] >> 4); o[2 * k + 1] = (byte)((half[0][k] & 15) << 4 | (half[1][k] & 15)); }
                // the sync words live in the high halves of these bytes
                o[4] &= 0x0F; o[5] &= 0x0F; o[6] = (byte)((o[6] & 0x0F) | 0x50); o[7] = (byte)((o[7] & 0x0F) | 0x30);
                for (var k = 192; k < 200; k++) o[k] &= 0x0F;
                Add(o);
            }
        }
        var soft = new List<byte>();
        if (mode != MeteorXBand.Mode.KmssQpsk) { var last = 0; foreach (var b in bits) { last ^= b; soft.Add(unchecked((byte)(sbyte)(last != 0 ? 64 : -64))); } }
        else
        {
            var previous = 0;
            for (var i = 0; i + 1 < bits.Count; i += 2)
            {
                var want = bits[i] << 1 | (1 - bits[i + 1]);       // first branch of the decoder
                for (var s = 0; ; s++)
                {
                    var d = previous ^ s; var ou = ((s >> 1) ^ (s & 1)) == 1 ? (d & 1) << 1 | d >> 1 : d;
                    if (ou != want) continue;
                    previous = s; soft.Add(unchecked((byte)(sbyte)((s & 2) != 0 ? 64 : -64))); soft.Add(unchecked((byte)(sbyte)((s & 1) != 0 ? 64 : -64))); break;
                }
            }
        }
        var file = Path.GetTempFileName(); var output = Path.GetTempFileName(); var pictures = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllBytes(file, soft.ToArray());
            var found = MeteorXBand.Decode(file, output, mode);
            Assert.True(found >= 3, $"{found} frames");
            var data = File.ReadAllBytes(output);
            if (mode == MeteorXBand.Mode.Mtvza) { Assert.Equal(inner.Skip(380).Take(380), data.Skip(380).Take(380)); MeteorXBand.MtvzaImages(output, pictures); }
            else { Assert.True(data.Length >= 3 * MeteorXBand.KmssFrame); Assert.Equal(6, MeteorXBand.KmssImages(output, pictures).Count); }
        }
        finally { File.Delete(file); File.Delete(output); Directory.Delete(pictures, true); }
    }

    [Fact]
    public void Kanopus_stream_and_camera_pictures()
    {
        var rnd = new Random(9);
        // the air frame: eight blocks of 384 bytes, sync bytes in the first two, interleaved bit by bit
        var blocks = new byte[8][]; for (var f = 0; f < 8; f++) { blocks[f] = new byte[384]; rnd.NextBytes(blocks[f]); }
        for (var f = 0; f < 2; f++) { blocks[f][0] = 0x04; blocks[f][48] = 0xB3; blocks[f][96] = 0xE3; blocks[f][144] = 0x75; }
        var air = new byte[3072];
        for (var i = 0; i < 3072 * 8; i++) air[i >> 3] |= (byte)((blocks[i & 7][i / 64] >> (7 - (i / 8 & 7)) & 1) << (7 - (i & 7)));
        var bits = new List<byte>(); for (var r = 0; r < 4; r++) foreach (var b in air) for (var i = 7; i >= 0; i--) bits.Add((byte)(b >> i & 1));
        var soft = new List<byte>(); var previous = 0;
        for (var i = 0; i + 1 < bits.Count; i += 2)
        {
            var want = bits[i] << 1 | (1 - bits[i + 1]);
            for (var s = 0; ; s++)
            {
                var d = previous ^ s; var ou = ((s >> 1) ^ (s & 1)) == 1 ? (d & 1) << 1 | d >> 1 : d;
                if (ou != want) continue;
                previous = s; soft.Add(unchecked((byte)(sbyte)((s & 2) != 0 ? 64 : -64))); soft.Add(unchecked((byte)(sbyte)((s & 1) != 0 ? 64 : -64))); break;
            }
        }
        var file = Path.GetTempFileName(); var output = Path.GetTempFileName(); var pictures = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllBytes(file, soft.ToArray());
            var found = Kanopus.Decode(file, output);
            Assert.True(found >= 3, $"{found} frames");
            Assert.Equal(Kanopus.Unframe(air), File.ReadAllBytes(output).Skip(Kanopus.StreamBytes).Take(Kanopus.StreamBytes));

            var stream = new MemoryStream();
            for (var line = 0; line < 495 * 2; line++)
            {
                var frm = new byte[1960]; for (var i = 0; i < 16; i++) frm[i] = (byte)((i & 1) == 0 ? 0xF5 : 0x0A);
                var count = (line % 495) << 1; frm[1945] = (byte)count; frm[1946] = (byte)(count >> 8); frm[1944] = 7;
                stream.Write(frm);
            }
            File.WriteAllBytes(output, stream.ToArray());
            Assert.Equal(5, Kanopus.Images(output, pictures).Count);
        }
        finally { File.Delete(file); File.Delete(output); Directory.Delete(pictures, true); }
    }

    [Theory]
    [InlineData("himawaricast")]
    [InlineData("gk2a_uhrit")]
    public void DvbS2_links_write_their_data(string id)
    {
        var link = CcsdsLinks.Get(id)!; var cadus = link.Coding == "s2cadu";
        const int modcod = 4; var rate = DvbS2.QpskRates[modcod - 1]; var kbch = DvbS2.Kbch[modcod]; var ldpc = new DvbS2.Ldpc(rate);
        var rnd = new Random(7); var symbols = new List<System.Numerics.Complex>(); var sent = new List<byte[]>(); var payload = new Queue<byte>();
        for (var fr = 0; fr < 8; fr++)
        {
            var bytes = new byte[kbch / 8]; var room = bytes.Length - 10; var dfl = room * 8;
            if (cadus)
            {
                while (payload.Count < room)
                {
                    var cadu = new byte[DvbS2Links.CaduBytes]; rnd.NextBytes(cadu); cadu[0] = 0x1A; cadu[1] = 0xCF; cadu[2] = 0xFC; cadu[3] = 0x1D; sent.Add(cadu);
                    foreach (var b in cadu) payload.Enqueue(b);
                }
                for (var i = 0; i < room; i++) bytes[10 + i] = payload.Dequeue();
                bytes[0] = 0x72;
            }
            else
            {
                var packets = room / 188; dfl = packets * 188 * 8; bytes[0] = 0xF1; bytes[2] = 0x05; bytes[3] = 0xE0; bytes[6] = 0x47;
                for (var k = 0; k < packets; k++) { var packet = new byte[188]; rnd.NextBytes(packet); packet[0] = 0; Array.Copy(packet, 0, bytes, 10 + k * 188, 188); packet[0] = 0x47; sent.Add(packet); }
            }
            bytes[4] = (byte)(dfl >> 8); bytes[5] = (byte)dfl; bytes[9] = DvbS2.Crc8(bytes.AsSpan(0, 9));
            var scramble = DvbS2.BbSequence(kbch); var info = new byte[ldpc.K];
            for (var i = 0; i < kbch; i++) info[i] = (byte)((bytes[i / 8] >> (7 - i % 8) & 1) ^ scramble[i]);
            var word = ldpc.Encode(info); symbols.AddRange(DvbS2.HeaderSymbols(DvbS2.Plsc(modcod, false, false)));
            var turn = DvbS2.ScrambleSequence(); var a = 1 / Math.Sqrt(2);
            for (var k = 0; k < 32400; k++)
            {
                var v = new System.Numerics.Complex(word[2 * k] == 0 ? a : -a, word[2 * k + 1] == 0 ? a : -a);
                symbols.Add(turn[k] switch { 0 => v, 1 => new(-v.Imaginary, v.Real), 2 => -v, _ => new(v.Imaginary, -v.Real) });
            }
        }
        // root raised cosine at 4 samples a symbol, written as 8-bit IQ at four times the symbol rate
        const int Sps = 4; var alpha = link.Rolloff; var taps = 12 * Sps + 1; var h = new double[taps]; double sum = 0;
        for (var k = 0; k < taps; k++)
        {
            var t = (k - taps / 2) / (double)Sps; double v;
            if (Math.Abs(t) < 1e-9) v = 1 + alpha * (4 / Math.PI - 1);
            else if (Math.Abs(Math.Abs(t) - 1 / (4 * alpha)) < 1e-6) v = alpha / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * alpha)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * alpha)));
            else v = (Math.Sin(Math.PI * t * (1 - alpha)) + 4 * alpha * t * Math.Cos(Math.PI * t * (1 + alpha))) / (Math.PI * t * (1 - Math.Pow(4 * alpha * t, 2)));
            h[k] = v; sum += v * v;
        }
        var n = symbols.Count * Sps; var re = new double[n]; var im = new double[n];
        for (var s = 0; s < symbols.Count; s++)
            for (var k = 0; k < taps; k++) { var at = s * Sps + k - taps / 2 + 1; if (at < 0 || at >= n) continue; re[at] += symbols[s].Real * h[k] / Math.Sqrt(sum); im[at] += symbols[s].Imaginary * h[k] / Math.Sqrt(sum); }
        var sigma = Math.Sqrt(1 / (2 * Math.Pow(10, 1.0)));     // Es/N0 10 dB
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
        var iq = new byte[2 * n];
        for (var k = 0; k < n; k++)
        {
            iq[2 * k] = (byte)Math.Clamp(127.5 + 60 * (re[k] + sigma * Gauss()), 0, 255); iq[2 * k + 1] = (byte)Math.Clamp(127.5 + 60 * (im[k] + sigma * Gauss()), 0, 255);
        }
        var file = Path.GetTempFileName(); var output = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, iq);
            SbandReceiver.DecodeFile(file, "cu8", link.Baud * Sps, link, output);
            var got = File.ReadAllBytes(output); var size = cadus ? DvbS2Links.CaduBytes : 188;
            var found = Enumerable.Range(0, got.Length / size).Count(i => sent.Any(x => x.AsSpan().SequenceEqual(got.AsSpan(i * size, size))));
            Assert.True(found >= sent.Count / 2, $"{found}/{sent.Count}");
        }
        finally { File.Delete(file); File.Delete(output); }
    }

    [Fact]
    public void Reed_Solomon_239_and_shortened_codewords_are_corrected()
    {
        foreach (var (rs239, fill) in new[] { (false, 0), (true, 0), (false, 7), (true, 9) })
        {
            var rs = new Ccsds.ReedSolomon(rs239); var rnd = new Random(fill + 1); const int depth = 4;
            var n = 255 - fill; var block = new byte[n * depth]; var data = new byte[depth][];
            for (var c = 0; c < depth; c++)
            {
                var message = new byte[255 - rs.Nroots]; data[c] = new byte[message.Length - fill]; rnd.NextBytes(data[c]); data[c].CopyTo(message, fill);
                var cw = rs.Encode(message);
                for (var i = 0; i < n; i++) block[i * depth + c] = cw[fill + i];
            }
            for (var k = 0; k < rs.Nroots / 2 * depth; k++) block[k * 3] ^= 0x5A;
            Assert.True(rs.DecodeShortened(block, depth, fill, false, out var errors), $"rs239={rs239} fill={fill}");
            Assert.True(errors > 0);
            for (var c = 0; c < depth; c++) for (var i = 0; i < data[c].Length; i++) Assert.Equal(data[c][i], block[i * depth + c]);
        }
    }

    [Fact]
    public void Pipelines_of_the_table_are_listed_and_own_receivers_keep_their_path()
    {
        var listed = SatPipelines.Load();
        foreach (var l in CcsdsLinks.All) { Assert.True(SatPipelines.IsNative(l.Id), l.Id); Assert.Contains(listed, p => p.Id == l.Id); }
        Assert.Null(SatPipelines.GenericLink("meteor_m2-x_lrpt"));   // has its own receiver
        Assert.NotNull(SatPipelines.GenericLink("jpss_hrd"));
    }

    [Theory]
    [InlineData("1/2", 1024, 2.6)]
    [InlineData("2/3", 1024, 3.2)]
    [InlineData("4/5", 1024, 4.2)]
    [InlineData("1/2", 4096, 2.2)]
    [InlineData("7/8", 0, 4.6)]
    public void Ldpc_corrects_a_noisy_codeword(string rate, int block, double ebN0Db)
    {
        var code = new CcsdsLdpc(rate, block); var encoder = new LinkTransmitter.LdpcEncoder(code); var rnd = new Random(3);
        var info = Enumerable.Range(0, code.DataBits).Select(_ => (byte)rnd.Next(2)).ToArray();
        var word = encoder.Encode(info);
        // noise for the wanted energy per information bit
        var sigma = Math.Sqrt(code.Transmitted / (2.0 * code.DataBits * Math.Pow(10, ebN0Db / 10)));
        var soft = word.Select(b => (float)((b == 1 ? 1 : -1) + sigma * Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble()))).ToArray();
        var raw = soft.Zip(word).Count(p => (p.First > 0 ? 1 : 0) != p.Second);
        var decoded = code.Decode(soft, 50, out var ok);
        Assert.True(raw > 20);                      // the noise did break bits
        Assert.True(ok);
        Assert.Equal(info, decoded.Take(code.DataBits).ToArray());
    }

    [Theory]
    [InlineData("1/2", 223, 2.0)]
    [InlineData("1/3", 446, 1.6)]
    [InlineData("1/4", 892, 1.4)]
    [InlineData("1/6", 1115, 1.0)]
    public void Turbo_corrects_a_noisy_block(string rate, int bytes, double ebN0Db)
    {
        var code = new CcsdsTurbo(rate, bytes); var rnd = new Random(5);
        var info = Enumerable.Range(0, code.Bits).Select(_ => (byte)rnd.Next(2)).ToArray();
        var word = code.Encode(info);
        var sigma = Math.Sqrt(code.CodewordBits / (2.0 * code.Bits * Math.Pow(10, ebN0Db / 10)));
        var soft = word.Select(b => (float)((b == 1 ? 1 : -1) + sigma * Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble()))).ToArray();
        Assert.True(soft.Zip(word).Count(p => (p.First > 0 ? 1 : 0) != p.Second) > code.Bits / 20);
        Assert.Equal(info, code.Decode(soft, 10));
    }
}
