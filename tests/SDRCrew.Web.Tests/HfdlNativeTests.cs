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
        var rx = new HfdlReceiver(fs); var frames = new List<HfdlFrame>();
        rx.BurstReceived += burst => { var f = HfdlFrames.Parse(burst.Octets); if (f != null) frames.Add(f); };
        for (var i = 0; i < n; i += 4096) { var m = Math.Min(4096, n - i); rx.Process(re.AsSpan(i, m), im.AsSpan(i, m)); }
        Assert.True(frames.Count >= 10, $"only {frames.Count} frames with a valid CRC");
        var spdus = frames.Where(f => f.Kind == "SPDU").ToList();
        Assert.True(spdus.Count >= 3);
        Assert.All(spdus, s => Assert.Equal(4, s.GroundStationId));                         // Riverhead, New York, the station of 21931 kHz
        Assert.Contains(frames, f => f.Kind == "MPDU" && f.Lpdus.Any(l => l.TypeName == "Logon confirm" && l.CrcOk));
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
        var logon = WithFcs(new byte[] { 0x9F, 0x4A, 0xB1, 0x2C, 17, 0, 0, 0 });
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
        var rx = new HfdlReceiver(down.OutputRate); var frames = new List<HfdlFrame>();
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
