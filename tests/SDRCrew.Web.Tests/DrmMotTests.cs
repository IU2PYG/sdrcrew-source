using System;
using System.IO;
using System.Linq;
using System.Numerics;
using SDRCrew.Web.Services.Drm;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DrmMotTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public DrmMotTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    [Theory]
    [InlineData("DreamWebcamApp_ModeA_10kHz.wav", 0)]
    [InlineData("PDRK_6140kHz_iq.wav", 0)]
    [InlineData("BBCWorldService3955kHz_IQ.wav", 1)]
    public void Dump_stream_bytes(string name, int stream)
    {
        if (Environment.GetEnvironmentVariable("DRMMOT_DUMP") != "1") return; var dir = DrmAacDecoderTests.Samples(); if (dir == null) return;
        var path = Directory.GetFiles(dir, name, SearchOption.AllDirectories).FirstOrDefault(); if (path == null) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var n = 0;
        rx.MscFrameDecoded += f => { if (n++ < 6 && stream < f.Streams.Length) _out.WriteLine($"frame {f.FrameNumber} len {f.Streams[stream].Length}: {BitConverter.ToString(f.Streams[stream], 0, Math.Min(f.Streams[stream].Length, 200)).Replace("-", "")}"); };
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
    }

    private static ushort Crc16(byte[] d, int off, int len)
    {
        uint crc = 0xFFFF;
        for (var i = 0; i < len; i++) { crc ^= (uint)d[off + i] << 8; for (var b = 0; b < 8; b++) crc = (crc & 0x8000) != 0 ? crc << 1 ^ 0x1021 : crc << 1; crc &= 0xFFFF; }
        return (ushort)(crc ^ 0xFFFF);
    }

    [Theory]
    [InlineData("DreamWebcamApp_ModeA_10kHz.wav", 0, 48)]
    [InlineData("PDRK_6140kHz_iq.wav", 0, 182)]
    [InlineData("BBCWorldService3955kHz_IQ.wav", 1, 23)]
    [InlineData("FMGold_DRM_iq.wav", 1, 23)]
    public void Find_packet_alignment(string name, int stream, int packetBytes)
    {
        if (Environment.GetEnvironmentVariable("DRMMOT_DUMP") != "1") return; var dir = DrmAacDecoderTests.Samples(); if (dir == null) return;
        var path = Directory.GetFiles(dir, name, SearchOption.AllDirectories).FirstOrDefault(); if (path == null) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var all = new System.Collections.Generic.List<byte>(); var frames = 0;
        rx.MscFrameDecoded += f => { if (stream < f.Streams.Length) { all.AddRange(f.Streams[stream]); frames++; } };
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        var buf = all.ToArray(); var best = -1; var bestN = -1;
        for (var off = 0; off < packetBytes; off++)
        {
            var ok = 0; for (var p = off; p + packetBytes <= buf.Length; p += packetBytes) { var c = Crc16(buf, p, packetBytes - 2); if (c == (buf[p + packetBytes - 2] << 8 | buf[p + packetBytes - 1])) ok++; }
            if (ok > bestN) { bestN = ok; best = off; }
        }
        _out.WriteLine($"{name}: {frames} frames, {buf.Length} bytes, best offset {best} with {bestN} CRC-valid packets of {(buf.Length - best) / packetBytes}");
    }

    [Theory]
    [InlineData("DreamWebcamApp_ModeA_10kHz.wav")]
    [InlineData("FMGold_DRM_iq.wav")]
    [InlineData("FMGold_xHE_ModeB_9khz.wav")]
    [InlineData("BBCWorldService3955kHz_IQ.wav")]
    [InlineData("PDRK_6140kHz_iq.wav")]
    public void Mot_objects_from_recordings(string name)
    {
        if (Environment.GetEnvironmentVariable("DRMMOT_DUMP") != "1") return; var dir = DrmAacDecoderTests.Samples(); if (dir == null) return;
        var path = Directory.GetFiles(dir, name, SearchOption.AllDirectories).FirstOrDefault(); if (path == null) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); DrmSdcInfo? sdc = null; rx.SdcDecoded += s => sdc = s;
        var pk = new DrmPacketReceiver(); var mot = new System.Collections.Generic.Dictionary<int, DrmMotAssembler>(); var units = new System.Collections.Generic.Dictionary<int, int>();
        var outDir = Path.Combine(Path.GetTempPath(), "drmmot", Path.GetFileNameWithoutExtension(name)); Directory.CreateDirectory(outDir); var objs = 0;
        pk.DataUnit += (id, u) =>
        {
            units[id] = units.GetValueOrDefault(id) + 1;
            if (!mot.TryGetValue(id, out var m)) { mot[id] = m = new DrmMotAssembler(); m.ObjectReceived += o => { objs++; File.WriteAllBytes(Path.Combine(outDir, $"p{id}_{o.TransportId}.{o.Extension}"), o.Body); _out.WriteLine($"  MOT object id {o.TransportId} type {o.ContentType}/{o.ContentSubType} name '{o.Name}' {o.Body.Length} bytes"); }; }
            m.Feed(u);
        };
        rx.MscFrameDecoded += f =>
        {
            if (sdc == null) return;
            foreach (var a in sdc.DataApps) if (a.packet && a.stream < f.Streams.Length) pk.Feed(f.Streams[a.stream], a.packetLen);
        };
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"{name}: apps [{(sdc == null ? "" : string.Join("; ", sdc.DataApps.Select(d => $"{d.Name} stream{d.stream} pid{d.packetId} len{d.packetLen}")))}] packets good {pk.GoodPackets} bad {pk.BadPackets}, units per packet id [{string.Join(", ", units)}], groups {string.Join("/", mot.Select(m => m.Key + ":" + m.Value.Groups + "ok," + m.Value.BadGroups + "bad"))}, objects {objs} -> {outDir}");
    }

    // ---------------------------------------------------------------------------------------------- the real recording
    [Fact]
    public void Webcam_recording_yields_whole_jpeg_pictures()
    {
        var dir = DrmAacDecoderTests.Samples(); if (dir == null) return;
        var path = Directory.GetFiles(dir, "DreamWebcamApp_ModeA_10kHz.wav", SearchOption.AllDirectories).FirstOrDefault(); if (path == null) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var pipe = new DrmAudioPipeline(rx); var pics = new System.Collections.Generic.List<DrmMotObject>(); pipe.ObjectReceived += pics.Add;
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"{pics.Count} pictures, {pipe.DataPacketsGood} good packets, {pipe.DataPacketsBad} bad");
        Assert.True(pics.Count >= 15, $"only {pics.Count} pictures"); Assert.Equal(0, pipe.DataPacketsBad);
        foreach (var p in pics) { Assert.Equal("jpg", p.Extension); Assert.Equal(0xFF, p.Body[0]); Assert.Equal(0xD8, p.Body[1]); Assert.Equal(0xFF, p.Body[^2]); Assert.Equal(0xD9, p.Body[^1]); }
    }

    // ---------------------------------------------------------------------------------------------- synthetic streams
    private static byte[] Packet(bool first, bool last, int id, int ci, byte[] data, int dataLen, bool padded)
    {
        var p = new byte[dataLen + 3]; p[0] = (byte)((first ? 0x80 : 0) | (last ? 0x40 : 0) | id << 4 | (padded ? 8 : 0) | ci & 7);
        if (padded) { p[1] = (byte)data.Length; Array.Copy(data, 0, p, 2, data.Length); } else Array.Copy(data, 0, p, 1, data.Length);
        var c = DrmCrc16.Compute(p, 0, p.Length - 2); p[^2] = (byte)(c >> 8); p[^1] = (byte)c; return p;
    }

    private static byte[] Group(int type, int tid, int seg, bool last, byte[] segData, bool crc = true)
    {
        var l = new System.Collections.Generic.List<byte> { (byte)((crc ? 0x40 : 0) | 0x20 | 0x10 | type), 0x00, (byte)(last ? 0x80 | seg >> 8 : seg >> 8), (byte)seg, 0x12, (byte)(tid >> 8), (byte)tid };
        l.Add((byte)(segData.Length >> 8 & 0x1F)); l.Add((byte)segData.Length); l.AddRange(segData);
        if (crc) { var a = l.ToArray(); var c = DrmCrc16.Compute(a, 0, a.Length); l.Add((byte)(c >> 8)); l.Add((byte)c); }
        return l.ToArray();
    }

    private static byte[] MotHeader(int bodySize, string name)
    {
        var n = System.Text.Encoding.UTF8.GetBytes(name); var h = new System.Collections.Generic.List<byte>();
        var hdrSize = 7 + 2 + 1 + n.Length;
        h.Add((byte)(bodySize >> 20)); h.Add((byte)(bodySize >> 12)); h.Add((byte)(bodySize >> 4)); h.Add((byte)((bodySize & 15) << 4 | hdrSize >> 9)); h.Add((byte)(hdrSize >> 1)); h.Add((byte)((hdrSize & 1) << 7 | 2 << 1)); h.Add(1);   // content type 2 (image), subtype 1 (JPEG)
        h.Add(0xCC); h.Add((byte)(n.Length + 1)); h.Add(0); h.AddRange(n);                                                                                  // ContentName: PLI 3, id 0x0C, length, charset 0, text
        return h.ToArray();
    }

    private static System.Collections.Generic.List<byte[]> Packetise(byte[] unit, int id, ref int ci, int dataLen)
    {
        var res = new System.Collections.Generic.List<byte[]>();
        for (var pos = 0; pos < unit.Length; pos += dataLen)
        {
            var n = Math.Min(dataLen, unit.Length - pos); var chunk = new byte[n]; Array.Copy(unit, pos, chunk, 0, n);
            var padded = n < dataLen; if (padded && n > dataLen - 1) { padded = false; }
            res.Add(Packet(pos == 0, pos + n >= unit.Length, id, ci++, chunk, dataLen, padded));
            if (n < dataLen && !padded) { }
        }
        return res;
    }

    [Fact]
    public void Synthetic_object_in_segments_is_reassembled_with_name_and_body()
    {
        var body = new byte[1500]; new Random(7).NextBytes(body); body[0] = 0xFF; body[1] = 0xD8;
        var groups = new System.Collections.Generic.List<byte[]> { Group(3, 77, 0, true, MotHeader(body.Length, "slide1.jpg")) };
        for (var s = 0; s * 400 < body.Length; s++) { var n = Math.Min(400, body.Length - s * 400); var seg = new byte[n]; Array.Copy(body, s * 400, seg, 0, n); groups.Add(Group(4, 77, s, (s + 1) * 400 >= body.Length, seg)); }
        var pk = new DrmPacketReceiver(); var mot = new DrmMotAssembler(); DrmMotObject? got = null; mot.ObjectReceived += o => got = o; pk.DataUnit += (_, u) => mot.Feed(u);
        var ci = 0; var all = new System.Collections.Generic.List<byte>();
        foreach (var g in groups) foreach (var p in Packetise(g, 1, ref ci, 45)) all.AddRange(p);
        var frame = all.ToArray();
        for (var off = 0; off < frame.Length; off += 48 * 20) { var n = Math.Min(48 * 20, frame.Length - off); var f = new byte[n]; Array.Copy(frame, off, f, 0, n); pk.Feed(f, 45); }
        Assert.NotNull(got); Assert.Equal("slide1.jpg", got!.Name); Assert.Equal(77, got.TransportId); Assert.True(got.IsImage); Assert.Equal("jpg", got.Extension); Assert.Equal(body, got.Body); Assert.Equal(0, pk.BadPackets);
    }

    [Fact]
    public void A_lost_packet_drops_the_unit_and_a_corrupt_group_is_refused()
    {
        var body = new byte[300]; new Random(3).NextBytes(body);
        var groups = new[] { Group(3, 5, 0, true, MotHeader(body.Length, "a.jpg")), Group(4, 5, 0, true, body) };
        var pk = new DrmPacketReceiver(); var mot = new DrmMotAssembler(); var count = 0; mot.ObjectReceived += _ => count++; pk.DataUnit += (_, u) => mot.Feed(u);
        var ci = 0; var pkts = new System.Collections.Generic.List<byte[]>(); foreach (var g in groups) pkts.AddRange(Packetise(g, 2, ref ci, 45));
        // drop a middle packet of the body: its unit must not come out, CRC of the packets is fine for the others
        var damaged = pkts.Where((_, i) => i != 3).ToList(); foreach (var p in damaged) pk.Feed(p, 45);
        Assert.Equal(0, count);
        // the same stream, complete, now works (the transport id was not marked as done by the failure)
        ci = 0; foreach (var g in groups) foreach (var p in Packetise(g, 2, ref ci, 45)) pk.Feed(p, 45);
        Assert.Equal(1, count);
        // a flipped bit in a data group is caught by its CRC
        var bad = (byte[])groups[1].Clone(); bad[20] ^= 0x10; var m2 = new DrmMotAssembler(); m2.Feed(bad); Assert.Equal(1, m2.BadGroups);
    }

    [Fact]
    public void Padded_packets_and_the_data_application_entity_are_understood()
    {
        var pk = new DrmPacketReceiver(); byte[]? unit = null; pk.DataUnit += (id, u) => unit = u;
        var data = new byte[] { 1, 2, 3, 4, 5 }; pk.Feed(Packet(true, true, 3, 0, data, 20, true), 20);
        Assert.Equal(data, unit); Assert.Equal(1, pk.GoodPackets);
        // a packet with a damaged CRC is counted and ignored
        var p = Packet(true, true, 0, 1, data, 20, true); p[5] ^= 1; unit = null; pk.Feed(p, 20); Assert.Null(unit); Assert.Equal(1, pk.BadPackets);
    }

    [Theory]
    [InlineData("FMGold_DRM_iq.wav")]
    [InlineData("BBCWorldService3955kHz_IQ.wav")]
    [InlineData("CRN1_13825kHz_iq.wav")]
    public void Dump_data_units(string name)
    {
        if (Environment.GetEnvironmentVariable("DRMMOT_DUMP") != "1") return; var dir = DrmAacDecoderTests.Samples(); if (dir == null) return;
        var path = Directory.GetFiles(dir, name, SearchOption.AllDirectories).FirstOrDefault(); if (path == null) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); DrmSdcInfo? sdc = null; rx.SdcDecoded += s => sdc = s;
        var pk = new DrmPacketReceiver(); var n = 0;
        pk.DataUnit += (id, u) => { if (n++ < 12) _out.WriteLine($"unit pid {id} len {u.Length}: {BitConverter.ToString(u, 0, Math.Min(u.Length, 40)).Replace("-", "")}"); };
        rx.MscFrameDecoded += f => { if (sdc != null) foreach (var a in sdc.DataApps) if (a.packet && a.stream < f.Streams.Length) { pk.Feed(f.Streams[a.stream], a.packetLen); break; } };
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"{name}: apps [{string.Join("; ", sdc!.DataApps.Select(d => $"short{d.shortId} stream{d.stream} pid{d.packetId} domain{d.domain} userApp 0x{d.userApp:X3} len{d.packetLen}"))}] units {n}");
    }

    [Fact]
    public void Diagnose_slideshow_recording()
    {
        if (Environment.GetEnvironmentVariable("DRMMOT_DUMP") != "1") return; var dir = DrmAacDecoderTests.Samples(); if (dir == null) return;
        var path = Directory.GetFiles(dir, "RTLwithSlideshow_DRM_iq.wav", SearchOption.AllDirectories).FirstOrDefault(); if (path == null) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var n = 0; rx.Log += m => { if (n++ < 40) _out.WriteLine("log: " + m); };
        var fac = 0; rx.FacDecoded += _ => fac++;
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"rate {rate}, {x.Length} samples ({x.Length / (double)rate:0} s), locked {rx.Locked}, mode {rx.Mode}, SNR {rx.SnrDb:0.0}, FAC {fac}");
    }

    [Fact]
    public void Survey_data_applications()
    {
        if (Environment.GetEnvironmentVariable("DRMMOT_SURVEY") != "1") return; var dir = DrmAacDecoderTests.Samples(); if (dir == null) return;
        foreach (var path in Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).OrderBy(p => p))
        {
            try
            {
                var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); DrmSdcInfo? sdc = null;
                rx.SdcDecoded += s => sdc = s;
                for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
                _out.WriteLine($"{Path.GetFileName(path)}: {(sdc == null ? "no SDC" : sdc.ToString())}; data apps [{(sdc == null ? "" : string.Join("; ", sdc.DataApps.Select(d => $"id{d.shortId} stream{d.stream} packet={d.packet} len={d.packetLen} pid={d.packetId} domain={d.domain} app=0x{d.userApp:X3}")))}]");
            }
            catch (Exception e) { _out.WriteLine(Path.GetFileName(path) + ": " + e.GetType().Name + " " + e.Message); }
        }
    }
}
