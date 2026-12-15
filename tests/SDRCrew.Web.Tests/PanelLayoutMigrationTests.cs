using System.Collections.Generic;
using SDRCrew.Desktop.Infrastructure;
using Xunit;

namespace SDRCrew.Web.Tests;

public class PanelLayoutMigrationTests
{
    [Fact]
    public void Dv_old_profile_keeps_each_card_its_own_open_or_closed_state()
    {
        // old Dv order: 0 receiver, 1 repeater, 2 frequency, 3 audio (then the rest). The user had: receiver open, repeater closed, frequency open, audio closed.
        var old = new Dictionary<string, bool> { ["SDRCrew.Desktop.Views.Dv.DvView#0"] = true, ["SDRCrew.Desktop.Views.Dv.DvView#1"] = false, ["SDRCrew.Desktop.Views.Dv.DvView#2"] = true, ["SDRCrew.Desktop.Views.Dv.DvView#3"] = false, ["SDRCrew.Desktop.Views.Dv.DvView#4"] = true };
        var n = PanelLayoutMigration.RemapAudioCardOrder(old);
        // new order: 0 receiver, 1 audio, 2 repeater, 3 frequency, 4 the rest
        Assert.True(n["SDRCrew.Desktop.Views.Dv.DvView#0"]); Assert.False(n["SDRCrew.Desktop.Views.Dv.DvView#1"]); Assert.False(n["SDRCrew.Desktop.Views.Dv.DvView#2"]);
        Assert.True(n["SDRCrew.Desktop.Views.Dv.DvView#3"]); Assert.True(n["SDRCrew.Desktop.Views.Dv.DvView#4"]);
    }

    [Fact]
    public void Radio_swap_and_other_views_are_left_alone()
    {
        var old = new Dictionary<string, bool> { ["SDRCrew.Desktop.Views.Radio.RadioView#1"] = true, ["SDRCrew.Desktop.Views.Radio.RadioView#2"] = false, ["SDRCrew.Desktop.Views.Dab.DabView#2"] = true, ["Weird"] = true, ["@x"] = true };
        var n = PanelLayoutMigration.RemapAudioCardOrder(old);
        Assert.False(n["SDRCrew.Desktop.Views.Radio.RadioView#1"]);   // the audio card (was #2, closed) is now #1
        Assert.True(n["SDRCrew.Desktop.Views.Radio.RadioView#2"]);    // the VFO card (was #1, open) is now #2
        Assert.True(n["SDRCrew.Desktop.Views.Dab.DabView#2"]); Assert.True(n["Weird"]); Assert.True(n["@x"]);
        Assert.Equal(5, n.Count);
    }

    [Fact]
    public void Remapping_is_a_permutation_for_every_moved_view()
    {
        foreach (var view in new[] { "Radio.RadioView", "Spectrum.SpectrumView", "Dv.DvView", "Scanner.ScannerView", "Shortwave.ShortwaveView", "Tetra.TetraView" })
        {
            var old = new Dictionary<string, bool>(); for (var i = 0; i < 8; i++) old[$"SDRCrew.Desktop.Views.{view}#{i}"] = i % 2 == 0;
            var n = PanelLayoutMigration.RemapAudioCardOrder(old);
            Assert.Equal(8, n.Count);                                   // no key lost or merged
            Assert.Equal(old[$"SDRCrew.Desktop.Views.{view}#0"], n[$"SDRCrew.Desktop.Views.{view}#0"]); Assert.Equal(old[$"SDRCrew.Desktop.Views.{view}#7"], n[$"SDRCrew.Desktop.Views.{view}#7"]);
        }
    }

    [Fact]
    public void Passband_cards_on_top_shift_old_states_and_start_open()
    {
        var sp = "SDRCrew.Desktop.Views.Spectrum.SpectrumView#"; var sw = "SDRCrew.Desktop.Views.Shortwave.ShortwaveView#";
        var old = new Dictionary<string, bool> { [sp + "0"] = false, [sp + "1"] = true, [sw + "0"] = true, [sw + "1"] = false, ["SDRCrew.Desktop.Views.Dv.DvView#0"] = false };
        var n = PanelLayoutMigration.RemapPassbandCards(old);
        Assert.True(n[sp + "0"]); Assert.False(n[sp + "1"]); Assert.True(n[sp + "2"]);
        Assert.True(n[sw + "0"]); Assert.True(n[sw + "1"]); Assert.True(n[sw + "2"]); Assert.False(n[sw + "3"]);
        Assert.False(n["SDRCrew.Desktop.Views.Dv.DvView#0"]);
    }
}
