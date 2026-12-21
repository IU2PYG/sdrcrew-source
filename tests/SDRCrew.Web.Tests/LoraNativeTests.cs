using System.Numerics;
using SDRCrew.Web.Services.Lora.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native LoRa receiver: a real over-the-air capture (research data, not in the repository) and frames built by an independent transmitter model
public class LoraNativeTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public LoraNativeTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static string? Sample(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(new[] { dir, "research_notes", "samples" }.Concat(parts).ToArray()); if (File.Exists(p)) return p; }
        return null;
    }

    // ---------------------------------------------------------------- transmitter model (the inverse of the receive chain)
    private static readonly byte[] CwLut = { 0, 23, 45, 58, 78, 89, 99, 116, 139, 156, 166, 177, 197, 210, 232, 255 };
    private static readonly byte[] CwLutCr5 = { 0, 24, 40, 48, 72, 80, 96, 120, 136, 144, 160, 184, 192, 216, 232, 240 };
    private static readonly byte[] Whitening = LoraDemodulator.Whitening;

    private static int Mod(int a, int b) => ((a % b) + b) % b;
    private static byte Rev4(int d) => (byte)(((d & 1) << 3) | (((d >> 1) & 1) << 2) | (((d >> 2) & 1) << 1) | ((d >> 3) & 1));

    private static List<int> EncodeIds(byte[] payload, int sf, int cr, bool ldro, bool crc = true)
    {
        var n = 1 << sf; var len = payload.Length; var nib = new List<int>();
        int n0 = (len >> 4) & 0xF, n1 = len & 0xF, n2 = (cr << 1) | (crc ? 1 : 0);
        int B(int v, int k) => (v >> k) & 1;
        var c4 = B(n0, 3) ^ B(n0, 2) ^ B(n0, 1) ^ B(n0, 0);
        var c3 = B(n0, 3) ^ B(n1, 3) ^ B(n1, 2) ^ B(n1, 1) ^ B(n2, 0);
        var c2 = B(n0, 2) ^ B(n1, 3) ^ B(n1, 0) ^ B(n2, 3) ^ B(n2, 1);
        var c1 = B(n0, 1) ^ B(n1, 2) ^ B(n1, 0) ^ B(n2, 2) ^ B(n2, 1) ^ B(n2, 0);
        var c0 = B(n0, 0) ^ B(n1, 1) ^ B(n2, 3) ^ B(n2, 2) ^ B(n2, 1) ^ B(n2, 0);
        nib.Add(n0); nib.Add(n1); nib.Add(n2); nib.Add(c4); nib.Add((c3 << 3) | (c2 << 2) | (c1 << 1) | c0);
        for (var i = 0; i < len; i++) { var w = payload[i] ^ Whitening[i]; nib.Add(w & 0xF); nib.Add(w >> 4); }
        if (crc)
        {
            var c = (ushort)(LoraDemodulator.Crc16(payload, len - 2) ^ payload[len - 1] ^ (payload[len - 2] << 8));
            nib.Add(c & 0xF); nib.Add((c >> 4) & 0xF); nib.Add((c >> 8) & 0xF); nib.Add((c >> 12) & 0xF);
        }
        var ids = new List<int>(); var pos = 0; var first = true;
        while (pos < nib.Count)
        {
            var sfApp = first || ldro ? sf - 2 : sf; var cwLen = first ? 8 : cr + 4; var crApp = first ? 4 : cr;
            var rows = new int[sfApp];
            for (var i = 0; i < sfApp; i++)
            {
                var d = pos < nib.Count ? nib[pos++] : 0; var rev = Rev4(d);
                rows[i] = (crApp != 1 ? CwLut[rev] : CwLutCr5[rev]) >> (8 - cwLen);
            }
            for (var i = 0; i < cwLen; i++)
            {
                var s = 0;
                for (var j = 0; j < sfApp; j++) { var r = Mod(i - j - 1, sfApp); var bit = (rows[r] >> (cwLen - 1 - i)) & 1; s |= bit << (sfApp - 1 - j); }
                var v = s; v ^= v >> 1; v ^= v >> 2; v ^= v >> 4; v ^= v >> 8;
                var val = first || ldro ? v * 4 : v; ids.Add(Mod(val + 1, n));
            }
            first = false;
        }
        return ids;
    }

    private static Complex[] Chirp(int id, int sf, int os, bool down = false)
    {
        double n = 1 << sf; var len = (int)n * os; var c = new Complex[len]; var fold = (int)(n * os - id * os);
        for (var k = 0; k < len; k++)
        {
            var phase = k < fold ? 2 * Math.PI * (k * (double)k / (2 * n) / (os * os) + (id / n - 0.5) * k / os) : 2 * Math.PI * (k * (double)k / (2 * n) / (os * os) + (id / n - 1.5) * k / os);
            c[k] = down ? Complex.Conjugate(Complex.FromPolarCoordinates(1, phase)) : Complex.FromPolarCoordinates(1, phase);
        }
        return c;
    }

    /// <summary>A whole frame at <paramref name="os"/> samples per chip: preamble, sync word, 2.25 down chirps, payload.</summary>
    internal static List<Complex> BuildFrame(byte[] payload, int sf, int cr, int bw, int sync, int os, bool crc = true)
    {
        var ldro = (double)(1 << sf) * 1000.0 / bw > 16.0; var ids = EncodeIds(payload, sf, cr, ldro, crc); var sig = new List<Complex>();
        for (var i = 0; i < 8; i++) sig.AddRange(Chirp(0, sf, os));
        sig.AddRange(Chirp(((sync & 0xF0) >> 4) << 3, sf, os)); sig.AddRange(Chirp((sync & 0x0F) << 3, sf, os));
        var d = Chirp(0, sf, os, true); sig.AddRange(d); sig.AddRange(d); sig.AddRange(d.Take(d.Length / 4));
        foreach (var id in ids) sig.AddRange(Chirp(id, sf, os));
        return sig;
    }

    internal static float[] ToBand(List<Complex> frame, int os, int bw, double rate, double offsetHz, double cfoHz, double snrDb, int lead, int tail, Random rnd)
    {
        // frame is at os*bw; the tests use rate = os*bw exactly (no resampling) then mix to the channel offset
        var n = lead + frame.Count + tail; var iq = new float[2 * n]; var sigPower = 1.0; var noise = Math.Sqrt(sigPower / Math.Pow(10, snrDb / 10) / 2);
        for (var i = 0; i < n; i++)
        {
            var s = i >= lead && i < lead + frame.Count ? frame[i - lead] : Complex.Zero;
            var ph = 2 * Math.PI * (offsetHz + cfoHz) * i / rate; s *= Complex.FromPolarCoordinates(1, ph);
            double g1 = Gauss(rnd), g2 = Gauss(rnd);
            iq[2 * i] = (float)(0.3 * (s.Real + noise * g1)); iq[2 * i + 1] = (float)(0.3 * (s.Imaginary + noise * g2));
        }
        return iq;
    }

    internal static double Gauss(Random r) { var u1 = 1 - r.NextDouble(); var u2 = r.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }

    private static Action<string>? _trace; private static List<int>? _bins;
    private static List<LoraPacket> Decode(float[] iq, double rate, double center, double channel, int bw, int sf, int sync, int chunk = 1 << 16)
    {
        var rx = new LoraReceiver(rate, center, new[] { channel }, new[] { bw }, new[] { sf }, sync); rx.Trace = _trace; rx.DebugBins = _bins; var got = new List<LoraPacket>(); rx.PacketReceived += p => got.Add(p);
        for (var i = 0; i < iq.Length; i += chunk) rx.ProcessComplex(iq.AsSpan(i, Math.Min(chunk, iq.Length - i) & ~1));
        _trace = null; return got;
    }

    [Theory]
    [InlineData(7, 1)] [InlineData(7, 4)] [InlineData(8, 2)] [InlineData(9, 3)] [InlineData(10, 1)] [InlineData(11, 4)] [InlineData(12, 1)]
    public void RoundTrip_AcrossSpreadingFactorsAndCodingRates(int sf, int cr)
    {
        const int bw = 125000; const int os = 8; var rate = (double)bw * os; var rnd = new Random(sf * 10 + cr);
        var payload = new byte[20]; rnd.NextBytes(payload);
        var frame = BuildFrame(payload, sf, cr, bw, 0x34, os);
        var iq = ToBand(frame, os, bw, rate, 100e3, 0, 20, 5000, 20000, rnd);
        var got = Decode(iq, rate, 0, 100e3, bw, sf, 0x34);
        _out.WriteLine($"SF{sf} CR{cr}: {got.Count} packets");
        Assert.Single(got); Assert.True(got[0].CrcValid); Assert.Equal(payload, got[0].Payload); Assert.Equal(cr, got[0].CodingRate); Assert.Equal(0x34, got[0].SyncWord);
    }

    [Fact]
    public void RoundTrip_WithCarrierOffsetAndNoise()
    {
        const int bw = 125000; const int os = 8; var rate = (double)bw * os; var ok = 0; var total = 0;
        foreach (var cfo in new[] { -9000.0, -3300.0, 1700.0, 6200.0 })
            for (var rep = 0; rep < 3; rep++)
            {
                var rnd = new Random((int)cfo + rep); var payload = new byte[12 + rep]; rnd.NextBytes(payload);
                var iq = ToBand(BuildFrame(payload, 8, 1, bw, 0x12, os), os, bw, rate, -150e3, cfo, 8, 3000 + 111 * rep, 8000, rnd);
                var tag = $"{cfo}/{rep}"; _trace = l => _out.WriteLine($"   [{tag}] {l}"); var got = Decode(iq, rate, 868e6, 868e6 - 150e3, bw, 8, 0x12); total++;
                if (got.Count == 1 && got[0].CrcValid && got[0].Payload.SequenceEqual(payload)) ok++; else _out.WriteLine($"fail cfo {cfo} rep {rep}: {got.Count} packets {(got.Count > 0 ? Convert.ToHexString(got[0].Payload) + " crc=" + got[0].CrcValid : "")} expected {Convert.ToHexString(payload)}");
            }
        _out.WriteLine($"{ok}/{total}"); Assert.Equal(total, ok);
    }

    [Fact]
    public void RoundTrip_ChunkSizeDoesNotMatter()
    {
        const int bw = 125000; const int os = 8; var rate = (double)bw * os; var rnd = new Random(3); var payload = new byte[16]; rnd.NextBytes(payload);
        var iq = ToBand(BuildFrame(payload, 9, 2, bw, 0x34, os), os, bw, rate, 100e3, 2500, 10, 7000, 30000, rnd);
        _trace = l => _out.WriteLine("   A " + l); var a = Decode(iq, rate, 868e6, 868e6 + 100e3, bw, 9, 0x34, 1 << 10); _trace = l => _out.WriteLine("   B " + l); var b = Decode(iq, rate, 868e6, 868e6 + 100e3, bw, 9, 0x34, 1 << 18);
        _out.WriteLine($"{a.Count} / {b.Count}"); foreach (var p in a.Concat(b)) _out.WriteLine($"{Convert.ToHexString(p.Payload)} crc={p.CrcValid}"); _out.WriteLine(Convert.ToHexString(payload));
        Assert.Single(a); Assert.Single(b); Assert.Equal(a[0].Payload, b[0].Payload); Assert.Equal(payload, a[0].Payload);
    }

    [Fact]
    public void Noise_GivesNoPackets()
    {
        const int bw = 125000; var rate = 1e6; var rnd = new Random(1); var iq = new float[2 * 600000]; for (var i = 0; i < iq.Length; i++) iq[i] = (float)(0.3 * Gauss(rnd));
        Assert.Empty(Decode(iq, rate, 0, 100e3, bw, 7, 0));
    }

    [Fact]
    public void RealCapture_Sf7_Cr48_Reads_Deadbeef()
    {
        var path = Sample("lora", "usrp-868.1-sf7-cr4-bw125-crc-0.sigmf-data"); if (path == null) return;
        var b = File.ReadAllBytes(path); var iq = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, iq, 0, iq.Length * 4);
        var got = Decode(iq, 1e6, 868.0e6, 868.1e6, 125000, 7, 0);
        _out.WriteLine($"{got.Count} packets");
        foreach (var p in got) _out.WriteLine($"{Convert.ToHexString(p.Payload)} crc={p.CrcValid} sync=0x{p.SyncWord:X2} snr={p.SnrDb:0.0} cfo={p.Cfo:0.00} cr={p.CodingRate}");
        Assert.True(got.Count(p => p.CrcValid && p.Payload.SequenceEqual(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF })) >= 3);        // the reference receiver reads 3 of the 5 frames
        Assert.All(got.Where(p => p.CrcValid), p => Assert.Equal(0x34, p.SyncWord));
    }

    [Fact]
    public async Task Engine_Replay_Of_8BitCapture_Gives_ClassifiedFrames()
    {
        var path = Sample("lora", "usrp-868.1-sf7-cr4-bw125-crc-0.sigmf-data"); if (path == null) return;
        var b = File.ReadAllBytes(path); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, f.Length * 4);
        double peak = 0; foreach (var v in f) peak = Math.Max(peak, Math.Abs(v));
        var u8 = new byte[f.Length]; for (var i = 0; i < f.Length; i++) u8[i] = (byte)Math.Clamp(127.5 + f[i] / peak * 100, 0, 255);      // what a dongle would deliver
        var tmp = Path.Combine(Path.GetTempPath(), "lora_test.u8"); File.WriteAllBytes(tmp, u8);
        var engine = new SDRCrew.Web.Services.Lora.LoraEngine(); var frames = new List<SDRCrew.Web.Services.Lora.LoraFrame>(); engine.FrameReceived += fr => { lock (frames) frames.Add(fr); };
        try
        {
            var settings = new SDRCrew.Web.Services.Lora.LoraSettings { Preset = SDRCrew.Web.Services.Lora.LoraPreset.Custom, CustomFrequenciesMHz = "868.1", CustomSpreadingFactors = "7,8", CustomBandwidthsKHz = "125", CustomSyncWordHex = "0" };
            await engine.ReplayFileAsync(tmp, settings, 1_000_000, 868_000_000);
            lock (frames)
            {
                _out.WriteLine($"{frames.Count} frames");
                Assert.True(frames.Count >= 4); Assert.All(frames, fr => { Assert.True(fr.CrcValid); Assert.Equal(7, fr.SpreadingFactor); Assert.Equal(125000, fr.BandwidthHz); Assert.Equal("DEADBEEF", fr.PayloadHex); Assert.Equal(868.1, fr.FrequencyMHz!.Value, 3); });
            }
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

}

public class LoraSensitivity
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public LoraSensitivity(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static int Run(int sf, double snr, int runs)
    {
        var t = typeof(LoraNativeTests); var bf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        const int bw = 125000; const int os = 8; var rate = (double)bw * os; var ok = 0;
        for (var r = 0; r < runs; r++)
        {
            var rnd = new Random(sf * 100 + r); var payload = new byte[16]; rnd.NextBytes(payload);
            var frame = (List<Complex>)t.GetMethod("BuildFrame", bf)!.Invoke(null, new object[] { payload, sf, 1, bw, 0x34, os, true })!;
            var iq = (float[])t.GetMethod("ToBand", bf)!.Invoke(null, new object[] { frame, os, bw, rate, 100e3, (r - runs / 2) * 700.0, snr, 20000 + 37 * r, 40000, rnd })!;
            var rx = new LoraReceiver(rate, 868e6, new[] { 868e6 + 100e3 }, new[] { bw }, new[] { sf }, 0x34); var good = false; rx.PacketReceived += p => { if (p.CrcValid && p.Payload.SequenceEqual(payload)) good = true; };
            for (var i = 0; i < iq.Length; i += 1 << 16) rx.ProcessComplex(iq.AsSpan(i, Math.Min(1 << 16, iq.Length - i) & ~1));
            if (good) ok++;
        }
        return ok;
    }

    // per-sample SNR at 8x oversampling: the in-band SNR is 9 dB higher. Theoretical limits are about -7.5 dB (SF7), -12.5 dB (SF9), -20 dB (SF12).
    [Fact] public void Sf7_Reads_Down_To_Minus7dB() { var ok = Run(7, -16, 10); _out.WriteLine($"SF7 -7 dB in band: {ok}/10"); Assert.True(ok >= 8); }
    [Fact] public void Sf9_Reads_Down_To_Minus10dB() { var ok = Run(9, -19, 10); _out.WriteLine($"SF9 -10 dB in band: {ok}/10"); Assert.True(ok >= 8); }
    [Fact] public void Sf12_Reads_Down_To_Minus16dB() { var ok = Run(12, -25, 6); _out.WriteLine($"SF12 -16 dB in band: {ok}/6"); Assert.True(ok >= 5); }
}

public class LoraThroughput
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public LoraThroughput(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }
    [Fact] public void EightChannelsSixSpreadingFactors_RunFasterThanRealTime()
    {
        var dir = AppContext.BaseDirectory; string? path = null;
        for (var i = 0; i < 8 && dir != null && path == null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "lora", "usrp-868.1-sf7-cr4-bw125-crc-0.sigmf-data"); if (File.Exists(p)) path = p; }
        if (path == null) return;
        var b = File.ReadAllBytes(path); var iq = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, iq, 0, iq.Length * 4);
        var chans = Enumerable.Range(0, 8).Select(i => 867.1e6 + i * 200e3 + (i == 4 ? 0 : 0)).Append(868.1e6).ToArray();
        var rx = new LoraReceiver(1e6, 868.0e6, new[] { 868.1e6 }.Concat(new[] { 867.7e6, 867.8e6, 867.9e6, 868.0e6, 868.2e6, 868.3e6, 868.4e6 }), new[] { 125000 }, new[] { 7, 8, 9, 10, 11, 12 }, 0);
        var n = 0; rx.PacketReceived += p => { if (p.CrcValid) n++; };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < iq.Length; i += 1 << 16) rx.ProcessComplex(iq.AsSpan(i, Math.Min(1 << 16, iq.Length - i) & ~1));
        sw.Stop(); var secs = iq.Length / 2 / 1e6; _out.WriteLine($"{rx.ChannelCount} channels x 6 SF: {sw.Elapsed.TotalSeconds:0.00} s of CPU for {secs:0.00} s of signal, {n} frames");
        Assert.True(n >= 3); Assert.True(sw.Elapsed.TotalSeconds < secs, "slower than real time");
    }
}
