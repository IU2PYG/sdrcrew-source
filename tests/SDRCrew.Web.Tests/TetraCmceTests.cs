using System.Collections.Generic;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Tetra.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class TetraCmceTests
{
    private sealed class W
    {
        public readonly List<byte> B = new();
        public W Put(long v, int n) { for (var i = n - 1; i >= 0; i--) B.Add((byte)((v >> i) & 1)); return this; }
    }

    // D-SETUP built field by field as the PDU description lists it
    private static byte[] Setup(int comm, long? calling, bool enc = false)
    {
        var w = new W().Put(7, 5).Put(1234, 14).Put(5, 4).Put(0, 1).Put(0, 1)
            .Put(0, 3).Put(enc ? 1 : 0, 1).Put(comm, 2).Put(0, 2).Put(0, 2).Put(0, 1).Put(3, 4);
        if (calling == null) w.Put(0, 1);
        else w.Put(1, 1).Put(0, 1).Put(0, 1).Put(1, 1).Put(1, 2).Put(calling.Value, 24);
        return w.B.ToArray();
    }

    [Fact]
    public void Group_setup_gives_the_calling_radio_and_the_group()
    {
        var e = TetraCmce.Parse(Setup(1, 100702), 100601, false)!;
        Assert.Equal(new TetraCallEvent("setup", 1234, 100702, 100601, true, 1, false), e);
    }

    [Fact]
    public void Individual_setup_is_not_a_group_and_a_missing_calling_party_reads_zero()
    {
        var e = TetraCmce.Parse(Setup(0, null), 5000, false)!;
        Assert.False(e.Group); Assert.Equal(0, e.CallingSsi); Assert.Equal(5000, e.AddressedSsi);
    }

    [Fact]
    public void Encrypted_or_cut_short_pdus_are_ignored()
    {
        Assert.Null(TetraCmce.Parse(Setup(1, 1), 2, true));
        Assert.Null(TetraCmce.Parse(new W().Put(7, 5).Put(3, 14).B.ToArray(), 2, false));
    }

    [Fact]
    public void Call_names_say_what_the_address_is()
    {
        var t = new System.DateTime(2026, 11, 29, 14, 15, 0);
        Assert.Equal("TETRA_MCC222_MNC1_GSSI100601_ISSI100702_20261129_141500", CallLog.TetraCallBase(t, 222, 1, 100601, 100702, 1));
        Assert.Equal("TETRA_MCC222_MNC1_ISSI5000_ISSI6000_20261129_141500", CallLog.TetraCallBase(t, 222, 1, 5000, 6000, 2));
        Assert.Equal("TETRA_TO100601_ISSI100702_20261129_141500", CallLog.TetraCallBase(t, 0, 0, 100601, 100702, 0));
    }
}
