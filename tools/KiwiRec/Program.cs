using System.Text;
using SDRCrew.Web.Services.Kiwi;
using SDRCrew.Web.Services.Modes;

// KiwiRec: records a frequency from public KiwiSDR receivers near Italy/France and runs the STANAG 4285 decoder on each recording.
//   KiwiRec <kHz> <seconds> <stations> <outDir> [centerLat centerLon]
var kHz = double.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture);
var seconds = int.Parse(args[1]); var count = int.Parse(args[2]); var outDir = args[3];
double clat = args.Length > 5 ? double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 44, clon = args.Length > 5 ? double.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture) : 7;
Directory.CreateDirectory(outDir);
var list = await new KiwiDirectory().LoadAsync(false, CancellationToken.None);
var cand = list.Where(s => s.Latitude != null && s.FreeSlots > 0 && s.MinHz <= kHz * 1000 && s.MaxHz >= kHz * 1000 && !s.IsFlydog)
    .OrderBy(s => KiwiDirectory.DistanceKm(clat, clon, s.Latitude!.Value, s.Longitude!.Value)).Take(count * 3).ToList();
Console.WriteLine($"{list.Count} stazioni, {cand.Count} candidate");
var done = 0;
foreach (var st in cand)
{
    if (done >= count) break;
    var km = KiwiDirectory.DistanceKm(clat, clon, st.Latitude!.Value, st.Longitude!.Value);
    Console.WriteLine($"== {st.Name} ({st.Location}) {km:0} km {st.Url}");
    var pcm = new List<short>(); var rate = 12000; double smeter = -200;
    using var kc = new KiwiClient();
    kc.Audio += (a, s) => { lock (pcm) { pcm.AddRange(a); smeter = s; } };
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await kc.ConnectAsync(st.Url, "", kHz, "usb", 300, 3000, false, cts.Token);
        rate = kc.AudioSampleRateHz;
    }
    catch (Exception ex) { Console.WriteLine("  non connesso: " + ex.Message); continue; }
    await Task.Delay(seconds * 1000);
    short[] raw; lock (pcm) raw = pcm.ToArray();
    kc.Dispose();
    Console.WriteLine($"  {raw.Length / (double)rate:0.0} s a {rate} Hz, S {smeter:0} dBm");
    if (raw.Length < rate * 10) continue;
    // 12 kHz -> 8 kHz (windowed sinc, ratio 2/3)
    var outLen = (int)((long)raw.Length * 8000 / rate); var o = new short[outLen];
    var fc = 0.5 * 8000.0 / rate * 0.95; const int half = 24;
    for (var i = 0; i < outLen; i++)
    {
        var t = i * (double)rate / 8000; var c = (int)Math.Floor(t); double acc = 0;
        for (var k = c - half; k <= c + half; k++)
        {
            if (k < 0 || k >= raw.Length) continue;
            var x = k - t; var sinc = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
            acc += raw[k] * sinc * (0.5 + 0.5 * Math.Cos(Math.PI * x / (half + 1)));
        }
        o[i] = (short)Math.Clamp(acc, -32768, 32767);
    }
    var name = $"{kHz:0.0}_{st.Name.Where(char.IsLetterOrDigit).Aggregate("", (a, ch) => a + ch)}";
    var wav = Path.Combine(outDir, name + ".wav");
    using (var f = File.Create(wav))
    using (var w = new BinaryWriter(f))
    {
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + o.Length * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(8000); w.Write(16000); w.Write((short)2); w.Write((short)16); w.Write(Encoding.ASCII.GetBytes("data")); w.Write(o.Length * 2);
        foreach (var s in o) w.Write(s);
    }
    var dec = new Stanag4285Decoder(); long pos = 0; var text = new StringBuilder(); var lines = new List<string>();
    dec.Info += s => { if (lines.Count < 12 && (lines.Count == 0 || lines[^1] != s)) lines.Add($"[{pos / 8000.0:0}s] {s}"); };
    dec.Text += s => text.Append(s);
    for (pos = 0; pos < o.Length; pos += 800) dec.Feed(o.AsSpan((int)pos, (int)Math.Min(800, o.Length - pos)));
    foreach (var l in lines) Console.WriteLine("  " + l);
    var t2 = text.ToString().Replace("\r", "").Replace("\n", "|");
    Console.WriteLine($"  testo ({t2.Length}): {(t2.Length > 200 ? t2[..200] : t2)}");
    done++;
}
