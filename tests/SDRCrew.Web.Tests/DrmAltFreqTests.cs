using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Drm;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DrmAltFreqTests
{
    private static byte[] Block(int afs, Action<List<byte>, Action<int, int>> body)
    {
        var bits = new List<byte>();
        void Put(int v, int n) { for (var i = n - 1; i >= 0; i--) bits.Add((byte)(v >> i & 1)); }
        Put(afs, 4); body(bits, Put);
        var buf = new byte[4].Concat(bits).ToArray(); var crc = DrmCoding.Crc(buf, buf.Length, 16); Put((int)crc, 16);
        return bits.ToArray();
    }

    [Fact]
    public void Alternative_frequencies_entity_type_3_with_service_restriction()
    {
        // length 5 = restriction byte + two 16-bit frequencies; flags nibble: synchronous, base layer, restricted, no region
        var b = Block(2, (bits, put) => { put(5, 7); put(0, 1); put(3, 4); put(0b1010, 4); put(0b0101, 4); put(0, 4); put(6140, 16); put(9760, 16); });
        Assert.True(DrmSdc.Check(b, out var info));
        Assert.Equal(new[] { 6140, 9760 }, info!.AltFreqs.Select(a => a.Khz).ToArray());
        Assert.All(info.AltFreqs, a => { Assert.True(a.Synchronous); Assert.True(a.Restricted); Assert.False(a.Regional); });
    }

    [Fact]
    public void Alternative_frequencies_without_restrictions_and_with_region_byte()
    {
        // region 1, schedule 2, one frequency -> length 3
        var b = Block(0,(bits, put) => { put(3, 7); put(0, 1); put(3, 4); put(0b0001, 4); put(0x12, 8); put(13690, 16); });
        Assert.True(DrmSdc.Check(b, out var info));
        var a = Assert.Single(info!.AltFreqs); Assert.Equal(13690, a.Khz); Assert.True(a.Regional); Assert.False(a.Restricted); Assert.False(a.Synchronous);
        Assert.Equal(1, a.Region); Assert.Equal(2, a.Schedule);
    }

    [Fact]
    public void Mode_E_frequency_uses_the_ten_kilohertz_multiplier()
    {
        var c = Block(0, (bits, put) => { put(2, 7); put(0, 1); put(3, 4); put(0b1000, 4); put(1 << 15 | 9850, 16); });
        Assert.True(DrmSdc.Check(c, out var info));
        Assert.Equal(98500, Assert.Single(info!.AltFreqs).Khz);
    }

    [Fact]
    public void Schedule_entity_type_4()
    {
        // schedule 3, Monday..Friday (msb = Monday), 06:30 UTC, 90 minutes
        var b = Block(0, (bits, put) => { put(4, 7); put(0, 1); put(4, 4); put(3, 4); put(0b1111100, 7); put(6 * 60 + 30, 11); put(90, 14); });
        Assert.True(DrmSdc.Check(b, out var info));
        var s = Assert.Single(info!.Schedules); Assert.Equal(3, s.Id); Assert.Equal("Lun,Mar,Mer,Gio,Ven", s.Days); Assert.Equal(390, s.StartMinute); Assert.Equal(90, s.DurationMinutes);
    }

    [Fact]
    public void Region_entities_type_7_and_13()
    {
        // region 5: south-west corner 45N 7E (Italy-ish), 4 deg north, 6 deg east, CIRAF zones 28 and 37; negative latitude/longitude checked in the second entity
        var b = Block(0, (bits, put) => { put(6, 7); put(0, 1); put(7, 4); put(5, 4); put(45, 8); put(7, 9); put(4, 7); put(6, 8); put(28, 8); put(37, 8); });
        Assert.True(DrmSdc.Check(b, out var info));
        var g = Assert.Single(info!.Regions); Assert.Equal(5, g.Id); Assert.Equal(45, g.South); Assert.Equal(7, g.West); Assert.Equal(4, g.NorthExtent); Assert.Equal(6, g.EastExtent); Assert.Equal("28,37", g.CirafZones);
        var n = Block(0, (bits, put) => { put(4, 7); put(0, 1); put(7, 4); put(2, 4); put(0x100 - 34, 8); put(0x200 - 58, 9); put(10, 7); put(20, 8); });
        Assert.True(DrmSdc.Check(n, out var info2));
        var h = Assert.Single(info2!.Regions); Assert.Equal(-34, h.South); Assert.Equal(-58, h.West);
        // type 13: one 1/16 degree square, 45.5N 7.25E, extents 8/16 and 16/16 degrees
        var f = Block(0, (bits, put) => { put(6, 7); put(0, 1); put(13, 4); put(9, 4); put(0, 1); put((int)(45.5 * 16), 12); put((int)(7.25 * 16), 13); put(8, 11); put(16, 11); });
        Assert.True(DrmSdc.Check(f, out var info3));
        var q = Assert.Single(info3!.Regions); Assert.Equal(9, q.Id); Assert.Equal(45.5, q.South); Assert.Equal(7.25, q.West); Assert.Equal(0.5, q.NorthExtent); Assert.Equal(1.0, q.EastExtent);
    }

    [Fact]
    public void Announcement_support_type_6()
    {
        // services 0 and 1 (mask 0011), carried in the multiplex by service 2, supports Travel+Warning, currently Warning active
        var b = Block(0, (bits, put) => { put(3, 7); put(0, 1); put(6, 4); put(0b0011, 4); put(0, 1); put(2, 2); put(0, 1); put(0b1001, 10); put(0b1000, 10); });
        Assert.True(DrmSdc.Check(b, out var info));
        var a = Assert.Single(info!.Announcements); Assert.Equal(3, a.ShortIdMask); Assert.False(a.Elsewhere); Assert.Equal(2, a.Ref); Assert.Equal("Travel, Warning/Alarm", a.SupportedText); Assert.Equal("Warning/Alarm", a.ActiveText);
    }

    [Fact]
    public void Other_services_type_11_FM_and_DRM()
    {
        // FM-RDS (system 3) with ECC+PI 0xE0 0x5201, region 1 / schedule 2, same service, two frequencies 100.0 and 98.5 MHz (codes 125 and 110); short id 1
        var b = Block(0, (bits, put) => { put(1 + 1 + 3 + 2, 7); put(0, 1); put(11, 4); put(0, 1); put(1, 2); put(1, 1); put(1, 1); put(0, 2); put(3, 5); put(0x12, 8); put(0xE05201, 24); put(125, 8); put(110, 8); });
        Assert.True(DrmSdc.Check(b, out var info));
        var o = Assert.Single(info!.OtherServices); Assert.False(o.ForAnnouncement); Assert.Equal(1, o.Ref); Assert.True(o.SameService); Assert.Equal("FM", o.System); Assert.Equal(0xE05201L, o.OtherId); Assert.Equal(1, o.Region); Assert.Equal(2, o.Schedule); Assert.Equal("100.0 MHz, 98.5 MHz", o.Frequencies);
        // DRM service 0x123456 for announcement id 2, frequencies 6140 kHz and mode-E 98.5 MHz (multiplier set)
        var c = Block(0, (bits, put) => { put(1 + 3 + 4, 7); put(0, 1); put(11, 4); put(1, 1); put(2, 2); put(0, 1); put(0, 1); put(0, 2); put(0, 5); put(0x123456, 24); put(6140, 16); put(1 << 15 | 9850, 16); });
        Assert.True(DrmSdc.Check(c, out var info2));
        var d = Assert.Single(info2!.OtherServices); Assert.True(d.ForAnnouncement); Assert.Equal(2, d.Ref); Assert.Equal("DRM", d.System); Assert.Equal(0x123456L, d.OtherId); Assert.Equal("6140 kHz, 98500 kHz", d.Frequencies);
    }

    [Fact]
    public void Service_linking_type_15()
    {
        // hard active international link, LSN 0xABC, list of two DRM service ids; the 4-bit extension type sits in the nibble outside the body length
        var b = Block(0, (bits, put) => { put(2 + 1 + 6, 7); put(0, 1); put(15, 4); put(0, 4); put(1, 1); put(1, 1); put(1, 1); put(1, 1); put(0xABC, 12); put(0, 1); put(3, 2); put(0, 1); put(2, 4); put(0xE1C238, 24); put(0xF0C000, 24); });
        Assert.True(DrmSdc.Check(b, out var info));
        var k = Assert.Single(info!.ServiceLinks); Assert.Equal(0xABC, k.Lsn); Assert.True(k.Active); Assert.True(k.Hard); Assert.True(k.International); Assert.Equal("DRM/AMSS", k.Kind); Assert.Equal("E1C238,F0C000", k.Ids);
    }
}
