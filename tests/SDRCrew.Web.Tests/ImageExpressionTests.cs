using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class ImageExpressionTests
{
    private static float One(string expr, params (string, float)[] vars)
    {
        var d = new Dictionary<string, float[]>(); foreach (var (k, v) in vars) d[k] = new[] { v };
        return ImageExpression.Parse(expr).Evaluate(d, 1)[0];
    }

    [Theory]
    [InlineData("1 + 2 * 3", 7f)]
    [InlineData("(1 + 2) * 3", 9f)]
    [InlineData("2 ^ 3 ^ 2", 512f)]          // right associative
    [InlineData("-2 ^ 2", -4f)]              // unary minus binds looser than ^
    [InlineData("10 - 4 - 3", 3f)]
    [InlineData("8 / 4 / 2", 1f)]
    [InlineData("min(3, 5) + max(3, 5)", 8f)]
    [InlineData("clamp(7, 0, 1)", 1f)]
    [InlineData("abs(-3.5)", 3.5f)]
    [InlineData("sqrt(16) + sq(3)", 13f)]
    [InlineData("inv(0.25)", 0.75f)]
    [InlineData("if(1, 4, 9) + if(-1, 4, 9)", 13f)]
    [InlineData("gamma(0.25, 2)", 0.5f)]
    [InlineData("1 / 0", 0f)]                // division by zero gives 0, not infinity
    public void Evaluates_like_arithmetic(string expr, float expected) => Assert.Equal(expected, One(expr), 4);

    [Fact]
    public void Variables_are_read_by_name_and_listed()
    {
        var e = ImageExpression.Parse("(ch2 - ch1) / (ch2 + ch1)");
        Assert.Equal(new[] { "ch1", "ch2" }, e.Variables.OrderBy(x => x).ToArray());
        Assert.Equal(1f / 3f, One("(ch2 - ch1) / (ch2 + ch1)", ("ch1", 0.2f), ("ch2", 0.4f)), 5);
    }

    [Theory]
    [InlineData("1 +")]
    [InlineData("(1 + 2")]
    [InlineData("foo(1)")]
    [InlineData("min(1)")]
    [InlineData("1 2")]
    [InlineData("")]
    public void Bad_expressions_are_refused(string expr) => Assert.Throws<FormatException>(() => ImageExpression.Parse(expr));

    [Fact]
    public void Works_over_whole_pictures()
    {
        var a = Enumerable.Range(0, 1000).Select(i => i / 1000f).ToArray(); var b = a.Select(x => 1 - x).ToArray();
        var r = ImageExpression.Parse("ch1 * ch2 + 0.5").Evaluate(new Dictionary<string, float[]> { ["ch1"] = a, ["ch2"] = b }, 1000);
        for (var i = 0; i < 1000; i += 97) Assert.Equal(a[i] * b[i] + 0.5f, r[i], 5);
    }

    [Fact]
    public void Composite_221_puts_the_channels_where_the_name_says()
    {
        var w = 16; var h = 8; var ch1 = new byte[w * h]; var ch2 = new byte[w * h]; for (var i = 0; i < ch1.Length; i++) { ch1[i] = (byte)(i % 100); ch2[i] = (byte)(100 + i % 100); }
        var p = new ColorComposites.Preset("221", "221", "ch2", "ch2", "ch1", Stretch: false);
        var rgb = ColorComposites.Build(p, new Dictionary<string, byte[]> { ["ch1"] = ch1, ["ch2"] = ch2 }, w, h)!;
        for (var i = 0; i < ch1.Length; i += 13) { Assert.Equal(ch2[i], rgb[i * 3]); Assert.Equal(ch2[i], rgb[i * 3 + 1]); Assert.Equal(ch1[i], rgb[i * 3 + 2]); }
    }

    [Fact]
    public void Composite_needs_all_its_channels_and_stretch_fills_the_range()
    {
        var w = 8; var h = 8; var c = Enumerable.Range(0, w * h).Select(i => (byte)(100 + i / 8)).ToArray();
        Assert.Null(ColorComposites.Build(new ColorComposites.Preset("x", "x", "ch1", "ch2", "ch3"), new Dictionary<string, byte[]> { ["ch1"] = c }, w, h));
        var rgb = ColorComposites.Build(new ColorComposites.Preset("g", "g", "ch1", "ch1", "ch1"), new Dictionary<string, byte[]> { ["ch1"] = c }, w, h)!;
        Assert.True(rgb.Min() < 10); Assert.True(rgb.Max() > 245);
    }

    [Fact]
    public void Every_built_in_preset_parses()
    {
        foreach (var p in ColorComposites.MsuMr) foreach (var s in new[] { p.Red, p.Green, p.Blue }) ImageExpression.Parse(s);
    }

    [Fact]
    public void Comparisons_and_the_question_mark_choose_per_pixel()
    {
        Assert.Equal(2f, One("ch1 < 0.5 ? 2 : 3", ("ch1", 0.2f)));
        Assert.Equal(3f, One("ch1 < 0.5 ? 2 : 3", ("ch1", 0.7f)));
        Assert.Equal(1f, One("ch1 >= 0.5 ? 1 : 0", ("ch1", 0.5f)));
        Assert.Equal(5f, One("ch1 > ch2 ? ch1 : ch2", ("ch1", 5f), ("ch2", 4f)));
        Assert.Equal(7f, One("1 > 2 ? 4 : 1 < 2 ? 7 : 9"));      // nested, right to left
    }

    [Fact]
    public void Every_composite_taken_from_SatDump_parses_and_builds()
    {
        var all = SatDumpComposites.Virr.Concat(SatDumpComposites.Avhrr3).Concat(SatDumpComposites.MsuMr).ToList();
        Assert.NotEmpty(all);
        var chans = new Dictionary<string, byte[]>(); var rnd = new Random(1);
        foreach (var name in new[] { "ch1", "ch2", "ch3", "ch3b", "ch4", "ch5", "ch6", "ch7", "ch8", "ch9", "ch10" }) { var a = new byte[64 * 64]; rnd.NextBytes(a); chans[name] = a; }
        foreach (var p in all)
        {
            foreach (var s in new[] { p.Red, p.Green, p.Blue }) ImageExpression.Parse(s);
            Assert.NotNull(ColorComposites.Build(p, chans, 64, 64));
        }
    }
}
