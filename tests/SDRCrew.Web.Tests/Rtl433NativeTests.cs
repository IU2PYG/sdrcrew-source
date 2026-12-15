using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Rtl433Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// The native rtl_433 port is checked against the recordings of rtl_433_tests (research_notes/samples/rtl433, not part of the repository): the tests do nothing when they are absent.
public class Rtl433NativeTests
{
    private static string? Root()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        {
            var p = Path.Combine(dir, "research_notes", "samples", "rtl433", "tests");
            if (Directory.Exists(p)) return p;
        }
        return null;
    }

    [Theory]
    [InlineData("nexus/01/gfile001.cu8", "Nexus-TH")]
    [InlineData("prologue/01/gfile001.cu8", "Prologue-TH")]
    [InlineData("fineoffset/fineoffset_wh2/01/gfile001.cu8", "Fineoffset-WH2")]
    [InlineData("hideki/01/ch1_223_73.cu8", "Hideki-TS04")]
    [InlineData("bresser_5in1/01/g001_868.3M_250k.cu8", "Bresser-5in1")]
    public void Recording_decodes_to_the_expected_model(string file, string model)
    {
        var root = Root(); if (root == null) return;
        var path = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var rate = file.Contains("_250k") ? 250000 : 250000;
        var found = Rtl433Native.Decode(File.ReadAllBytes(path), rate);
        Assert.Contains(found, m => m.Model == model);
    }

    [Fact]
    public void Streaming_in_small_blocks_gives_the_same_messages_as_one_block()
    {
        var root = Root(); if (root == null) return;
        var path = Path.Combine(root, "oregon_scientific", "BTHR918", "BTHR918.cu8"); if (!File.Exists(path)) return;
        var data = File.ReadAllBytes(path);
        var whole = Rtl433Native.Decode(data, 250000).Select(m => string.Join(",", m.Select(kv => kv.Key + "=" + kv.Value))).ToList();
        var st = new Rtl433Stream(250000); var parts = new System.Collections.Generic.List<string>();
        for (var o = 0; o < data.Length; o += 8192) parts.AddRange(st.Feed(data.AsSpan(o, Math.Min(8192, data.Length - o))).Select(m => string.Join(",", m.Select(kv => kv.Key + "=" + kv.Value))));
        parts.AddRange(st.Flush().Select(m => string.Join(",", m.Select(kv => kv.Key + "=" + kv.Value))));
        Assert.NotEmpty(whole);
        Assert.Equal(whole, parts);
    }

    [Fact]
    public void Bit_buffer_extracts_unaligned_bits()
    {
        var bb = new BitBuffer(); foreach (var bit in new[] { 1, 0, 1, 1, 0, 0, 1, 0, 1, 1, 1, 1, 0, 0, 0, 0 }) bb.AddBit(bit);
        var o = bb.Extract(0, 3, 8);
        Assert.Equal(0b10010111, o[0]);     // bits 3..10: 1 0 0 1 0 1 1 1
        Assert.Equal(16, bb.BitsPerRow[0]);
    }
}

public class WorldPortIndexTests
{
    [Fact]
    public void World_port_index_gives_harbour_positions_without_the_unlocode_download()
    {
        SDRCrew.Web.Services.Places.PlaceDb.PathOverride = null;
        var genoa = SDRCrew.Web.Services.Places.PlaceDb.ByCode("ITGOA");
        Assert.NotNull(genoa);
        Assert.True(genoa!.IsPort);
        Assert.InRange(genoa.Lat, 44.3, 44.5); Assert.InRange(genoa.Lon, 8.8, 9.0);
        Assert.True(SDRCrew.Web.Services.Places.PlaceDb.Count > 3000);
    }
}

public class ItalianPortRegisterTests
{
    [Fact]
    public void Ministry_register_gives_surveyed_positions_and_extra_ports()
    {
        SDRCrew.Web.Services.Places.PlaceDb.PathOverride = null;
        var ravenna = SDRCrew.Web.Services.Places.PlaceDb.ByCode("ITRAN");
        Assert.NotNull(ravenna);
        Assert.InRange(ravenna!.Lat, 44.45, 44.46); Assert.InRange(ravenna.Lon, 12.24, 12.26);
        Assert.NotNull(SDRCrew.Web.Services.Places.PlaceDb.ByCode("ITPCN"));       // Porto Conte: only in the register
    }
}

public class OsmHarbourTests
{
    [Fact]
    public void Rounded_town_positions_are_moved_to_the_harbour()
    {
        SDRCrew.Web.Services.Places.PlaceDb.PathOverride = null;
        var riccione = SDRCrew.Web.Services.Places.PlaceDb.ByCode("ITRCE");
        Assert.NotNull(riccione);
        Assert.InRange(riccione!.Lat, 44.0065, 44.0075); Assert.InRange(riccione.Lon, 12.6565, 12.6575);   // the OpenStreetMap harbour, not the town (44.0, 12.65)
    }
}

public class PlaceBoxTests
{
    [Fact]
    public void Ports_in_a_box_are_found()
    {
        SDRCrew.Web.Services.Places.PlaceDb.PathOverride = null;
        var l = SDRCrew.Web.Services.Places.PlaceDb.InBox(43.9, 12.5, 44.1, 12.8, 150);
        Assert.NotEmpty(l);
        Assert.Contains(l, p => p.Code == "ITRCE");
    }
}

public class UserPortPositionTests
{
    [Fact]
    public void A_port_moved_by_the_user_keeps_its_new_position_and_can_be_restored()
    {
        SDRCrew.Web.Services.Places.PlaceDb.PathOverride = null;
        var orig = SDRCrew.Web.Services.Places.PlaceDb.ByCode("ITRCE")!;
        var file = SDRCrew.Web.Services.Places.PlaceDb.UserFilePath; var had = System.IO.File.Exists(file); var backup = had ? System.IO.File.ReadAllText(file) : null;
        try
        {
            SDRCrew.Web.Services.Places.PlaceDb.SetUserPosition("ITRCE", 44.0123, 12.6789);
            var moved = SDRCrew.Web.Services.Places.PlaceDb.ByCode("ITRCE")!;
            Assert.Equal(44.0123, moved.Lat, 4); Assert.Equal(12.6789, moved.Lon, 4);
            Assert.True(SDRCrew.Web.Services.Places.PlaceDb.IsMovedByUser("ITRCE"));
            SDRCrew.Web.Services.Places.PlaceDb.ClearUserPosition("ITRCE");
            var back = SDRCrew.Web.Services.Places.PlaceDb.ByCode("ITRCE")!;
            Assert.Equal(orig.Lat, back.Lat, 5); Assert.False(SDRCrew.Web.Services.Places.PlaceDb.IsMovedByUser("ITRCE"));
        }
        finally { if (had) System.IO.File.WriteAllText(file, backup!); else if (System.IO.File.Exists(file)) System.IO.File.Delete(file); }
    }
}

public class SdrplayAdvisorTests
{
    private static T WithOptions<T>(bool notch, bool dab, bool biasT, int antenna, double ppm, Func<T> body)
    {
        var o = (SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BroadcastNotch, SDRCrew.Web.Services.Sdrplay.SdrplayOptions.DabNotch, SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BiasT, SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Antenna, SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Ppm);
        try
        {
            SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BroadcastNotch = notch; SDRCrew.Web.Services.Sdrplay.SdrplayOptions.DabNotch = dab; SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BiasT = biasT;
            SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Antenna = antenna; SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Ppm = ppm;
            return body();
        }
        finally
        {
            SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BroadcastNotch = o.BroadcastNotch; SDRCrew.Web.Services.Sdrplay.SdrplayOptions.DabNotch = o.DabNotch; SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BiasT = o.BiasT;
            SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Antenna = o.Antenna; SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Ppm = o.Ppm;
        }
    }

    [Fact]
    public void Notch_on_the_wanted_band_is_proposed_off()
    {
        var keys = WithOptions(true, true, false, 0, 0, () => SDRCrew.Web.Services.Sdrplay.SdrplayAdvisor.Evaluate(255, 98_500_000).Select(a => a.Key).ToList());
        Assert.Contains("notch:Fm", keys);
        var dab = WithOptions(false, true, false, 0, 0, () => SDRCrew.Web.Services.Sdrplay.SdrplayAdvisor.Evaluate(255, 225_648_000).Select(a => a.Key).ToList());
        Assert.Contains("dabnotch", dab);
        Assert.DoesNotContain(dab, k => k.StartsWith("notch"));
    }

    [Fact]
    public void Hi_Z_port_above_60_MHz_and_a_stale_ppm_are_found()
    {
        var keys = WithOptions(false, false, false, 2, 77, () => SDRCrew.Web.Services.Sdrplay.SdrplayAdvisor.Evaluate(2, 145_000_000).Select(a => a.Key).ToList());
        Assert.Contains(keys, k => k.StartsWith("hiz:"));
        Assert.Contains("ppm", keys);
    }

    [Fact]
    public void Receivers_with_several_ports_get_the_aerial_question_and_bias_T_is_questioned()
    {
        var items = WithOptions(false, false, true, 0, 0, () => SDRCrew.Web.Services.Sdrplay.SdrplayAdvisor.Evaluate(4, 7_100_000));
        Assert.Contains(items, a => a.IsQuestion && a.Key.StartsWith("ant:"));
        Assert.Contains(items, a => a.IsQuestion && a.Key.StartsWith("biast:"));
        var single = WithOptions(false, false, false, 0, 0, () => SDRCrew.Web.Services.Sdrplay.SdrplayAdvisor.Evaluate(255, 7_100_000));
        Assert.DoesNotContain(single, a => a.Key.StartsWith("ant:"));         // the RSP1A has one port: nothing to ask
    }
}
