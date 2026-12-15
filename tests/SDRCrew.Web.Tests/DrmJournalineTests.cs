using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using SDRCrew.Web.Services.Drm;
using Xunit;

namespace SDRCrew.Web.Tests;

/// <summary>Journaline (ETSI TS 102 979): objects built by hand and the ones received on the real recordings.</summary>
public class DrmJournalineTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public DrmJournalineTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static byte[] Group(int type, byte[] field)
    {
        var g = new byte[field.Length + 4]; g[0] = (byte)(0x40 | type); g[1] = 0x30; Array.Copy(field, 0, g, 2, field.Length);
        var c = DrmCrc16.Compute(g, 0, g.Length - 2); g[^2] = (byte)(c >> 8); g[^1] = (byte)c; return g;
    }

    private static byte[] Obj(int id, JmlType type, int rev, byte[] content, bool compress = false)
    {
        var l = new System.Collections.Generic.List<byte> { (byte)(id >> 8), (byte)id, (byte)((int)type << 5 | 0x10 | (compress ? 8 : 0) | rev) };
        if (compress) { l.Add(8); using var ms = new MemoryStream(); using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, true)) ds.Write(content); l.AddRange(ms.ToArray()); } else l.AddRange(content);
        return l.ToArray();
    }

    private static byte[] Text(params object[] parts)
    {
        var l = new System.Collections.Generic.List<byte>();
        foreach (var p in parts) { if (p is string s) l.AddRange(Encoding.UTF8.GetBytes(s)); else if (p is int i) l.Add((byte)i); else if (p is byte[] b) l.AddRange(b); }
        return l.ToArray();
    }

    [Fact]
    public void Menu_with_links_and_a_skipped_data_section()
    {
        var content = Text(1, 0x1A, 3, new byte[] { 0xA0, (byte)'e', (byte)'n', (byte)'g' }, "Main menu", 2, new byte[] { 0x07, 0xD0 }, "Sport ", 0x12, "news", 0x13, 2, new byte[] { 0x00, 0x05 }, "Wëather", 0);
        var svc = new DrmJournalineService(); svc.Feed(Group(0, Obj(0, JmlType.Menu, 3, content)));
        var o = svc.Get(0)!; Assert.Equal(JmlType.Menu, o.Type); Assert.Equal(3, o.Revision); Assert.True(o.Static);
        Assert.Equal("Main menu", o.Title); Assert.Equal(2, o.Links.Count); Assert.Equal((0x07D0, "Sport news"), o.Links[0]); Assert.Equal((5, "Wëather"), o.Links[1]);
    }

    [Fact]
    public void Compressed_text_message_and_list_with_columns()
    {
        var body = string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 20));
        var svc = new DrmJournalineService();
        svc.Feed(Group(0, Obj(0x0102, JmlType.PlainText, 1, Text(1, "Headline", 3, "Intro", 0x14, body, 0), true)));
        svc.Feed(Group(0, Obj(0x0103, JmlType.List, 0, Text(1, "Scores", 4, "Dortmund", 5, "Nürnberg", 5, "4:1", 4, "Hertha", 5, "Bayern", 5, "3:6", 0))));
        var m = svc.Get(0x0102)!; Assert.True(m.Compressed); Assert.Equal("Headline", m.Title); Assert.StartsWith("Intro\n" + "The quick", m.Body); Assert.Equal(1, m.Revision);
        var l = svc.Get(0x0103)!; Assert.Equal(2, l.Rows.Count); Assert.Equal(new[] { "Dortmund", "Nürnberg", "4:1" }, l.Rows[0]); Assert.Equal(new[] { "Hertha", "Bayern", "3:6" }, l.Rows[1]);
    }

    [Fact]
    public void Updates_are_signalled_only_when_the_revision_changes_and_damaged_groups_are_refused()
    {
        var svc = new DrmJournalineService(); var n = 0; svc.ObjectUpdated += _ => n++;
        var g1 = Group(0, Obj(7, JmlType.TitleOnly, 0, Text(1, "Rates up", 0))); svc.Feed(g1); svc.Feed(g1); Assert.Equal(1, n);
        svc.Feed(Group(0, Obj(7, JmlType.TitleOnly, 1, Text(1, "Rates down", 0)))); Assert.Equal(2, n); Assert.Equal("Rates down", svc.Get(7)!.Title);
        var bad = (byte[])g1.Clone(); bad[5] ^= 0x40; svc.Feed(bad); Assert.Equal(1, svc.BadGroups);
        svc.Feed(Group(5, Obj(8, JmlType.TitleOnly, 0, Text(1, "x", 0)))); Assert.Equal(2, n);       // unknown group type: nothing stored
        Assert.False(svc.Has(8));
        var seg = Group(0, Obj(9, JmlType.TitleOnly, 0, Text(1, "y", 0))); seg[0] |= 0x20; var c = DrmCrc16.Compute(seg, 0, seg.Length - 2); seg[^2] = (byte)(c >> 8); seg[^1] = (byte)c;
        svc.Feed(seg); Assert.False(svc.Has(9));                                                                          // segmented groups are not allowed for Journaline
    }

    [Fact]
    public void Toc_block_is_parsed()
    {
        var toc = new byte[] { 0x54, 0x65, 9, 1, 0, 0, 0, 0x5E, 0, 0, 3, 0, 0, 0x04, 0xC2, 0x5B, 0x04, 0xC3, 0x5B, 0x04, 0xC4, 0x5D };
        var svc = new DrmJournalineService(); svc.Feed(Group(6, toc)); Assert.Equal(94, svc.TocObjectCount);
        var t = DrmJournalineParser.ParseToc(toc)!; Assert.Equal(3, t.Entities.Count); Assert.Equal((0x04C4, 0x5D), t.Entities[2]); Assert.Equal(9, t.BlockCount);
    }

    // ---------------------------------------------------------------------------------------------- real recordings
    private DrmJournalineService? Receive(string name, out DrmAudioPipeline? pipe)
    {
        pipe = null; var dir = DrmAacDecoderTests.Samples(); if (dir == null) return null;
        var path = Directory.GetFiles(dir, name, SearchOption.AllDirectories).FirstOrDefault(); if (path == null) return null;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); pipe = new DrmAudioPipeline(rx);
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        return pipe.Journaline;
    }

    [Fact]
    public void BBC_recording_gives_the_root_menu()
    {
        var svc = Receive("BBCWorldService3955kHz_IQ.wav", out _); if (svc == null) return;
        var root = svc.Get(0); Assert.NotNull(root); Assert.Equal(JmlType.Menu, root!.Type); Assert.Contains("Journaline", root.Title); Assert.NotEmpty(root.Links);
        _out.WriteLine(root.ToText()); foreach (var o in svc.Snapshot().Where(o => o.Id != 0).Take(6)) _out.WriteLine(o.ToText());
        _out.WriteLine($"{svc.Count} objects, {svc.Groups} groups, {svc.BadGroups} bad, TOC says {svc.TocObjectCount}");
    }

    [Fact]
    public void FMGold_recording_gives_compressed_news_objects()
    {
        var svc = Receive("FMGold_DRM_iq.wav", out _); if (svc == null) return;
        var all = svc.Snapshot(); _out.WriteLine($"{all.Count} objects ({all.Count(o => o.Compressed)} compressed), {svc.Groups} groups, {svc.BadGroups} bad, TOC says {svc.TocObjectCount}");
        foreach (var o in all.Take(8)) _out.WriteLine(o.ToText() + "\n----");
        Assert.True(all.Count >= 3); Assert.Contains(all, o => o.Compressed && o.Title.Length > 0);
        Assert.All(all, o => Assert.DoesNotContain('�', o.Title));
    }
}
