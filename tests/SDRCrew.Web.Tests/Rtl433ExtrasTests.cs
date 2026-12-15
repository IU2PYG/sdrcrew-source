using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Rtl433;
using SDRCrew.Web.Services.Rtl433Native;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

// What used to need rtl_433.exe, now native: the options of the settings page ("-s -H -Y -R -X -A", "@rate"), the pulse analyzer (-A), the raw recording (-S) and the signal levels (-M level).
public class Rtl433ExtrasTests
{
    private readonly ITestOutputHelper _out;
    public Rtl433ExtrasTests(ITestOutputHelper o) { _out = o; }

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

    private static Rtl433Settings S(string extra = "", string freq = "433.92M") => new() { Frequency = freq, ExtraArguments = extra };

    [Fact]
    public void Frequency_with_rate_and_hopping_list()
    {
        var o = Rtl433Options.Parse(S(), "868.95M@1200k");
        Assert.Equal(868_950_000, o.Frequencies[0]); Assert.Equal(1_200_000, o.SampleRate);
        var h = Rtl433Options.Parse(S("-H 30"), "433.92M,868.3M");
        Assert.Equal(2, h.Frequencies.Count); Assert.Equal(30, h.HopSeconds); Assert.Equal(1_024_000, h.RateFor(868_300_000)); Assert.Equal(250_000, h.RateFor(433_920_000));
    }

    [Fact]
    public void Extra_arguments_are_understood()
    {
        var o = Rtl433Options.Parse(S("-s 1024k -Y minsnr=4 -Y autolevel -A -R 40 -R -41 -X 'n=Test,m=OOK_PWM,s=132,l=496,r=3912' -F json -M level"), "433.92M");
        Assert.Equal(1_024_000, o.SampleRate); Assert.Equal(4.0, o.Tuning.MinSnrDb); Assert.True(o.Tuning.AutoLevel); Assert.True(o.Analyze);
        Assert.Contains(40, o.Enable); Assert.Contains(41, o.Disable); Assert.Single(o.FlexSpecs);
        Assert.Contains("-F", o.Ignored);
        var notes = new List<string>(); var devs = o.BuildDevices(false, notes);
        Assert.Contains(devs, d => d.Name.StartsWith("General purpose decoder") && !d.Disabled);
        Assert.Equal(4, Rtl433Options.Tokenize("a 'b c' \"d e\" f").Count);
    }

    [Fact]
    public void Protocol_numbers_map_to_native_decoders()
    {
        var all = Rtl433Devices.EverythingOn; var ok = 0; var total = 0;
        foreach (var n in Enumerable.Range(1, 384)) { var f = Rtl433Options.ForProtocol(n, all).ToList(); total++; if (f.Count > 0) ok++; }
        _out.WriteLine($"{ok} of {total} protocol numbers have a native decoder by name");
        Assert.True(ok > 250);
    }

    [Fact]
    public void Narrowing_with_R_runs_only_that_decoder()
    {
        var o = Rtl433Options.Parse(S("-R 19"), "433.92M"); var notes = new List<string>(); var devs = o.BuildDevices(false, notes);   // 19 = Nexus
        var on = devs.Where(d => !d.Disabled).Select(d => d.Name).ToList(); _out.WriteLine(string.Join(" | ", on));
        Assert.NotEmpty(on); Assert.True(on.Count < 5);
    }

    [Fact]
    public void Tuning_options_are_read()
    {
        var det = new PulseDetector(250_000, new PulseTuning { MinSnrDb = 3, AutoLevel = true });
        Assert.NotNull(det);
        var t = PulseTuning.Parse("minsnr=3 autolevel minlevel=-20");
        Assert.Equal(3, t.MinSnrDb); Assert.True(t.AutoLevel); Assert.Equal(-20, t.MinLevelDb);
    }

    [Fact]
    public void Analyzer_gives_the_histograms_and_guess_of_rtl_433()
    {
        var root = Root(); if (root == null) return;
        var path = Path.Combine(root, "nexus", "01", "gfile001.cu8"); if (!File.Exists(path)) return;
        var det = new PulseDetector(250_000); var pk = new List<PulseData>(); det.Feed(File.ReadAllBytes(path), pk); det.Flush(pk);
        var big = pk.OrderByDescending(p => p.Num).First();
        var lines = PulseAnalyzer.Analyze(big, out var guess);
        foreach (var l in lines.Take(40)) _out.WriteLine(l);
        // the real rtl_433 -A on this file: 444 pulses, 443 of 496 us and a 132 us glitch, 4 gap widths, "Pulse Width Modulation with multiple packets"
        Assert.Contains(lines, l => l.StartsWith("Total count:") && l.Contains("444"));
        Assert.Contains(lines, l => l.Contains("count:  443,  width:  496 us"));
        Assert.Contains(lines, l => l.Contains("count:  240,  width: 1944 us"));
        Assert.Equal("Pulse Width Modulation with multiple packets", guess);
        // the real one: view at https://triq.org/pdv/#AAB035070501F000840798...  (four B0 groups, the first two differing only in the repeat count)
        var view = lines.First(l => l.StartsWith("view at https://triq.org/pdv/#AAB0")); Assert.Equal(3, view.Count(c => c == (char)43));
        Assert.Contains("AAB035070501F00084079803C40F38059827", view);
    }

    [Fact]
    public void Raw_recording_round_trip_decodes_again()
    {
        var root = Root(); if (root == null) return;
        var path = Path.Combine(root, "nexus", "01", "gfile001.cu8"); if (!File.Exists(path)) return;
        var data = File.ReadAllBytes(path); var st = new Rtl433Stream(250_000, keepRaw: true); var saved = new List<byte[]>();
        st.Package += (pkg, msgs) => { if (msgs.Count > 0) { var raw = st.Grab(pkg.StartSample, pkg.EndSample, 250_000 / 50); if (raw != null) saved.Add(raw); } };
        for (var o = 0; o < data.Length; o += 8192) st.Feed(data.AsSpan(o, Math.Min(8192, data.Length - o)));
        st.Flush();
        Assert.NotEmpty(saved);
        var again = Rtl433Native.Decode(saved[0], 250_000);
        _out.WriteLine($"{saved.Count} packages saved; the first decodes to {string.Join(",", again.Select(m => m.Model))}");
        Assert.Contains(again, m => m.Model == "Nexus-TH");
    }

    [Fact]
    public void Messages_know_their_signal_level()
    {
        var root = Root(); if (root == null) return;
        var path = Path.Combine(root, "nexus", "01", "gfile001.cu8"); if (!File.Exists(path)) return;
        var st = new Rtl433Stream(250_000); var msgs = st.Feed(File.ReadAllBytes(path)); msgs.AddRange(st.Flush());
        Assert.NotEmpty(msgs);
        Assert.All(msgs, m => { Assert.NotNull(m.Source); Assert.True(m.Source!.HighEstimate > m.Source.LowEstimate); });
    }

    [Fact]
    public void New_hand_ported_decoders_are_listed()
    {
        var names = Rtl433Devices.EverythingOn.Select(d => d.Name).ToList();
        Assert.Contains("TFA Dostmann 30.390X T/H sensors series", names); Assert.Contains("EnOcean ERP1", names);
    }

    // no recording of these two exists (not in rtl_433_tests either): frames built from the layout documented in the decoders' sources, with their own checksums
    private static uint Crc32(byte[] m, int start, int n) { uint crc = 0xffffffff; for (var k = 0; k < n; k++) { crc ^= m[start + k]; for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320 : crc >> 1; } return crc ^ 0xffffffff; }

    [Fact]
    public void Tfa_30390x_reads_a_frame_of_the_documented_layout()
    {
        var dev = Rtl433Devices.EverythingOn.First(d => d.Name.StartsWith("TFA Dostmann 30.390X"));
        var b = new byte[4 + 24 + 4 - 4 + 4]; // sync + 24 bytes (length byte .. CRC)
        b[0] = 0x4b; b[1] = 0x2d; b[2] = 0xd4; b[3] = 0x2b; b[4] = 24; b[5] = 0xA5; b[6] = 0x12; b[7] = 0x34; b[8] = 0x56; b[9] = 0x00; b[10] = 7; b[11] = 0;
        short[] temps = { 215, 210, -35 };       // 21.5 C now, 21.0 and -3.5 C before (11 bit two's complement)
        for (var k = 0; k < 3; k++) { var raw = temps[k] & 0x7FF; b[12 + k * 4] = (byte)(raw & 0xFF); b[13 + k * 4] = (byte)(raw >> 8); }
        var crc = Crc32(b, 4, 24 - 4); b[24] = (byte)crc; b[25] = (byte)(crc >> 8); b[26] = (byte)(crc >> 16); b[27] = (byte)(crc >> 24);
        var bb = new BitBuffer(); foreach (var by in b) for (var i = 7; i >= 0; i--) bb.AddBit((by >> i) & 1);
        var res = dev.Decode(bb);
        Assert.Single(res);
        var m = res[0]; Assert.Equal("TFA-303901", m.Model);
        Assert.Equal("A5123456", m.First(kv => kv.Key == "id").Value);
        Assert.Equal(21.5, (double)m.First(kv => kv.Key == "temperature_C").Value, 3);
        var last = (double[])m.First(kv => kv.Key == "temperature_C_last").Value; Assert.Equal(-3.5, last[2], 3);
        b[26] ^= 0xFF; bb = new BitBuffer(); foreach (var by in b) for (var i = 7; i >= 0; i--) bb.AddBit((by >> i) & 1);
        Assert.Empty(dev.Decode(bb));            // a broken checksum is refused
    }

    [Fact]
    public void Enocean_erp1_reads_an_8_of_12_telegram()
    {
        var dev = Rtl433Devices.All.First(d => d.Name == "EnOcean ERP1"); Assert.True(dev.Disabled);   // off by default: it needs a high sample rate
        var data = new byte[] { 0xA5, 0x00, 0x11, 0x22, 0x33, 0x44, 0x01, 0x80, 0x00 }; data[^1] = BitUtil.Crc8(data, data.Length - 1, 0x07, 0x00);
        var bits = new List<int> { 0, 1, 0, 1, 0, 1, 0, 1, 0, 0, 1 };      // the 11 bit preamble 0x55 0x20
        for (var n = 0; n < data.Length; n++)
        {
            var d = Enumerable.Range(0, 8).Select(i => (data[n] >> (7 - i)) & 1).ToArray();
            bits.AddRange(new[] { d[0], d[1], d[2], 1 - d[2], d[3], d[4], d[5], 1 - d[5], d[6], d[7] }); bits.AddRange(n < data.Length - 1 ? new[] { 0, 1 } : new[] { 0, 0 });
        }
        var bb = new BitBuffer(); foreach (var bit in bits) bb.AddBit(1 - bit);          // the receiver sees it inverted
        var res = dev.Decode(bb);
        Assert.Single(res); Assert.Equal("EnOcean-ERP1", res[0].Model);
        Assert.Equal(Convert.ToHexString(data).ToLowerInvariant(), (string)res[0].First(kv => kv.Key == "telegram").Value);
    }

    [Fact]
    public void Aes_cmac_matches_the_rfc_4493_vectors()
    {
        var key = Convert.FromHexString("2b7e151628aed2a6abf7158809cf4f3c");
        string C(string hex) { var m = Convert.FromHexString(hex); return Convert.ToHexString(SDRCrew.Web.Services.Rtl433Native.Auto.LoraWan.Cmac(key, m, m.Length)).ToLowerInvariant(); }
        Assert.Equal("bb1d6929e95937287fa37d129b756746", C(""));
        Assert.Equal("070a16b46b4d4144f79bdd9dd04a287c", C("6bc1bee22e409f96e93d7e117393172a"));
        Assert.Equal("dfa66747de9ae63030ca32611497c827", C("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411"));
    }

    // a data frame built here with the keys, then read back through the decoders: MIC checked, payload decrypted, ELSYS measurements read
    private static byte[] LoraWanFrame(byte[] nwk, byte[] app, uint devAddr, uint fcnt, int port, byte[] plain)
    {
        var b = new List<byte> { 0x40, (byte)devAddr, (byte)(devAddr >> 8), (byte)(devAddr >> 16), (byte)(devAddr >> 24), 0x00, (byte)fcnt, (byte)(fcnt >> 8), (byte)port };
        var block = new byte[16]; block[0] = 1; block[5] = 0; block[6] = (byte)devAddr; block[7] = (byte)(devAddr >> 8); block[8] = (byte)(devAddr >> 16); block[9] = (byte)(devAddr >> 24); block[10] = (byte)fcnt; block[11] = (byte)(fcnt >> 8); block[15] = 1;
        using var aes = System.Security.Cryptography.Aes.Create(); aes.Key = app; var stream = aes.EncryptEcb(block, System.Security.Cryptography.PaddingMode.None);
        for (var i = 0; i < plain.Length; i++) b.Add((byte)(plain[i] ^ stream[i]));
        var msg = b.ToArray(); var b0 = new byte[16 + msg.Length]; b0[0] = 0x49; b0[6] = msg[1]; b0[7] = msg[2]; b0[8] = msg[3]; b0[9] = msg[4]; b0[10] = (byte)fcnt; b0[11] = (byte)(fcnt >> 8); b0[15] = (byte)msg.Length; Array.Copy(msg, 0, b0, 16, msg.Length);
        var mic = SDRCrew.Web.Services.Rtl433Native.Auto.LoraWan.Cmac(nwk, b0, b0.Length); b.AddRange(mic.Take(4)); return b.ToArray();
    }

    private static BitBuffer Row(byte[] bytes) { var bb = new BitBuffer(); foreach (var by in bytes) for (var i = 7; i >= 0; i--) bb.AddBit((by >> i) & 1); return bb; }

    [Fact]
    public void LoraWan_with_keys_checks_the_mic_and_decrypts_and_elsys_is_read()
    {
        var nwk = Convert.FromHexString("00112233445566778899aabbccddeeff"); var app = Convert.FromHexString("ffeeddccbbaa99887766554433221100");
        var plain = new byte[] { 0x01, 0x00, 0xD7, 0x02, 0x37, 0x07, 0x0B, 0xB8 };       // 21.5 C, 55 %, 3000 mV
        var frame = LoraWanFrame(nwk, app, 0x26011BDA, 3, 5, plain);
        Assert.Empty(Rtl433Native.SetLoraWanKeys("nwkskey=00112233445566778899aabbccddeeff,appskey=ffeeddccbbaa99887766554433221100,devaddr=26011BDA"));
        var all = Rtl433Devices.EverythingOn;
        var lw = all.First(d => d.Name == "LoRaWAN").Decode(Row(frame)); Assert.Single(lw);
        Assert.Equal("CMAC", lw[0].First(kv => kv.Key == "mic").Value); Assert.Equal(Convert.ToHexString(plain).ToLowerInvariant(), lw[0].First(kv => kv.Key == "frm_payload").Value);
        var el = all.First(d => d.Name.StartsWith("ELSYS")).Decode(Row(frame)); Assert.Single(el);
        Assert.Equal("ELSYS-ERS", el[0].Model); Assert.Equal(21.5, (double)el[0].First(kv => kv.Key == "temperature_C").Value, 3);
        Assert.Equal(55, el[0].First(kv => kv.Key == "humidity").Value); Assert.Equal(3000, el[0].First(kv => kv.Key == "battery_mV").Value);
        var bad = (byte[])frame.Clone(); bad[^1] ^= 1;
        Assert.Empty(all.First(d => d.Name == "LoRaWAN").Decode(Row(bad)));                  // wrong MIC: refused
        Rtl433Native.SetLoraWanKeys("");
        var keyless = all.First(d => d.Name == "LoRaWAN").Decode(Row(frame)); Assert.Single(keyless);
        Assert.DoesNotContain(keyless[0], kv => kv.Key == "frm_payload"); Assert.Contains(keyless[0], kv => kv.Key == "mic_raw");
    }
}
