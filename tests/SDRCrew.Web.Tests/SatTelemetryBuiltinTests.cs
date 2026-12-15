using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class SatTelemetryBuiltinTests
{
    // Example frame from the SatNOGS decoder test suite for EntrySat (AX.25 UI, PUS service 3/25, SID 6).
    private static readonly byte[] EntrySat =
    {
        0x8c, 0x6c, 0x96, 0xa8, 0x82, 0x40, 0xe0, 0x9e, 0x9c, 0x60, 0x64, 0x8c, 0xa4, 0x61, 0x03, 0xf0, 0x00, 0x00, 0x00, 0x00, 0x08, 0x01, 0xc7, 0x29,
        0x00, 0x12, 0x10, 0x03, 0x19, 0x23, 0xfe, 0xbd, 0xcd, 0x17, 0x06, 0x00, 0xf1, 0x6b, 0x00, 0x00, 0x9e, 0xa0, 0x98, 0x1f, 0xc6, 0xb0, 0x09, 0xbe, 0xfe, 0x23,
    };

    [Fact]
    public void EntrySat_beacon_is_decoded_with_the_published_layout()
    {
        var lines = SatTelemetry.Describe(EntrySat);
        Assert.Contains(lines, l => l.Contains("[EntrySat]"));
        Assert.Contains(lines, l => l.Contains("subservice = 25"));
        Assert.Contains(lines, l => l.Contains("= "+0x23FEBDCD));
        Assert.Contains(lines, l => l.Contains("EPS V") && l.EndsWith("= 241"));
        Assert.Contains(lines, l => l.Contains("T batteria") && l.EndsWith("= 152"));
        Assert.Contains(lines, l => l.EndsWith("= "+0x23FEBE09+" s"));
    }

    [Fact]
    public void A_frame_that_is_not_EntrySat_does_not_match_its_layout()
    {
        var f = (byte[])EntrySat.Clone(); f[27] = 0x77;    // service byte changed
        Assert.DoesNotContain(SatTelemetry.Describe(f), l => l.Contains("[EntrySat]"));
    }

    // Real Geoscan-Edelveis beacon (SatNOGS observation 9056746, 2024-02-18 02:42 UTC), 64 bytes.
    private static readonly byte[] Edelveis = System.Convert.FromHexString(
        "848a82869e9c60a4a66460a640e103f0986ed16562 03f20bd6a249a22a29292b801b15150e7f1df105fe534f204c4f4e472120544858203420414c4c20373321".Replace(" ", ""));

    [Fact]
    public void Edelveis_beacon_values_are_in_believable_ranges()
    {
        var lines = SatTelemetry.Describe(Edelveis);
        Assert.Contains(lines, l => l.Contains("batteria 1") && l.Contains("2.88"));
        Assert.Contains(lines, l => l.Contains("avvii OBC") && l.EndsWith("= 75"));
        Assert.Contains(lines, l => l.Contains("avvii COMM") && l.EndsWith("= 16"));
        Assert.Contains(lines, l => l.Contains("RSSI") && l.Contains("-101"));
        Assert.Contains(lines, l => l.Contains("T X+") && l.Contains("42"));
    }

    // Real UmKA-1 frame (SatNOGS observation 15561806, 2026-12-01 09:56 UTC), 103 bytes.
    private static readonly byte[] Umka = System.Convert.FromHexString(
        "a46688888c4060a4a66860a6406300f046420200010019000302ff5a2215250ebd990e6b8a0e00008025000026004c1f0021de040001002e00390509153f147f010000d200360000002800000000007701640151015e0100200000341f8c0e0000ac0b955afd04");

    // Real FramSat-1 frame (SatNOGS observation 15555529, 2026-12-01 03:19 UTC), first 25 bytes are enough for the header and counters.
    private static readonly byte[] FramSat = System.Convert.FromHexString("8500850000cf4653312e303a01000081009de52010000014f2");

    [Fact]
    public void Umka_beacon_is_decoded()
    {
        var lines = SatTelemetry.Describe(Umka);
        Assert.Contains(lines, l => l.Contains("velocita' rx") && l.Contains("9600"));
        Assert.Contains(lines, l => l.Contains("tensione UHF") && l.Contains("8.0"));
        Assert.Contains(lines, l => l.Contains("batteria tensione") && l.Contains("7.9"));
        Assert.Contains(lines, l => l.Contains("ora UHF") && l.Contains("= " + 0x6B0E99BDu));
    }

    [Fact]
    public void FramSat_beacon_is_decoded()
    {
        var lines = SatTelemetry.Describe(FramSat);
        Assert.Contains(lines, l => l.Contains("[FramSat-1]"));
        Assert.Contains(lines, l => l.Contains("telecomandi") && l.EndsWith("= 129"));
        Assert.Contains(lines, l => l.Contains("batteria") && l.Contains("8.2"));
        Assert.Contains(lines, l => l.Contains("uptime") && l.Contains("5362"));
    }

    // Real Foresail-1p EPS housekeeping frame (SatNOGS observation 15364303, 2026-11-04 21:24 UTC), 143 bytes.
    private static readonly byte[] Foresail = System.Convert.FromHexString(
        "664f48324631530915c9054400fa00f20b340b3400751003036aeba2a3f8c51a000404ff60000003007d000b000600c93dd0311f01f64724003534581f950f6d0e770e5a0e0e0057009c007d008dffb2ff96ff83ff40ffa5fd48ff000000000000000000005a00310000000000000000000000000055002f000000000000000000000000005b008003000064c79349");

    [Fact]
    public void Foresail1p_eps_frame_is_decoded()
    {
        var lines = SatTelemetry.Describe(Foresail);
        Assert.Contains(lines, l => l.Contains("batteria tensione") && l.Contains("8024"));
        Assert.Contains(lines, l => l.Contains("batteria cella bassa") && l.Contains("3989"));
        Assert.Contains(lines, l => l.Contains("uptime PCDU") && l.Contains("1754616"));
        Assert.Contains(lines, l => l.Contains("T batteria") && l.Contains("12.5"));
        Assert.Contains(lines, l => l.Contains("corrente max / peak UHF") && l.Contains("896"));
        Assert.Contains(lines, l => l.Contains("batteria corrente /") && l.Contains("-192"));
    }

    // Real Foresail-1p OBC housekeeping frame (SatNOGS observation 15173209, 2026-10-10 10:08 UTC), 71 bytes.
    private static readonly byte[] ForesailObc = System.Convert.FromHexString(
        "664f483246315309da35054400fa00fa0b340b34002d1003026aca0e7e00000d0000242b43080087000000b9856e550400110070ff020000000000a546a5266a4e6a2eb645ad3b");

    [Fact]
    public void Foresail1p_obc_frame_is_decoded()
    {
        var lines = SatTelemetry.Describe(ForesailObc);
        Assert.Contains(lines, l => l.Contains("uptime OBC") && l.Contains("541483"));
        Assert.Contains(lines, l => l.Contains("T OBC") && l.Contains("1.7"));
    }

    // Real Foresail-1p UHF housekeeping frame (SatNOGS observation 15068466, 2026-09-26 21:47 UTC), 89 bytes.
    private static readonly byte[] ForesailUhf = System.Convert.FromHexString(
        "664f48324631530" + "9aadd054400fa00020b340b34003f1003046ab83d8cd46508007f00000100000000028bc10000130400000b00000006000000954c994c010101fa000000fa00000024001f00e0ff84013c00f4ffa7d0d5b6");

    [Fact]
    public void Foresail1p_uhf_frame_is_decoded()
    {
        var lines = SatTelemetry.Describe(ForesailUhf);
        Assert.Contains(lines, l => l.Contains("uptime radio") && l.Contains("550356"));
        Assert.Contains(lines, l => l.Contains("TX frames") && l.Contains("49547"));
        Assert.Contains(lines, l => l.Contains("RX frames") && l.Contains("1043"));
        Assert.Contains(lines, l => l.Contains("my window") && l.Contains("250"));
        Assert.Contains(lines, l => l.Contains("T MCU radio") && l.Contains("3.6"));
    }

    // Real Foresail-1p ADCS housekeeping frame (SatNOGS observation 15531807, 2026-11-24), 112 bytes.
    private static readonly byte[] ForesailAdcs = System.Convert.FromHexString(
        "664f483246315309edb4054400fa00890b340b3400561003056b0752fc0300e5b96f4795f8624509bf02454b7eaa45b28d89c0c67a8bc03ab89040977e6d13241500080000000000000000000000000000000000000064000900a70a93060004100007000900000000000000db40a164");

    [Fact]
    public void Foresail1p_adcs_frame_is_decoded()
    {
        var lines = SatTelemetry.Describe(ForesailAdcs);
        Assert.Contains(lines, l => l.Contains("MJD") && l.Contains("61369"));
        Assert.Contains(lines, l => l.Contains("determination") && l.EndsWith("= 3"));
        Assert.Contains(lines, l => l.Contains("pitch rate") && l.Contains("21"));
    }

    // Real Lucky-7 frame (SatNOGS observation 10774945, 2024-12-16 15:45 UTC), 35 bytes.
    private static readonly byte[] Lucky7 = System.Convert.FromHexString("8000000078204f4b305341544c55434b593700140002b6322920af40fff30005fff600");

    [Fact]
    public void Lucky7_frame_is_decoded()
    {
        var lines = SatTelemetry.DescribeCsp(Lucky7);
        Assert.Contains(lines, l => l.Contains("[Lucky-7]"));
        Assert.Contains(lines, l => l.Contains("contatore di missione") && l.Contains("30752"));
        Assert.Contains(lines, l => l.Contains("batteria") && l.Contains("3.64"));
        Assert.Contains(lines, l => l.Contains("T MCU") && l.Contains("50"));
        Assert.Contains(lines, l => l.Contains("gyro X") && l.Contains("-13"));
    }

    // Real frames of 2026-12-01 from SatNOGS: FrontierSat (obs 15557097), UWE-4 (obs 15556851), KNACKSAT-2 (obs 15559542).
    private static readonly byte[] FrontierSat = System.Convert.FromHexString("c2a28a00014354533102005962ba04ab4eec01b7852032a20100000101a5000600a80e00000102f9650600040b223b4cff7f1f0ac60e0000a301000015020000210200006c01000076010000c50d0000040201020002000248656c6c6f2066726f6d2043616c67617279546f53706163652046726f6e746965725361740000000000454e4400");
    private static readonly byte[] Uwe4 = System.Convert.FromHexString("888860aaae8a6088a060aaae90e103f02582ab55020101000e2e1f0005af238d966a31a20100f00000031f45a20200027f10450f53e6ff740f3b0000104a0511001717001a1d108b8454");
    private static readonly byte[] Knacksat2 = System.Convert.FromHexString("90a6608296407690a6609640406103f000009201010001000c010300005501016f12033a6f1203ba000000000000000060e5d03e6f12033a6210583e00000000000000000000003e000000009a99f93f000000009a99e13f00000000000000009a999640ec512a401f85984048e19540d7a3054100005801006d01004006420000074200400642000006425c8f054179e9a63d7b9405415839b4bdee7800005e010242434e");

    [Fact]
    public void FrontierSat_beacon_is_decoded()
    {
        var lines = SatTelemetry.Describe(FrontierSat);
        Assert.Contains(lines, l => l.Contains("[FrontierSat]"));
        Assert.Contains(lines, l => l.Contains("contatore beacon") && l.EndsWith("= 3752"));
        Assert.Contains(lines, l => l.Contains("batteria") && l.Contains("15.138"));
        Assert.Contains(lines, l => l.Contains("T OBC") && l.Contains("35.25"));
    }

    [Fact]
    public void Uwe4_housekeeping_is_decoded()
    {
        var lines = SatTelemetry.Describe(Uwe4);
        Assert.Contains(lines, l => l.Contains("uptime") && l.Contains("172613"));
        Assert.Contains(lines, l => l.Contains("tensione A") && l.Contains("3.956"));
        Assert.Contains(lines, l => l.Contains("frequenza") && l.Contains("435600"));
    }

    [Fact]
    public void Knacksat2_beacon_is_decoded()
    {
        var lines = SatTelemetry.Describe(Knacksat2);
        Assert.Contains(lines, l => l.Contains("contatore riscaldatore") && l.EndsWith("= 365"));
        Assert.Contains(lines, l => l.Contains("tensione uscita") && l.Contains("8.34"));
        Assert.Contains(lines, l => l.Contains("T batteria 2") && l.Contains("33.75"));
    }

    // Real frames from SatNOGS: ERMINAZ-2 (obs 15563670), CatSat (obs 15538596), Spirone (obs 15563683), Sharjahsat-1 (obs 15552254).
    private static readonly byte[] Erminaz2 = System.Convert.FromHexString("06630d0b1800012cc0000077ffd00e890e700316fdd00e881000a00ec41dffce0e8916050a044d045e621003380fa9fd93000fe0ff16780202000000f2f24800000000140000000501f42000010004000104020011000000000000000000000000000000000000000000000000000d0c000b000000087e000047000000090000000004e9");
    private static readonly byte[] CatSat = System.Convert.FromHexString("83e78001010102029a76ee6b0b1fa6000101c615cd6b0b1fa5aa6b6b0b1fa600013e7f001b0000484df2076b0b1fa6000501d800010005fccbfbc36b0b1fa6000800009610033e50fdbf4f056b0b1fa60009004a000a000400210005000600110052000369ad77497db30d68");
    private static readonly byte[] Spirone = System.Convert.FromHexString("6c96608cb000606c96608cb0006103f042a2a2005350493e021a0b1c0b101c00000000000000000000000000bf800000000000000000000003202d009603003f008a000400000000000001540152015b0076006c00203f800000000000000000000000000000000000000000000000000000000000000000000000000000435005a0c24eb40bc0715194000100003aac00000000001616121412130e0e16150f3800107a026f085768a63c524f4e4500");
    private static readonly byte[] Sharjahsat1 = System.Convert.FromHexString("826c64aa9ea6e0826c60aa9ea66103f04553455250f600000000ff1f2f0d02ed56010026d2fc6bad05d805a005470811024c08370d1d00090047082d0d2236020130112680030f7b03150006035d0302000300f90273027202730273030700060348005c030a0011001800fb0200030200820355abe279ccffff1100fdffffff00000000000000000000000000000000000000000000000006060c003f030000e90400000000000000000000000000000000030002000300020002000200010002000200030003000300010002000200010002000200030003000300010002000200020002000200060202020702fa01000006029b029e029b02f603f503f1039c029e029e029f029f029d0278030200");

    [Fact]
    public void Erminaz2_basic_telemetry_is_decoded()
    {
        var lines = SatTelemetry.Describe(Erminaz2);
        Assert.Contains(lines, l => l.Contains("[ERMINAZ-2]"));
        Assert.Contains(lines, l => l.Contains("tensione batteria") && l.Contains("3.721"));
        Assert.Contains(lines, l => l.Contains("carica batteria") && l.EndsWith("= 98 %"));
        Assert.Contains(lines, l => l.Contains("uptime") && l.Contains("62194"));
    }

    // Real GRBBeta PSU frames from SatNOGS (obs 15624182 in sun, obs 15607847 in eclipse).
    private static readonly byte[] GrbBetaSun = System.Convert.FromHexString("859d490000000000c89905017710860403000000000106a8350004000000f1228123772190046d01cc01ed1353068407077e01c3006700480027001800790000007941aa03e9015e8e2a90bf5b26d7");
    private static readonly byte[] GrbBetaEclipse = System.Convert.FromHexString("859d4900000000008531050134a8850403000000000108a335000400000000000000fc03000000001400000000000900077e01ce00640042001f001c0081000000be400700bc0133912a932384e3d4");

    // Real CubeBel-2 frame from SatNOGS (obs 15609588, 2026-12-09 20:47): uptime 35.002 s, TX counter 1.
    private static readonly byte[] CubeBel2 = System.Convert.FromHexString("8aaa62b0b040608aaa6262a6406103f014ba8800003410ff00000000007a08050f00000000001a0901ae9481041d030000a604ff00000000000cb88800009c229a6a00000000a4704d4000000040146abc844027219a6a7a229a6a01012cea0a40010000c83f010000c0b8008d223f52b8a04014aea1400101000100010001010102643b074014aeb73f01000000c0120000020f0000001e00000000000000000000000000000030f00b1a8025000009010000000000000000000000000000004375626542656c2d3220426561636f6e205452582d536563");

    [Fact]
    public void CubeBel2_radio_beacon_is_decoded()
    {
        var lines = SatTelemetry.Describe(CubeBel2);
        Assert.Contains(lines, l => l.Contains("[CubeBel-2]"));
        Assert.Contains(lines, l => l.Contains("uptime") && l.Contains("35.002"));
        Assert.Contains(lines, l => l.Contains("tensione bus") && l.Contains("4.148"));
        Assert.Contains(lines, l => l.Contains("TX contatore") && l.EndsWith("= 1"));
    }

    [Fact]
    public void GrbBeta_power_supply_packet_is_decoded()
    {
        var sun = SatTelemetry.Describe(GrbBetaSun);
        Assert.Contains(sun, l => l.Contains("[GRBBeta PSU]"));
        Assert.Contains(sun, l => l.Contains("pannello 1 tensione") && l.Contains("8.945"));
        Assert.Contains(sun, l => l.Contains("batteria tensione") && l.Contains("16.761"));
        var ecl = SatTelemetry.Describe(GrbBetaEclipse);
        Assert.Contains(ecl, l => l.Contains("uptime totale") && l.Contains("75868212"));
        Assert.Contains(ecl, l => l.Contains("pannello 1 corrente") && l.EndsWith("= 0 mA"));
    }

    [Fact]
    public void CatSat_crit1_beacon_is_decoded()
    {
        var lines = SatTelemetry.Describe(CatSat);
        Assert.Contains(lines, l => l.Contains("[CatSat]"));
        Assert.Contains(lines, l => l.Contains("orologio OBC") && l.Contains("1795891109"));
        Assert.Contains(lines, l => l.Contains("batteria P60") && l.Contains("15.952"));
        Assert.Contains(lines, l => l.Contains("corrente batteria P60") && l.Contains("-577"));
    }

    [Fact]
    public void Spirone_beacon_is_decoded()
    {
        var lines = SatTelemetry.Describe(Spirone);
        Assert.Contains(lines, l => l.Contains("[Spirone]"));
        Assert.Contains(lines, l => l.Contains("batteria tensione") && l.Contains("8.237"));
        Assert.Contains(lines, l => l.Contains("tempo trascorso") && l.Contains("15020"));
    }

    [Fact]
    public void Sharjahsat1_telemetry_is_decoded()
    {
        var lines = SatTelemetry.Describe(Sharjahsat1);
        Assert.Contains(lines, l => l.Contains("uptime") && l.Contains("87789"));
        Assert.Contains(lines, l => l.Contains("batteria tensione") && l.Contains("8.01"));
    }

    // Real CPSAT frames from SatNOGS observation 15559385 (2026-12-01), modes 2-5; SCION-X: the team's ground-test frame (no on-orbit frame available).
    private static readonly byte[] Cpsat2 = System.Convert.FromHexString("86a0a682a862e086a0a682a8626103f00903e51e00e158405ebcce420000000002010064c80a0000010000006d00000000000000000000008f031a005c0303000603060000000000000073ff2c0045000506cc031d0402000000010069ffbfff98ffec01120312033497000051783d586ce6020072e6020000000000000000000000000000000000000000000000000000000000000000000000000000000000030300010020005c00005403f700000009030e00940f0000020321003008000002032100a407000002030700960f000000000000000000000000ffff0000000000010100000000000000000001000000000000001a000000");
    private static readonly byte[] Cpsat3 = System.Convert.FromHexString("86a0a682a862e086a0a682a8626103f00903e51f006958405ed0ce3e0000000003e802000000ff027c02780278027802f50346023302f703fa03260225022802a0029f020f0215029e029e02290212029d029e0206030403ffff84097a09880000000000000000001903f3028e026e022b03ec02c50900000100000070f67800");
    private static readonly byte[] Cpsat4 = System.Convert.FromHexString("86a0a682a862e086a0a682a8626103f00903e520009558405ee4ce4c0000000004000000dd00000000000000d002d00280002c0093031100110002007f030400890306005c037100060301000100010030005d030d005c0307031100050302000100020002000100020002000200010025000503040311001200203100000200ff00020007007100040089030503060300000000000000000000000000000000481c0000dc4101005b000000");
    private static readonly byte[] Cpsat5 = System.Convert.FromHexString("86a0a682a862e086a0a682a8626103f00903e521005758405ef8ce4500000000051eff0000010001018000003608b5358d030f000800ff0203005c03060005037a0278027802780202000200020002009703710340001903f30291028d028e029002040000000001000000000000");
    // The ground-test hex relayed for SCION-X came back damaged (269 bytes instead of 272), so the frame is rebuilt here from the values published for the team's reference frame.
    private static byte[] BuildScionX()
    {
        var f = new byte[272];
        System.Convert.FromHexString("849c6086aa4060849c60a686b0e103f0").CopyTo(f, 0);
        void W16(int o, int v) { f[16 + o] = (byte)v; f[17 + o] = (byte)(v >> 8); }
        W16(162, 0x3da0); W16(166, 3959); W16(168, unchecked((ushort)-101)); W16(183, 3304 * 1); W16(187, 6984);
        f[16 + 172] = 22; f[16 + 173] = 21; f[16 + 174] = 21; f[16 + 9] = 1;
        return f;
    }
    private static readonly byte[] ScionX = BuildScionX();

    [Fact]
    public void Cpsat_common_beacon_is_decoded()
    {
        var lines = SatTelemetry.Describe(Cpsat2);
        Assert.Contains(lines, l => l.Contains("[CPSAT BCN_COMMON]"));
        Assert.Contains(lines, l => l.Contains("batteria tensione") && l.Contains("8.19"));
        Assert.Contains(lines, l => l.Contains("uptime TRS") && l.EndsWith("= 190060 s"));
        Assert.Contains(lines, l => l.Contains("avvii") && l.EndsWith("= 26"));
        Assert.Contains(lines, l => l.Contains("carica batteria") && l.EndsWith("= 92 %"));
    }

    [Fact]
    public void Cpsat_temperature_battery_and_eps_beacons_are_decoded()
    {
        var t = SatTelemetry.Describe(Cpsat3);
        Assert.Contains(t, l => l.Contains("[CPSAT BCN_TEMP]"));
        Assert.Contains(t, l => l.Contains("T OBC") && l.Contains("13.6"));
        Assert.Contains(t, l => l.Contains("T scheda madre EPS") && l.Contains("15."));
        var e = SatTelemetry.Describe(Cpsat4);
        Assert.Contains(e, l => l.Contains("[CPSAT BCN_EPS1]"));
        Assert.Contains(e, l => l.Contains("bus 12 V") && l.Contains("12.0"));
        var b = SatTelemetry.Describe(Cpsat5);
        Assert.Contains(b, l => l.Contains("[CPSAT BCN_BAT]"));
        Assert.Contains(b, l => l.Contains("batteria tensione") && l.Contains("8.17"));
        Assert.Contains(b, l => l.Contains("T batteria 1") && l.Contains("13.5"));
    }

    [Fact]
    public void ScionX_ground_test_frame_is_decoded()
    {
        var lines = SatTelemetry.Describe(ScionX);
        Assert.Contains(lines, l => l.Contains("[SCION-X]"));
        Assert.Contains(lines, l => l.Contains("batteria principale tensione") && l.Contains("3.959"));
        Assert.Contains(lines, l => l.Contains("batteria bus tensione") && l.Contains("15.776"));
        Assert.Contains(lines, l => l.Contains("linea UHF") && l.Contains("6.984"));
    }

    // Real frames from SatNOGS: Snuglite-I (obs 15567983), Snuglite-III (obs 15563684), InnoSat16 (obs 15553382), GBSAT (obs 15504911).
    private static readonly byte[] SnugFull = System.Convert.FromHexString("4453304448000044533044480000030082a3ff00534e55474c3e071a0c01122912ffffffffffffffffffffffffffffffffffffffffffffffffff031fde009a0e000900360071000300070000012d0141012f000100050008bdd2b018bed7ae4c3f470252bee94f1040b3b4d241c3e6c63dcf5148c0c43bbdc1dbd42cbb97426fbf1b4eb5c03e15673dc426e8023d30cb6d3dd040543d3ceff83c9033da0101c8c8e1f5f9f3eef70e0f0b0a0b0c0d0d01e7003c495445644a53aaa2f797598645d4353e664f35bcda0246e0eee3e818ae6efbd8c310f3");
    private static readonly byte[] SnugSimple = System.Convert.FromHexString("4453304448000044533044480000030082a2e100534e55474c3e071a0c0112263affffffffffffffffffffffffffffffffffffffffffffffffff031fe73c495445f8a0223a68605611dca6dbfd5a5b8ab697b0789cff5b00c616fa094982557718");
    private static readonly byte[] Snug3 = System.Convert.FromHexString("88a6608890406088a6608890406103f082a3c000534e55474c333e00001a0c011020310dd9ab680003cb7b11e8d1e1311dd7af3c11017ce0ffff061c00053220fff592da031fd4000000000000ebb503f0210b3829489a3b29ea4f3a64114f00010001000110000001f400000000000000000000000000000000000000000000000039134d000000000000bf7ef1eebf0ae6aebff38438423bb13bc21cec4f43f24ec53c8ea8d63bdcea06bd0ad361000000000000f8f6fdffee050606060306040604030008000808053c48414e4100");
    private static readonly byte[] InnoSat16 = System.Convert.FromHexString("848a82869e9c60a4a67264a66ee103f00102b9020600463021f5fbf4ff3a89d40002640302004230227f7f7f7f3a899600000000000000000c2c2fee027f7f00003c010016000000");
    private static readonly byte[] Gbsat = System.Convert.FromHexString("968292a6a860e08e84a682a860e103f088110150a7cd3c0000000000000000000000000004030307e30303000012010500b80000000000000000000000000000e3f39f000001014703c63e800006100600000000");

    [Fact]
    public void Snuglite1_full_and_simple_beacons_are_decoded()
    {
        var f = SatTelemetry.Describe(SnugFull);
        Assert.Contains(f, l => l.Contains("[Snuglite-I]"));
        Assert.Contains(f, l => l.Contains("batteria tensione") && l.Contains("8.158"));
        Assert.Contains(f, l => l.Contains("batteria corrente") && l.EndsWith("= 154 mA"));
        Assert.Contains(f, l => l.Contains("T OBC 1") && l.EndsWith("= 14 C"));
        var s = SatTelemetry.Describe(SnugSimple);
        Assert.Contains(s, l => l.Contains("semplice"));
        Assert.Contains(s, l => l.Contains("batteria tensione") && l.Contains("8.167"));
    }

    [Fact]
    public void Snuglite3_beacon_is_decoded()
    {
        var l3 = SatTelemetry.Describe(Snug3);
        Assert.Contains(l3, l => l.Contains("[Snuglite-III]"));
        Assert.Contains(l3, l => l.Contains("GPS ora della settimana") && l.Contains("232369"));
        Assert.Contains(l3, l => l.Contains("batteria tensione") && l.Contains("8.1"));
    }

    [Fact]
    public void InnoSat16_and_Gbsat_beacons_are_decoded()
    {
        var i16 = SatTelemetry.Describe(InnoSat16);
        Assert.Contains(i16, l => l.Contains("EPS1 batteria") && l.Contains("12.358"));
        Assert.Contains(i16, l => l.Contains("EPS1 avvii") && l.EndsWith("= 212"));
        var g = SatTelemetry.Describe(Gbsat);
        Assert.Contains(g, l => l.Contains("[GBSAT]"));
        Assert.Contains(g, l => l.Contains("batteria tensione") && l.Contains("16.07"));
        Assert.Contains(g, l => l.Contains("batteria corrente") && l.EndsWith("= 128 mA"));
    }

    private static string Text(string hex) => string.Join(" | ", SatTelemetry.Describe(Convert.FromHexString(hex)));

    [Fact]
    public void CroCube_text_beacons_are_decoded_from_real_frames()
    {
        var u = Text("86a240404040607282608686406103f0552c333239303530372c36323130353139382c31392c302c313638352c313836372c313631322c3831332c4956335a58462c33383332372c333430373131332c38322c31303700");
        Assert.Contains("uptime dal reset / since reset = 3290507 s", u); Assert.Contains("uptime totale / total = 62105198 s", u); Assert.Contains("T transceiver = 16.85 C", u); Assert.Contains("ultimo ripetuto / last digipeated = IV3ZXF", u); Assert.Contains("TX pacchetti / TX count = 3407113", u);
        var psu = Text("86a240404040607282608686406103f05053552c31372c333235343639332c36313839343634362c383134312c313339382c313033382c322c39322c36352c312c3839");
        Assert.Contains("batteria / battery = 8.141 V", psu); Assert.Contains("canali attivi (bit 0-6) / channels on = 0x65", psu);
        var obc = Text("86a240404040607282608686406103f04f42432c34312c323930313934332c36323035323435352c383232392c3333382c34333730");
        Assert.Contains("T MCU = 3.38 C", obc); Assert.Contains("memoria libera / free memory = 4370", obc);
        var sol = Text("86a240404040607282608686406103f0534f4c2c36322c2d3235302c313033312c3835362c313936382c3235302c3137352c3139382c3135362c3631332c3732342c343131");
        Assert.Contains("T Z+ = 0.62 C", sol); Assert.Contains("T X+ = -2.5 C", sol); Assert.Contains("diodo Y- = 411", sol);
    }

    [Fact]
    public void GrbBeta_vhf_text_beacon_uses_the_same_family_layout()
    {
        var v = Text("86a240404040609082648ea4846103f0562c31373231333634362c37363238353139382c332c302c323235332c323236322c323133312c383237392c444c374e44522c3538393138332c3835343238362c39352c393600");
        Assert.Contains("uptime totale / total = 76285198 s", v); Assert.Contains("ultimo ripetuto / last digipeated = DL7NDR", v); Assert.Contains("RX pacchetti / RX count = 589183", v);
    }

    [Fact]
    public void Qube_beacon_is_decoded_from_a_real_frame()
    {
        var q = Text("889e60b48ca86088a064a2aa006103f0484c300025822b9c0e0101000e351f0005af2a97c8f84fa20100f000004f6514001d40015e015de80f00000000d40f6103b10db10d0000fef21104f07f80baf6190000506a53df6ea5");
        Assert.Contains("[QUBE", q); Assert.Contains("= 1336655 s", q); Assert.Contains("= 435.6 MHz", q); Assert.Contains("= 94 %", q); Assert.Contains("= 4.072 V", q); Assert.Contains("= 3505 mW", q); Assert.Contains("2026-12-07 10", q);
    }

    [Fact]
    public void Aepex_status_packet_is_decoded_from_a_real_frame()
    {
        var a = Text("9882a6a040404082a0b04040404103f00801fbbf00ed32ad61ff0010005700000000005704010000000100030002963e01000100000000000001000000000000000000000000000000000000000040c2000040c3000044330000443400003c1900003de50000004f0000005100031283000000000000072908170c4e08f304e301c300c501640989080208b2007d08aa0071072109040803072b010b055d00be038e0033000100510002000200020002000200020002000200000201f700a777420e09bf08a108d20f0f0a000264d90500cefa3efb6ef1f700000814fffd6c08ffffafa4f43289b78bf18071e7c578c803ec216b000e7bbf0000000000000000bb7498d3");
        Assert.Contains("[AEPEX", a); Assert.Contains("SAFE", a); Assert.Contains("= 16.245 V", a); Assert.Contains("= 3.337 V", a); Assert.Contains("= 0.06", a); Assert.Contains("= -0.99", a); Assert.Contains("= 949183 s", a);
    }

    private static readonly byte[] LasarNav = System.Convert.FromHexString("86a240404040609e966098a6a46103f04e41562c302c3339303339362c333139343033342c343239303634303838312c343239303834393730372c373835332c31313034352c2d353532362c3139392c31362c31382c3136382c343700");
    private static readonly byte[] LasarObc = System.Convert.FromHexString("86a240404040609e966098a6a46103f04f42432c3234312c313230303531392c36323137303831382c323232322c3831373700");
    private static readonly byte[] LasarDos = System.Convert.FromHexString("86a240404040609e966098a6a46103f0444f532c38302c302c302c302c2d3433342c3630332c2d34352c313532352c3430342c313334352c35342c3130392c3130372c3131332c3137302c343636323600");
    private static readonly byte[] KostkaObc = System.Convert.FromHexString("86a240404040609e966096a6a86103f04f42432c3235352c302c33312c3137393634382c31333333363736372c313739363938323231342c302c323433322c313335362c34");
    private static readonly byte[] KostkaAtr = System.Convert.FromHexString("86a240404040609e966096a6a86103f04154522c323230393631342c343839353336362c322c2d3131382c302c323131332c31363530");
    private static readonly byte[] KostkaImu = System.Convert.FromHexString("86a240404040609e966096a6a86103f0494d552c373932302c313633392c313330342c333537302c333439322c2d333432342c32312c2d3538392c3131342c31353339");

    [Fact]
    public void Lasarsat_and_Kostka_text_beacons_are_decoded_from_real_frames()
    {
        string All(byte[] f) => string.Join("\n", SatTelemetry.Describe(f));
        var nav = All(LasarNav);
        Assert.Contains("position X = 3194.034 km", nav);
        Assert.Contains("position Y = -4326.415 km", nav);       // sent as an unsigned 32-bit number
        Assert.Contains("position Z = -4117.589 km", nav);
        var obc = All(LasarObc);
        Assert.Contains("OK0LSR", obc);
        Assert.Contains("T MCU = 22.22 C", obc);
        Assert.Contains("dosimeter (raw) = 1345", All(LasarDos));
        var k = All(KostkaObc);
        Assert.Contains("T MCU = 24.32 C", k);
        Assert.Contains("external = 13.56 C", k);
        Assert.Contains("board = 16.5 C", All(KostkaAtr));
        Assert.Contains("gyro Z = ", All(KostkaImu));
        Assert.Contains("T = 15.39 C", All(KostkaImu));
    }

    private static readonly byte[] MarinaMgs = System.Convert.FromHexString("86a240404040609e9a729a82a46103f04d47532c323538302c34313535322c2d3135303236382c2d3133383934302c323130312c322c302c2d322c302c302c30");
    private static readonly byte[] MarinaObc = System.Convert.FromHexString("86a240404040609e9a729a82a46103f04f42432c3238373633332c3238373633332c313739363938313637312c35393036342c34323536382c302c393939392c3137332c5357");
    private static readonly byte[] MarinaPsu = System.Convert.FromHexString("86a240404040609e9a729a82a46103f05053552c36372c31333538303239332c31333734323634322c383139332c313939372c3236322c3137382c36342c312c39352c33");

    [Fact]
    public void Marina_text_beacons_are_decoded_from_real_frames()
    {
        string All(byte[] f) => string.Join("\n", SatTelemetry.Describe(f));
        var psu = All(MarinaPsu);
        Assert.Contains("OM9MAR", psu);
        Assert.Contains("battery = 8.", psu);
        Assert.Contains("reset cause = SW", All(MarinaObc));
        Assert.Contains("T IMU = 2", All(MarinaMgs));
    }
}
