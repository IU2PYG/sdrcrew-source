using System.Numerics;
using SDRCrew.Web.Services.Hfdl.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native HFDL receiver: the pieces that can be checked without a recording, and the real KiwiSDR recording of Riverhead (21931 kHz) when it is on this disk.
public class HfdlNativeTests
{
    [Fact] public void Crc_X25_CheckValue()
    {
        // CRC-16/X-25 of "123456789" is 0x906E (init 0xFFFF, reflected, complemented)
        Assert.Equal((ushort)0x906E, HfdlCrc.Compute(System.Text.Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact] public void Viterbi_RoundTrip_WithNoise()
    {
        var rnd = new Random(5); var bits = new byte[600]; for (var i = 0; i < 594; i++) bits[i] = (byte)rnd.Next(2);   // the last six bits are the flush
        var enc = HfdlViterbi.Encode(bits); var soft = new float[enc.Length];
        for (var i = 0; i < enc.Length; i++) soft[i] = (enc[i] == 0 ? 1f : -1f) + (float)((rnd.NextDouble() - 0.5) * 1.6);
        var dec = HfdlViterbi.Decode(soft, false, out _);
        Assert.Equal(bits.Take(594), dec.Take(594));
    }

    // ADS-C reports ride inside the ACARS text of an HFDL data unit: the position of the aircraft must come out of it
    [Fact] public void Mpdu_WithAdsC_GivesPosition()
    {
        byte[] Fcs(byte[] d) { var c = HfdlCrc.Compute(d); return d.Concat(new[] { (byte)(c & 0xFF), (byte)(c >> 8) }).ToArray(); }
        var text = "/LPAFAYA.ADS.VQ-BPJ1423CCA85D2D090886301D0D24C7D0704309088442255CC87CE2C90880DF97";
        var acars = new List<byte> { (byte)'2' };
        acars.AddRange(System.Text.Encoding.ASCII.GetBytes(".VQ-BPJ")); acars.Add(0x15); acars.AddRange(System.Text.Encoding.ASCII.GetBytes("B6")); acars.Add((byte)'1');
        acars.Add(0x02); acars.AddRange(System.Text.Encoding.ASCII.GetBytes("M01AQF0001" + text)); acars.Add(0x03);
        var lpdu = new List<byte> { 0x0D, 0xFF, 0xFF }; lpdu.AddRange(acars);
        var lp = Fcs(lpdu.ToArray());
        var hdr = new List<byte> { (byte)(0x01 | 0x02 | (1 << 2)), 4, 77, 0, 0, 0, (byte)(lp.Length - 1) };
        var mpdu = Fcs(hdr.ToArray()).Concat(lp).ToArray();
        var f = HfdlFrames.Parse(mpdu);
        Assert.NotNull(f); var l = Assert.Single(f!.Lpdus);
        Assert.True(l.CrcOk); Assert.NotNull(l.Acars);
        Assert.True(l.Latitude.HasValue && l.Longitude.HasValue, "no position from ADS-C");
    }

    [Fact] public void Sequences_HaveTheDocumentedShape()
    {
        Assert.Equal(127, HfdlTables.A.Length); Assert.Equal(127, HfdlTables.M1Base.Length); Assert.Equal(15, HfdlTables.T.Length); Assert.Equal(120, HfdlTables.Scrambler.Length);
        Assert.Equal(8, HfdlTables.M1Shifts.Length);
        // the A sequence is a maximal length sequence: 64 ones and 63 zeros
        Assert.Equal(64, HfdlTables.A.Count(x => x == -1));
    }

    private static string? Research()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(dir, "research_notes", "samples", "hfdl", "skip.land_2024-11-05T21_18_09Z_21931.00_iq.wav"); if (File.Exists(p)) return p; }
        return null;
    }

    [Fact] public void RealRecording_Riverhead_Squitters_And_Messages()
    {
        var path = Research(); if (path == null) return;
        var b = File.ReadAllBytes(path); var fs = BitConverter.ToInt32(b, 24);
        var at = 12; while (at + 8 < b.Length && System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
        at += 8; var n = (b.Length - at) / 8; var re = new float[n]; var im = new float[n];
        for (var k = 0; k < n; k++)
        {
            var c = new Complex(BitConverter.ToSingle(b, at + 8 * k), BitConverter.ToSingle(b, at + 8 * k + 4)) * Complex.FromPolarCoordinates(1, -2 * Math.PI * 1440.0 * k / fs);
            re[k] = (float)c.Real; im[k] = (float)c.Imaginary;
        }
        var rx = new HfdlSyncReceiver(fs); var frames = new List<HfdlFrame>();
        rx.BurstReceived += burst => { var f = HfdlFrames.Parse(burst.Octets); if (f != null) frames.Add(f); };
        for (var i = 0; i < n; i += 4096) { var m = Math.Min(4096, n - i); rx.Process(re.AsSpan(i, m), im.AsSpan(i, m)); }
        Assert.True(frames.Count >= 22, $"only {frames.Count} frames with a valid CRC");
        var spdus = frames.Where(f => f.Kind == "SPDU").ToList();
        Assert.True(spdus.Count >= 3);
        Assert.All(spdus, s => Assert.Equal(4, s.GroundStationId));                         // Riverhead, New York, the station of 21931 kHz
        Assert.Contains(frames, f => f.Kind == "MPDU" && f.Lpdus.Any(l => l.TypeName == "Logon confirm" && l.CrcOk));
        // what dumphfdl printed for the same recording: addresses, and the frequency data PDU a logon request carries (flight, position)
        var icaos = frames.SelectMany(f => f.Lpdus).Select(l => l.Icao).Where(x => x.Length > 0).ToHashSet();
        foreach (var want in new[] { "A9B27C", "AAE1F1", "495266", "49526D", "A06E35", "347518", "040087", "04C11B" }) Assert.Contains(want, icaos);
        var logon = frames.SelectMany(f => f.Lpdus).First(l => l.Icao == "AAE1F1" && l.Latitude.HasValue);
        Assert.Equal("AVA244", logon.FlightId); Assert.InRange(logon.Latitude!.Value, 4.69, 4.70); Assert.InRange(logon.Longitude!.Value, -74.14, -74.12);
    }

    // Real traffic heard through a public KiwiSDR (USB audio, 12 kHz): the audio is turned into a baseband signal about the 1440 Hz sub-carrier.
    [Fact] public void KiwiAudio_Recordings_Riverhead_13276_AreDecoded_AlsoAt1200()
    {
        var dir = AppContext.BaseDirectory; string[] files = Array.Empty<string>();
        for (var i = 0; i < 8 && dir != null && files.Length == 0; i++, dir = Path.GetDirectoryName(dir))
        { var d = Path.Combine(dir, "research_notes", "samples", "hfdl"); if (Directory.Exists(d)) files = Directory.GetFiles(d, "kiwi_13276_*.wav"); }
        if (files.Length == 0) return;
        var frames = new List<(int rate, HfdlFrame f)>();
        foreach (var path in files)
        {
            var b = File.ReadAllBytes(path); var fs = BitConverter.ToInt32(b, 24); var n = (b.Length - 44) / 2;
            var h = new double[201]; for (var k = 0; k < h.Length; k++) { var m = k - 100; var x = 2 * 1500.0 / fs; h[k] = (m == 0 ? x : Math.Sin(Math.PI * x * m) / (Math.PI * m)) * (0.54 + 0.46 * Math.Cos(Math.PI * m / 100)); }
            var mr = new double[n]; var mi = new double[n];
            for (var k = 0; k < n; k++) { var p = -2 * Math.PI * 1440.0 * k / fs; var v = BitConverter.ToInt16(b, 44 + 2 * k) / 32768.0; mr[k] = v * Math.Cos(p); mi[k] = v * Math.Sin(p); }
            var re = new float[n]; var im = new float[n];
            for (var k = 0; k < n; k++) { double sr = 0, si = 0; for (var j = 0; j < h.Length; j++) { var q = k - j + 100; if (q < 0 || q >= n) continue; sr += h[j] * mr[q]; si += h[j] * mi[q]; } re[k] = (float)sr * 4; im[k] = (float)si * 4; }
            var rx = new HfdlSyncReceiver(fs);
            rx.BurstReceived += burst => { var f = HfdlFrames.Parse(burst.Octets); if (f != null) frames.Add((burst.BitRate, f)); };
            for (var i = 0; i < n; i += 4096) { var m = Math.Min(4096, n - i); rx.Process(re.AsSpan(i, m), im.AsSpan(i, m)); }
        }
        Assert.True(frames.Count >= 12, $"only {frames.Count} frames");
        Assert.Contains(frames, x => x.f.Kind == "SPDU" && x.f.GroundStationId == 4);                // Riverhead
        Assert.Contains(frames, x => x.rate == 600);
        if (files.Length >= 2) Assert.Contains(frames, x => x.rate == 1200);                          // QPSK: two bursts with a valid CRC in the second recording
        Assert.All(frames.SelectMany(x => x.f.Lpdus).Where(l => l.Latitude.HasValue), l => Assert.InRange(l.Latitude!.Value, -90, 90));
    }

    [Fact] public void Systable_Parse_ReadsStationsAndFrequencies()
    {
        HfdlSystable.Parse("version = 52;\nstations = (\n  {\n    id = 4;\n    lat = 40.881922;\n    lon = -72.63762;\n    frequencies = ( 21931.0, 17919.0, 13276.0 );\n    name = \"Riverhead, New York\";\n  }\n);");
        Assert.Equal(52, HfdlSystable.Version);
        var s = HfdlSystable.Get(4)!; Assert.Equal("Riverhead, New York", s.Name); Assert.Equal(new[] { 21931.0, 17919.0, 13276.0 }, s.FrequenciesKHz);
    }

    // ---- network layer: data units built from the description of the formats (no real data frame with these was available) ----

    private static byte[] WithFcs(byte[] d) { var c = HfdlCrc.Compute(d); return d.Concat(new[] { (byte)c, (byte)(c >> 8) }).ToArray(); }

    private static byte[] DownlinkMpdu(int gs, int ac, params byte[][] lpdus)
    {
        var o = new List<byte> { (byte)(0x03 | (lpdus.Length << 2)), (byte)gs, (byte)ac, 0, 0, 0 };
        foreach (var l in lpdus) o.Add((byte)(l.Length - 1));
        var all = WithFcs(o.ToArray()).ToList(); foreach (var l in lpdus) all.AddRange(l);
        return all.ToArray();
    }

    private static int Coord20(double deg) { var v = (int)Math.Round(deg / 180.0 * 0x7FFFF); return v & 0xFFFFF; }

    [Fact] public void Logon_ThenPosition_AndAcars_AreRead()
    {
        var logon = WithFcs(new byte[] { 0x9F, 0x52, 0x8D, 0x34, 17, 0, 0, 0 });
        var m1 = HfdlFrames.Parse(DownlinkMpdu(4, 17, logon))!;
        Assert.Equal("4AB12C", m1.Lpdus[0].Icao); Assert.Equal(17, m1.Lpdus[0].AircraftId);

        var h = new byte[47]; h[0] = 0xFF; h[1] = 0xD1; Array.Copy(System.Text.Encoding.ASCII.GetBytes("EZY123"), 0, h, 2, 6);
        var la = Coord20(51.5); var lo = Coord20(-0.25);
        h[8] = (byte)la; h[9] = (byte)(la >> 8); h[10] = (byte)(((la >> 16) & 0xF) | ((lo & 0xF) << 4)); h[11] = (byte)(lo >> 4); h[12] = (byte)(lo >> 12);
        var secs = 13 * 3600 + 5 * 60 + 8; h[13] = (byte)(secs / 2); h[14] = (byte)((secs / 2) >> 8);
        var data = WithFcs(new byte[] { 0x0D }.Concat(h).ToArray());
        var m2 = HfdlFrames.Parse(DownlinkMpdu(4, 17, data))!; var l2 = m2.Lpdus[0];
        Assert.Equal("Performance data", l2.HfnpduType); Assert.Equal("EZY123", l2.FlightId); Assert.Equal("4AB12C", l2.Icao);
        Assert.InRange(l2.Latitude!.Value, 51.49, 51.51); Assert.InRange(l2.Longitude!.Value, -0.26, -0.24); Assert.Equal("13:05:08 UTC", l2.Detail);

        var acars = new List<byte> { 0x0D, 0xFF, 0xFF, (byte)'2' }; acars.AddRange(System.Text.Encoding.ASCII.GetBytes(".G-EZAB")); acars.Add(0x15);
        acars.AddRange(System.Text.Encoding.ASCII.GetBytes("H1")); acars.Add((byte)'5'); acars.Add(0x02); acars.AddRange(System.Text.Encoding.ASCII.GetBytes("M12AEZY123HELLO")); acars.Add(0x03);
        var m3 = HfdlFrames.Parse(DownlinkMpdu(4, 17, WithFcs(acars.ToArray())))!; var l3 = m3.Lpdus[0];
        Assert.Equal("G-EZAB", l3.Acars!.Registration); Assert.Equal("H1", l3.Acars.Label); Assert.Equal("HELLO", l3.Acars.Text); Assert.Equal("EZY123", l3.Acars.FlightId);
        var msg = SDRCrew.Web.Services.Hfdl.HfdlEngine.ToMessage(m3, 8942, new HfdlBurst());
        Assert.Equal("HELLO", msg.AcarsText); Assert.Equal("4AB12C", msg.Icao);
    }

    // the engine front end on the real recording: raised to 300 kS/s, moved 31.5 kHz away from the centre (as channel 21931 sits in the 22 MHz band), 8 bit like the dongle, then the engine's own channel filter
    [Fact] public void RealRecording_ThroughTheEngineFrontEnd_8Bit()
    {
        var path = Research(); if (path == null) return;
        var b = File.ReadAllBytes(path); var fs = BitConverter.ToInt32(b, 24);
        var at = 12; while (at + 8 < b.Length && System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
        at += 8; var n = (b.Length - at) / 8; var shift = -31500.0; var total = (int)((long)n * 300000 / fs);
        var s = new Complex[n]; double peak = 0;
        for (var k = 0; k < n; k++) { s[k] = new Complex(BitConverter.ToSingle(b, at + 8 * k), BitConverter.ToSingle(b, at + 8 * k + 4)); peak = Math.Max(peak, s[k].Magnitude); }
        var iq = new byte[total * 2]; var j = 0; var rnd = new Random(1);
        for (var m = 0; m < total; m++)
        {
            var pos = (double)m * fs / 300000.0; var i0 = (int)pos; var i1 = Math.Min(i0 + 1, n - 1); var smp = s[i0] + (s[i1] - s[i0]) * (pos - i0);
            var c = smp / peak * 0.4 * Complex.FromPolarCoordinates(1, 2 * Math.PI * shift * m / 300000.0);
            iq[j++] = (byte)Math.Clamp((int)Math.Round(127.5 + 127 * c.Real + rnd.NextDouble() - 0.5), 0, 255); iq[j++] = (byte)Math.Clamp((int)Math.Round(127.5 + 127 * c.Imaginary + rnd.NextDouble() - 0.5), 0, 255);
        }
        var down = new SDRCrew.Web.Services.Dsp.ChannelDownconverter(300000, shift + 1440, boxcar: 20, firDecimation: 2, cutoffHz: 2200, taps: 63);
        var rx = new HfdlSyncReceiver(down.OutputRate); var frames = new List<HfdlFrame>();
        rx.BurstReceived += burst => { var f = HfdlFrames.Parse(burst.Octets); if (f != null) frames.Add(f); };
        var buf = new byte[65536]; var re = new float[32768 / 40 + 8]; var im = new float[32768 / 40 + 8];
        for (var p = 0; p + buf.Length <= iq.Length; p += buf.Length)
        {
            Array.Copy(iq, p, buf, 0, buf.Length); var cnt = down.Process(buf, buf.Length / 2, re, im); rx.Process(re.AsSpan(0, cnt), im.AsSpan(0, cnt));
        }
        Assert.True(frames.Count >= 8, $"only {frames.Count} frames with a valid CRC through the front end");
        Assert.True(frames.Any(f => f.Kind == "SPDU" && f.GroundStationId == 4));
    }
}
