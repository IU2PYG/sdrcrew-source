using SDRCrew.Web.Services.Satellite;

// AhrptBench [esN0Db=12] [freqOffsetHz=15000] [fs=3000000] [frames=900]   SIMULATED ONLY: own MetOp-AHRPT-like transmitter (AVHRR packets on VC 9, M_PDU, VCDU 892,
// RS 4 x (255,223), randomizer, ASM, conv 1/2, QPSK 2.333 Msym/s, RRC 0.5) -> noise + carrier offset -> cu8 file -> AhrptNative.DecodeCu8.
var inv = System.Globalization.CultureInfo.InvariantCulture;
var esn0 = args.Length > 0 ? double.Parse(args[0], inv) : 12; var foff = args.Length > 1 ? double.Parse(args[1], inv) : 15000;
var fs = args.Length > 2 ? double.Parse(args[2], inv) : 3_000_000; var nFrames = args.Length > 3 ? int.Parse(args[3]) : 900;
const double Baud = 2_333_333; var rnd = new Random(5);

// scene: 5 channels with different patterns, 10-bit values
byte[] Packet(int line, bool a3)
{
    var pl = new byte[12960]; var bits = new byte[12944 * 8];
    void W(int k, int v) { for (var b = 0; b < 10; b++) bits[k * 10 + b] = (byte)((v >> (9 - b)) & 1); }
    for (var p = 0; p < 2048; p++) for (var c = 0; c < 5; c++)
        W(55 + 5 * p + c, Math.Clamp((int)(512 + 400 * Math.Sin((p + 7 * c) / 90.0) * Math.Cos((line + 20 * c) / 25.0)), 0, 1023));
    for (var k = 0; k < 12944; k++) { byte x = 0; for (var b = 0; b < 8; b++) x = (byte)((x << 1) | bits[k * 8 + b]); pl[14 + k] = x; }
    var pk = new byte[6 + pl.Length]; var apid = a3 ? 103 : 104; pk[0] = (byte)(0x08 | (apid >> 8)); pk[1] = (byte)apid; pk[2] = 0xC0; pk[3] = (byte)line;
    pk[4] = (byte)((pl.Length - 1) >> 8); pk[5] = (byte)((pl.Length - 1) & 255); Array.Copy(pl, 0, pk, 6, pl.Length); return pk;
}
var stream = new List<byte>(); var starts = new List<int>();
for (var l = 0; stream.Count < nFrames * 882; l++) { starts.Add(stream.Count); stream.AddRange(Packet(l, l % 2 == 0)); }
var rs = new Ccsds.ReedSolomon(); var bitsAll = new List<byte>(); var cnt = 0;
for (var fr = 0; fr < nFrames; fr++)
{
    var v = new byte[892]; var z0 = fr * 882; var vc = 9;
    var w = (1 << 14) | (0x2B << 6) | vc; v[0] = (byte)(w >> 8); v[1] = (byte)w; v[2] = (byte)(cnt >> 16); v[3] = (byte)(cnt >> 8); v[4] = (byte)cnt; cnt++;
    var fhp = 0x7FF; foreach (var s in starts) if (s >= z0 && s < z0 + 882) { fhp = s - z0; break; }
    v[8] = (byte)(fhp >> 8); v[9] = (byte)fhp;
    for (var k = 0; k < 882; k++) v[10 + k] = z0 + k < stream.Count ? stream[z0 + k] : (byte)0;
    var body = new byte[1020];
    for (var c = 0; c < 4; c++) { var d = new byte[223]; for (var i = 0; i < 223; i++) d[i] = v[i * 4 + c]; var cw = rs.Encode(d); for (var i = 0; i < 255; i++) body[i * 4 + c] = cw[i]; }
    Ccsds.Randomize(body);
    var all = new byte[1024]; all[0] = 0x1A; all[1] = 0xCF; all[2] = 0xFC; all[3] = 0x1D; Array.Copy(body, 0, all, 4, 1020);
    foreach (var b in all) for (var k = 7; k >= 0; k--) bitsAll.Add((byte)((b >> k) & 1));
}
var sym = Ccsds.Conv.Encode(bitsAll.ToArray()); var nsym = sym.Length / 2;
Console.WriteLine($"{nFrames} VCDU, {nsym} simboli QPSK, durata {nsym / Baud:0.0} s");
// pulse shaping at fs
var nOut = (int)(nsym / Baud * fs); var I = new float[nOut]; var Q = new float[nOut]; const double Beta = 0.5; const int Span = 8;
double Rrc(double t)
{
    if (Math.Abs(t) < 1e-9) return 1 - Beta + 4 * Beta / Math.PI;
    if (Math.Abs(Math.Abs(4 * Beta * t) - 1) < 1e-9) return Beta / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * Beta)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * Beta)));
    return (Math.Sin(Math.PI * t * (1 - Beta)) + 4 * Beta * t * Math.Cos(Math.PI * t * (1 + Beta))) / (Math.PI * t * (1 - Math.Pow(4 * Beta * t, 2)));
}
var tx0 = 0.37; // symbol-clock offset in symbols
for (var n = 0; n < nOut; n++)
{
    var t = n * Baud / fs - tx0; var k0 = (int)Math.Floor(t); double ar = 0, ai = 0;
    for (var k = k0 - Span; k <= k0 + Span; k++) { if (k < 0 || k >= nsym) continue; var r = Rrc(t - k); ar += (sym[2 * k] == 0 ? 1 : -1) * r; ai += (sym[2 * k + 1] == 0 ? 1 : -1) * r; }
    I[n] = (float)ar; Q[n] = (float)ai;
}
double pw = 0; for (var n = 0; n < nOut; n++) pw += I[n] * I[n] + Q[n] * Q[n]; pw /= nOut;       // per-sample power; Es = pw * (fs/baud)
var esPerSample = pw; var sigma = Math.Sqrt(esPerSample * (Baud / fs) / (2 * Math.Pow(10, esn0 / 10)) * (fs / Baud) * (Baud / fs) * (fs / Baud));
sigma = Math.Sqrt(pw * (fs / Baud) / Math.Pow(10, esn0 / 10) / 2);        // noise per rail over the whole fs band for the requested Es/N0
var gain = 0.25 / Math.Sqrt(pw + 2 * sigma * sigma);
var raw = new byte[nOut * 2]; double ph = 0.7;
double Gauss() { var u1 = 1 - rnd.NextDouble(); var u2 = rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
for (var n = 0; n < nOut; n++)
{
    var c = Math.Cos(ph); var s = Math.Sin(ph); ph += 2 * Math.PI * foff / fs;
    var re = (I[n] * c - Q[n] * s) + sigma * Gauss(); var im = (I[n] * s + Q[n] * c) + sigma * Gauss();
    raw[2 * n] = (byte)Math.Clamp(127.5 + 127.5 * gain * re * 3, 0, 255); raw[2 * n + 1] = (byte)Math.Clamp(127.5 + 127.5 * gain * im * 3, 0, 255);
}
var tmp = Path.Combine(Path.GetTempPath(), "ahrpt_sim.cu8"); File.WriteAllBytes(tmp, raw);
var outDir = Path.Combine(Path.GetTempPath(), "ahrpt_sim_out"); if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
if (Environment.GetEnvironmentVariable("AHRPT_DEBUG") == "1")
{
    var nn = (int)(fs * 0.5); var di = new float[nn]; var dq = new float[nn]; for (var k = 0; k < nn; k++) { di[k] = (raw[2 * k] - 127.5f) / 127.5f; dq[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
    foreach (var sg in new[] { 1.0, -1.0 })
    {
        AhrptNative.TimingSign = sg; var so = AhrptNative.Demodulate(di, dq, fs, Baud);
        double m = 0, v = 0; var c = 0; for (var k = 20000; k < so.Length; k += 1) { m += Math.Abs(so[k]); c++; } m /= c; for (var k = 20000; k < so.Length; k++) v += Math.Pow(Math.Abs(so[k]) - m, 2); v /= c;
        Console.WriteLine($"sign {sg}: mean|x| {m:0.000}, std of |x| {Math.Sqrt(v):0.000}, n {so.Length}");
    }
    AhrptNative.TimingSign = -1;
}
var res = AhrptNative.DecodeCu8(tmp, fs, outDir, Baud, 3, null, Console.WriteLine);
Console.WriteLine($"VCDU {res.Vcdus} (inviati {nFrames}), pacchetti {res.Packets}, righe AVHRR {res.AvhrrLines}, immagini: {string.Join(", ", res.Images.Select(Path.GetFileName))}");
Console.WriteLine("Cartella: " + outDir);
