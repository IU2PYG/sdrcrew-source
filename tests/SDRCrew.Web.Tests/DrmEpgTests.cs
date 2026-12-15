using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using SDRCrew.Web.Services.Drm;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DrmEpgTests
{
    private static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));
    private static byte[] Tlv(int tag, params byte[][] parts)
    {
        var body = parts.SelectMany(x => x).ToArray(); var l = new List<byte> { (byte)tag };
        if (body.Length < 0xFE) l.Add((byte)body.Length); else { l.Add(0xFE); l.Add((byte)(body.Length >> 8)); l.Add((byte)body.Length); }
        l.AddRange(body); return l.ToArray();
    }
    private static byte[] Text(string s) => Tlv(0x01, Encoding.UTF8.GetBytes(s));

    // Binary programme information example of TS 102 371 annex C.2 (DAB service scope)
    private const string SpecPi = "02 35 21 33 24 16 80 04 33BFC440 81 04 33BFC480 25 08 80 06 40E1CE15C224 1C 19 81 03 FAE451 11 04 01 02 504D 19 0C 2C 0A 80 04 33BFC440 81 02 0E10";

    private static DrmMotObject Obj(int sub, byte[] body, int tid = 1, params (int id, byte[] data)[] ps)
    {
        var o = new DrmMotObject { TransportId = tid, ContentType = 7, ContentSubType = sub, Body = body };
        foreach (var p in ps) o.Params[p.id] = p.data; return o;
    }

    [Fact]
    public void Spec_example_decodes_to_tree_with_time_and_duration()
    {
        var root = DrmSpi.Parse(H(SpecPi))!; Assert.NotNull(root); Assert.Equal(0x02, root.Tag);
        var sch = root.Kid(0x21)!; var prog = sch.Kid(0x1C)!;
        var sid = prog.Attr(0x81)!; Assert.Equal(16442449, sid[0] << 16 | sid[1] << 8 | sid[2]);
        Assert.Equal("PM", DrmSpi.CData(prog.Kid(0x11), new Dictionary<int, byte[]>()));
        var time = prog.Kid(0x19)!.Kid(0x2C)!;
        Assert.True(DrmSpi.TryTime(time.Attr(0x80), out var utc, out var lto)); Assert.Equal(new DateTime(2003, 12, 18, 17, 0, 0, DateTimeKind.Utc), utc); Assert.Equal(0, lto);
        Assert.Equal(3600, time.Attr(0x81)![0] << 8 | time.Attr(0x81)![1]);
        Assert.True(DrmSpi.TryTime(sch.Kid(0x24)!.Attr(0x81), out var stop, out _)); Assert.Equal(new DateTime(2003, 12, 18, 18, 0, 0, DateTimeKind.Utc), stop);
    }

    [Fact]
    public void Drm_schedule_gives_programmes_for_the_service()
    {
        var pi = H(SpecPi.Replace("80 06 40E1CE15C224", "80 03 123456").Replace("25 08", "25 05").Replace("24 16", "24 13").Replace("33 24", "30 24").Replace("02 35", "02 32"));
        // lengths: scope 19, schedule 48 (0x30), epg 50 (0x32)
        var svc = new DrmEpgService(); svc.Feed(Obj(1, pi));
        var list = svc.Programmes(0x123456); Assert.Single(list);
        Assert.Equal("PM", list[0].Name); Assert.Equal(16442449, list[0].ShortId); Assert.Equal(3600, list[0].DurationSeconds);
        Assert.Equal(new DateTime(2003, 12, 18, 18, 0, 0, DateTimeKind.Utc), list[0].End);
    }

    [Fact]
    public void Service_information_with_tokens_and_local_offset()
    {
        var token = Tlv(0x04, new byte[] { 0x01, 6 }.Concat(Encoding.UTF8.GetBytes("Radio ")).ToArray());
        var service = Tlv(0x28, Tlv(0x29, new byte[] { 0x80, 3, 0xAB, 0xCD, 0xEF }), Tlv(0x10, Tlv(0x01, new byte[] { 0x01 }.Concat(Encoding.UTF8.GetBytes("Uno")).ToArray())), Tlv(0x12, Tlv(0x01, new byte[] { 0x01 }.Concat(Encoding.UTF8.GetBytes("Italia")).ToArray())));
        // the attribute 0x01 is built by hand above: tag 0x01, length, bytes
        var si = Tlv(0x03, token, service);
        var svc = new DrmEpgService(); svc.Feed(Obj(0, si));
        var s = Assert.Single(svc.Services); Assert.Equal(0xABCDEF, s.Sid); Assert.Equal("Radio Uno", s.ShortName); Assert.Equal("Radio Italia", s.Name);
        // time with LTO +1 h, long form with seconds: MJD 52991 = 2003-12-18
        Assert.True(DrmSpi.TryTime(LongTime(), out var utc, out var lto));
        Assert.Equal(new DateTime(2003, 12, 18, 17, 0, 30, DateTimeKind.Utc), utc); Assert.Equal(60, lto);
    }

    private static byte[] LongTime()
    {
        // rfa 0, date 52991 (17 bits), rfa 0, LTO flag 1, UTC flag 1, hours 17, minutes 0, seconds 30, 10 reserved bits, LTO byte: +1 h = 2 half hours
        ulong v = 0; v = v << 1 | 0; v = v << 17 | 52991; v = v << 1 | 0; v = v << 1 | 1; v = v << 1 | 1; v = v << 5 | 17; v = v << 6 | 0; v = v << 6 | 30; v = v << 10 | 0;   // 1+17+1+1+1+5+6+6+10 = 48 bits
        var b = new byte[7]; for (var i = 0; i < 6; i++) b[i] = (byte)(v >> (40 - 8 * i)); b[6] = 2; return b;
    }

    [Fact]
    public void Advanced_profile_gzip_object_adds_description_to_the_basic_programme()
    {
        byte[] Sch(params byte[][] prog) => Tlv(0x02, Tlv(0x21, Tlv(0x24, Tlv(0x25, new byte[] { 0x80, 3, 0, 0, 7 })), prog.SelectMany(x => x).ToArray()));
        var basic = Sch(Tlv(0x1C, new byte[] { 0x81, 3, 0, 0, 9 }, Tlv(0x11, Text("News")), Tlv(0x19, Tlv(0x2C, new byte[] { 0x80, 4, 0x33, 0xBF, 0xC4, 0x40, 0x81, 2, 0x0E, 0x10 }))));
        var adv = Sch(Tlv(0x1C, new byte[] { 0x81, 3, 0, 0, 9 }, Tlv(0x13, Tlv(0x1B, Text("Headlines of the hour")))));
        using var ms = new MemoryStream(); using (var gz = new GZipStream(ms, CompressionLevel.Optimal, true)) gz.Write(adv, 0, adv.Length);
        var svc = new DrmEpgService(); var n = 0; svc.Updated += () => n++;
        svc.Feed(Obj(1, basic, 1)); svc.Feed(Obj(1, ms.ToArray(), 2, (0x11, new byte[] { 1 }), (0x21, new byte[] { 2 })));
        var p = Assert.Single(svc.Programmes(7)); Assert.Equal("News", p.Name); Assert.Equal("Headlines of the hour", p.Description); Assert.NotNull(p.Start); Assert.True(n >= 2);
        var before = svc.Updates; svc.Feed(Obj(1, basic, 1)); Assert.Equal(before, svc.Updates);   // an unchanged repetition is not an update
    }

    // --- MOT directory mode ---

    private static byte[] Group(int type, int tid, int seg, bool last, byte[] segData)
    {
        var l = new List<byte> { (byte)(0x40 | 0x20 | 0x10 | type), 0x00, (byte)(last ? 0x80 | seg >> 8 : seg >> 8), (byte)seg, 0x12, (byte)(tid >> 8), (byte)tid, (byte)(segData.Length >> 8 & 0x1F), (byte)segData.Length };
        l.AddRange(segData); var a = l.ToArray(); var c = DrmCrc16.Compute(a, 0, a.Length); l.Add((byte)(c >> 8)); l.Add((byte)c); return l.ToArray();
    }

    private static byte[] Header(int bodySize, string name, int sub, bool gz)
    {
        var n = Encoding.UTF8.GetBytes(name); var ext = new List<byte> { 0xCC, (byte)(n.Length + 1), 0 }; ext.AddRange(n);
        if (gz) { ext.Add(0x51); ext.Add(1); }
        var hs = 7 + ext.Count; var h = new List<byte> { (byte)(bodySize >> 20), (byte)(bodySize >> 12), (byte)(bodySize >> 4), (byte)((bodySize & 15) << 4 | hs >> 9), (byte)(hs >> 1), (byte)((hs & 1) << 7 | 7 << 1), (byte)sub };
        h.AddRange(ext); return h.ToArray();
    }

    private static byte[] Directory(params (int tid, byte[] header)[] entries)
    {
        var e = entries.SelectMany(x => new byte[] { (byte)(x.tid >> 8), (byte)x.tid }.Concat(x.header)).ToArray(); var size = 13 + e.Length;
        var d = new List<byte> { (byte)(size >> 24 & 0x3F), (byte)(size >> 16), (byte)(size >> 8), (byte)size, (byte)(entries.Length >> 8), (byte)entries.Length, 0, 0, 0, 0, 0, 0, 0 };
        d.AddRange(e); return d.ToArray();
    }

    private static List<byte[]> Segments(int type, int tid, byte[] data, int size)
    {
        var l = new List<byte[]>(); for (var s = 0; s * size < data.Length; s++) { var n = Math.Min(size, data.Length - s * size); var seg = new byte[n]; Array.Copy(data, s * size, seg, 0, n); l.Add(Group(type, tid, s, (s + 1) * size >= data.Length, seg)); }
        return l;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Directory_mode_delivers_objects_in_either_order(bool bodiesFirst)
    {
        var si = Tlv(0x03, Tlv(0x28, Tlv(0x29, new byte[] { 0x80, 3, 0, 0, 5 }), Tlv(0x11, Text("Alpha"))));
        var pi = H(SpecPi.Replace("80 06 40E1CE15C224", "80 03 000005").Replace("25 08", "25 05").Replace("24 16", "24 13").Replace("33 24", "30 24").Replace("02 35", "02 32"));
        var dir = Directory((10, Header(si.Length, "SI.EHB", 0, false)), (11, Header(pi.Length, "PI.EHB", 1, false)));
        var groups = new List<byte[]>(); var bodies = Segments(4, 10, si, 20).Concat(Segments(4, 11, pi, 20)).ToList(); var d = Segments(6, 99, dir, 30);
        if (bodiesFirst) { groups.AddRange(bodies); groups.AddRange(d); } else { groups.AddRange(d); groups.AddRange(bodies); }
        var m = new DrmMotAssembler(); var got = new List<DrmMotObject>(); m.ObjectReceived += got.Add; foreach (var g in groups) m.Feed(g);
        Assert.Equal(2, got.Count); Assert.Equal(1, m.Directories);
        Assert.Contains(got, o => o.Name == "SI.EHB" && o.ContentType == 7 && o.ContentSubType == 0 && o.Body.SequenceEqual(si));
        Assert.Contains(got, o => o.Name == "PI.EHB" && o.ContentSubType == 1 && o.Body.SequenceEqual(pi));
        var svc = new DrmEpgService(); foreach (var o in got) svc.Feed(o);
        Assert.Equal("Alpha", svc.ServiceName(5)); Assert.Single(svc.Programmes(5));
        foreach (var g in d) m.Feed(g); Assert.Equal(1, m.Directories);                  // the repeated directory is recognised
    }

    [Fact]
    public void Compressed_directory_and_compressed_body_pass_through()
    {
        var body = Encoding.ASCII.GetBytes("hello hello hello hello");
        var dir = Directory((20, Header(body.Length, "F.TXT", 0, true)));
        using var ms = new MemoryStream(); using (var gz = new GZipStream(ms, CompressionLevel.Optimal, true)) gz.Write(dir, 0, dir.Length);
        var comp = ms.ToArray(); var ent = new List<byte> { 0x80, 0, 0, (byte)(9 + comp.Length), 1, 0, 0, 0, 0 }; ent.AddRange(comp);
        var m = new DrmMotAssembler(); var got = new List<DrmMotObject>(); m.ObjectReceived += got.Add;
        foreach (var g in Segments(7, 5, ent.ToArray(), 16)) m.Feed(g);
        foreach (var g in Segments(4, 20, body, 16)) m.Feed(g);
        var o = Assert.Single(got); Assert.Equal("F.TXT", o.Name); Assert.Equal(body, o.Body); Assert.Equal(1, o.Params[0x11][0]);
    }

    [Fact]
    public void Garbage_is_rejected_without_exceptions()
    {
        var svc = new DrmEpgService(); var rnd = new Random(5);
        for (var i = 0; i < 300; i++) { var b = new byte[rnd.Next(1, 90)]; rnd.NextBytes(b); if (i % 2 == 0) b[0] = (byte)(i % 4 == 0 ? 2 : 3); svc.Feed(Obj(rnd.Next(0, 3), b)); }
        svc.Feed(Obj(1, Array.Empty<byte>()));
    }
}
