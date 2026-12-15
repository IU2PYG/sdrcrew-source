using SDRCrew.Web.Services.Ftx;

// Synthetic FT8 slot with a Doppler drift: decoded as it is, then after DopplerCorrector.
const int rate = 12000;
var payload = FtxMessage.PackStandard("CQ", "IU2PYG", "JN45");
var tones = FtxCodec.Tones(payload, FtxProtocol.Ft8);
double Sig(double f0, Func<double, double> drift, int seed, double snrDb, out float[] audio)
{
    var n = rate * 15; var x = new double[n]; double ph = 0, dph = 0; var sym = 0.16; var t0 = 0.5;
    for (var i = 0; i < n; i++)
    {
        var t = i / (double)rate; var s = (int)((t - t0) / sym); double f = 0;
        if (s >= 0 && s < 79) f = f0 + 6.25 * tones[s];
        dph += 2 * Math.PI * drift(t) / rate;                           // drift phase
        ph += 2 * Math.PI * f / rate;
        x[i] = s >= 0 && s < 79 ? Math.Sin(ph + dph) : 0;
    }
    var rng = new Random(seed); var sigma = Math.Sqrt(0.5 / Math.Pow(10, snrDb / 10) * 6000 / 2500);   // signal power 0.5
    audio = new float[n]; for (var i = 0; i < n; i++) { double g = Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble()); audio[i] = (float)(x[i] * 0.5 + g * sigma * 0.5); }
    return 0;
}
var dec = new FtxDecoder(FtxProtocol.Ft8, rate);
Console.WriteLine("deriva totale su 15 s | SNR | senza correzione | con correzione  (decodifiche giuste su 4 prove)");
foreach (var snr in new[] { -5.0, -12.0 })
foreach (var total in new[] { 0.0, 15, 30, 60, 120, 240 })
{
    int plain = 0, fixedN = 0;
    for (var seed = 1; seed <= 4; seed++)
    {
        var drift = DopplerCorrector.Linear(0, total, 15);
        Sig(1000 + seed * 90, drift, seed, snr, out var a);
        if (dec.Decode(a).Any(d => d.Text.Contains("IU2PYG"))) plain++;
        var c = DopplerCorrector.Correct(a, rate, drift);
        if (dec.Decode(c).Any(d => d.Text.Contains("IU2PYG"))) fixedN++;
    }
    Console.WriteLine($"{total,6} Hz ({total / 15:0.0} Hz/s) | {snr,5} dB | {plain}/4 | {fixedN}/4");
}
