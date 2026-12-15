using System.Diagnostics;
using SDRCrew.Web.Services;

// Synthetic FM stations with RDS, run through the real RdsDecoder, to measure how robust the decoding is without a radio.
//   rds-selftest [seconds=40] [scenarios filter, e.g. stereo,mono]
// The signal is built the way a broadcast transmitter does it (composite = audio + 19 kHz pilot + RDS BPSK at 57 kHz, FM 75 kHz deviation),
// sampled at the RTL-SDR rate (2.048 MS/s), noise added in the channel, then quantised to unsigned 8 bit like the dongle delivers it.
if (args.Length > 0 && args[0] == "live")
{
    // rds-selftest live <MHz,MHz,...> [seconds=20]: real FM stations from the dongle, old and new decoder on the very same IQ
    var freqs = args[1].Split(',').Select(f => double.Parse(f, System.Globalization.CultureInfo.InvariantCulture));
    var secs = args.Length > 2 ? int.Parse(args[2]) : 20;
    var port = await RtlTcpHub.Instance.EnsureAsync(0);
    foreach (var mhz in freqs)
    {
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
        var st = client.GetStream();
        var hdr = new byte[12]; await ReadFull(st, hdr);
        void Cmd(byte c, long v) { st.Write(new byte[] { c, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }, 0, 5); }
        Cmd(0x02, 2_048_000); Cmd(0x05, 76); Cmd(0x01, (long)(mhz * 1e6)); Cmd(0x03, 1); Cmd(0x04, 300);
        var dn = new RdsDecoder(); 
        var buf = new byte[32768]; var total = 0L; double firstNew = -1;
        var t0 = DateTime.UtcNow;
        while ((DateTime.UtcNow - t0).TotalSeconds < secs)
        {
            await ReadFull(st, buf);
            dn.Process(buf, buf.Length / 2); total += buf.Length / 2;
            var el = total / 2048000.0;
            if (firstNew < 0 && dn.StationName.Length == 8 && !dn.StationName.Contains(' ')) firstNew = el;
        }
        double Pct(int ok, int bad) => 100.0 * ok / Math.Max(1, ok + bad);
        Console.WriteLine($"{mhz,6:F1} MHz  blocks {Pct(dn.BlocksOk, dn.BlocksFailed),3:F0}% ({dn.BlocksOk}/{dn.BlocksFailed}) PI {dn.PiCode} PS '{dn.StationName}' ({(firstNew >= 0 ? firstNew.ToString("F1") + " s" : "-")}) RT '{dn.RadioText}'");
    }
    RtlTcpHub.Instance.ShutdownAll();
    return;
}
static async Task ReadFull(System.Net.Sockets.NetworkStream st, byte[] b)
{
    var o = 0; while (o < b.Length) { var n = await st.ReadAsync(b, o, b.Length - o); if (n <= 0) throw new EndOfStreamException(); o += n; }
}
var seconds = args.Length > 0 ? int.Parse(args[0]) : 40;
var filter = args.Length > 1 ? args[1] : "";
const int Fs = 2_048_000;
const string Ps = "RADIOTST";
const string Rt = "SDRCrew RDS test: the quick brown fox jumps over the lazy dog";

// scenario: name, pilot present, carrier-to-noise in the 2.048 MHz capture (dB), RDS injection, rds carrier offset Hz, audio level
var scenarios = new (string name, bool pilot, double cnDb, double inj, double offHz, double audio)[]
{
    ("stereo strong   ", true, 40, 0.04, 0, 0.45),
    ("stereo good     ", true, 32, 0.04, 0, 0.45),
    ("stereo medium   ", true, 28, 0.04, 0, 0.45),
    ("stereo weak     ", true, 25, 0.04, 0, 0.45),
    ("stereo poor     ", true, 22, 0.04, 0, 0.45),
    ("stereo low-inj  ", true, 30, 0.015, 0, 0.45),
    ("limit 12dB      ", true, 12, 0.04, 0, 0.45),
    ("limit 10dB      ", true, 10, 0.04, 0, 0.45),
    ("limit 8dB       ", true, 8, 0.04, 0, 0.45),
    ("limit 6dB       ", true, 6, 0.04, 0, 0.45),
    ("stereo hard 20dB", true, 20, 0.04, 0, 0.45),
    ("stereo hard 18dB", true, 18, 0.04, 0, 0.45),
    ("stereo hard 16dB", true, 16, 0.04, 0, 0.45),
    ("stereo inj 1%   ", true, 30, 0.01, 0, 0.45),
    ("stereo loud     ", true, 30, 0.04, 0, 0.9),
    ("mono strong     ", false, 40, 0.04, 0.4, 0.45),
    ("mono medium     ", false, 28, 0.04, 0.4, 0.45),
    ("mono weak       ", false, 25, 0.04, 0.4, 0.45),
};

Console.WriteLine($"{"scenario",-18} {"first PS",9} {"PS ok",6} {"RT ok",6} {"blocks ok",10} {"failed",8} {"ok %",5}  PI");
foreach (var sc in scenarios)
{
    if (filter.Length > 0 && !filter.Split(',').Any(f => sc.name.Contains(f))) continue;
    var rng = new Random(12345);
    var bits = BuildBits(seconds);
    var dec = new RdsDecoder();
    double firstPs = -1, firstRt = -1, syncNew = -1, partNew = -1;
    var chunk = new byte[16384 * 2];
    var phaseFm = 0.0;
    double lpAudio = 0;
    var tones = new double[16]; var toneAmp = new double[16]; var toneRng = new double[16];
    for (var k = 0; k < 16; k++) { tones[k] = 150 * Math.Pow(14000.0 / 150, k / 15.0) * (1 + 0.03 * k); toneAmp[k] = 0.22 / Math.Sqrt(1 + k * 0.4); toneRng[k] = rng.NextDouble() * 6.28; }
    long n = 0;
    var total = (long)seconds * Fs;
    var noiseSigma = Math.Sqrt(0.5 / Math.Pow(10, sc.cnDb / 10.0)); // per I and Q component, carrier amplitude 1
    var gain = 100.0; // carrier amplitude in ADC counts (a typical RTL level, 8-bit quantisation noise included)
    var bitIdx = 0; var bitSample = 0; var prevDiff = 0; var biphase = new double[2];
    const double bitRate = 1187.5; var samplesPerBit = Fs / bitRate;
    var nextBitAt = 0.0;
    int curBit = 0;
    while (n < total)
    {
        var m = (int)Math.Min(16384, total - n);
        for (var i = 0; i < m; i++, n++)
        {
            var t = n / (double)Fs;
            // --- RDS baseband: differential + biphase (Manchester with half-sine pulses) ---
            if (n >= nextBitAt)
            {
                var d = bits[bitIdx % bits.Length]; bitIdx++;
                prevDiff ^= d; curBit = prevDiff;
                nextBitAt += samplesPerBit; bitSample = 0;
            }
            var frac = 1 - (nextBitAt - n) / samplesPerBit; // 0..1 inside the bit
            var half = frac < 0.5 ? frac * 2 : (frac - 0.5) * 2;
            var pulse = Math.Sin(Math.PI * half) * (frac < 0.5 ? 1 : -1) * (curBit == 1 ? 1 : -1);
            var carrier = Math.Sin(2 * Math.PI * (57000 + sc.offHz) * t + 0.6);
            var rds = sc.inj * pulse * carrier * 1.0;
            // --- audio: coloured noise, 15 kHz-ish ---
            // programme audio: a bunch of tones between 150 Hz and 14 kHz with slowly wandering levels (limited to 15 kHz like a real
            // broadcast signal; wideband noise here would bury the 57 kHz subcarrier)
            var audioSum = 0.0;
            for (var k = 0; k < tones.Length; k++) audioSum += toneAmp[k] * (0.6 + 0.4 * Math.Sin(2 * Math.PI * (0.3 + 0.17 * k) * t)) * Math.Sin(2 * Math.PI * tones[k] * t + toneRng[k]);
            var audio = sc.audio * Math.Clamp(audioSum, -1, 1);
            var pilot = sc.pilot ? 0.09 * Math.Sin(2 * Math.PI * 19000 * t) : 0;
            var comp = audio + pilot + rds;
            phaseFm += 2 * Math.PI * 75000 * comp / Fs;
            var iR = Math.Cos(phaseFm) + noiseSigma * Gauss(rng);
            var qR = Math.Sin(phaseFm) + noiseSigma * Gauss(rng);
            chunk[i * 2] = (byte)Math.Clamp(Math.Round(127.5 + gain * iR), 0, 255);
            chunk[i * 2 + 1] = (byte)Math.Clamp(Math.Round(127.5 + gain * qR), 0, 255);
        }
        dec.Process(chunk, m);
        var now = n / (double)Fs;
        if (firstPs < 0 && dec.StationName == Ps) firstPs = now;
        if (firstRt < 0 && dec.RadioText == Rt) firstRt = now;
        if (syncNew < 0 && dec.IsBitSynced) syncNew = now;
        if (partNew < 0 && dec.StationName.Trim().Length > 0) partNew = now;
    }
    var okPct = 100.0 * dec.BlocksOk / Math.Max(1, dec.BlocksOk + dec.BlocksFailed);
    Console.WriteLine($"   sync {syncNew:F2} s, first PS characters {partNew:F2} s");
    Console.WriteLine($"{sc.name,-18} {(firstPs >= 0 ? firstPs.ToString("F1") + " s" : "never"),9} {(dec.StationName == Ps ? "yes" : "NO"),6} {(dec.RadioText == Rt ? "yes" : "NO"),6} {dec.BlocksOk,10} {dec.BlocksFailed,8} {okPct,5:F0}  {dec.PiCode} '{dec.StationName}'");
}

static double Gauss(Random r)
{
    var u1 = 1.0 - r.NextDouble(); var u2 = r.NextDouble();
    return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
}

// ---- RDS group encoder (EN 50067): 4 blocks x (16 data + 10 check) ----
static int Crc10(ulong bits, int bitCount)
{
    const int poly = 0x1B9; var reg = 0;
    for (var i = bitCount - 1; i >= 0; i--)
    {
        var bit = (int)((bits >> i) & 1); var msb = (reg >> 9) & 1;
        reg = ((reg << 1) | bit) & 0x3FF; if (msb == 1) reg ^= poly;
    }
    return reg;
}
static int[] BuildBits(int seconds)
{
    var offsets = new[] { 0x0FC, 0x198, 0x168, 0x1B4 };
    var bits = new List<int>();
    const ushort pi = 0x5201;
    var groups = new List<ushort[]>();
    for (var rtSeg = 0; rtSeg < 16; rtSeg++)
    {
        if (rtSeg % 4 == 0) { var a = rtSeg / 4; groups.Add(Group0A(pi, a)); }
        var text = Rt.PadRight(64);
        var s = text.Substring(rtSeg * 4, 4);
        groups.Add(new ushort[] { pi, (ushort)((2 << 12) | (0 << 11) | 0x0400 | 0 << 4 | rtSeg), (ushort)((s[0] << 8) | s[1]), (ushort)((s[2] << 8) | s[3]) });
        groups.Add(Group0A(pi, rtSeg % 4));
    }
    var need = (int)(seconds * 11.4) + 8;
    for (var g = 0; g < need; g++)
        foreach (var blocks in new[] { groups[g % groups.Count] })
            for (var b = 0; b < 4; b++)
            {
                var data = blocks[b];
                var r = Crc10((ulong)data << 10, 26);
                var check = r ^ Crc10((ulong)offsets[b], 10) ^ Crc10(0, 10); // placeholder, replaced below
                var word = ((ulong)data << 10) | (uint)(Crc10((ulong)data << 10, 26) ^ offsets[b]);
                for (var i = 25; i >= 0; i--) bits.Add((int)((word >> i) & 1));
            }
    return bits.ToArray();
}
static ushort[] Group0A(ushort pi, int addr)
{
    var ps = Ps;
    return new ushort[] { pi, (ushort)((0 << 12) | 0x0400 | addr), 0xE0E0, (ushort)((ps[addr * 2] << 8) | ps[addr * 2 + 1]) };
}
