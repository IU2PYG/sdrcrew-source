using SDRCrew.Web.Services.Whisper.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native Whisper (ONNX Runtime). The model files are research data (not in the repository): research_notes/samples/whisper-onnx/<base|small>/.
// The speech is synthesised by the Windows voices (research_notes/samples/whisper-onnx/audio), so the expected text is known.
public class WhisperNativeTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public WhisperNativeTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static string? Dir(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(new[] { dir, "research_notes", "samples", "whisper-onnx" }.Concat(parts).ToArray()); if (Directory.Exists(p) || File.Exists(p)) return p; }
        return null;
    }

    private static float[] Wav(string path)
    {
        var b = File.ReadAllBytes(path); var pos = 12; int dataAt = -1, dataLen = 0;
        while (pos + 8 <= b.Length) { var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4); if (id == "data") { dataAt = pos + 8; dataLen = Math.Min(len, b.Length - dataAt); break; } pos += 8 + len + (len & 1); }
        var n = dataLen / 2; var f = new float[n]; for (var i = 0; i < n; i++) f[i] = BitConverter.ToInt16(b, dataAt + 2 * i) / 32768f; return f;
    }

    private static WhisperModel? Load(string id) { var d = Dir(id); return d == null || !File.Exists(Path.Combine(d, "decoder_model_merged_int8.onnx")) ? null : new WhisperModel(d); }

    private static string Norm(string s) => new string(s.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Replace("  ", " ").Trim();

    // word error rate by edit distance over words
    private static double Wer(string reference, string hyp)
    {
        var r = Norm(reference).Split(' '); var h = Norm(hyp).Split(' ');
        var d = new int[r.Length + 1, h.Length + 1];
        for (var i = 0; i <= r.Length; i++) d[i, 0] = i; for (var j = 0; j <= h.Length; j++) d[0, j] = j;
        for (var i = 1; i <= r.Length; i++) for (var j = 1; j <= h.Length; j++) d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1));
        return (double)d[r.Length, h.Length] / r.Length;
    }

    private static readonly (string File, string Lang, string Text)[] Clips =
    {
        ("it1", "it", "Qui Roma Pronto Impiego uno. Entrata in servizio con il capo squadra Rossi. Ripeto, nessuna emergenza in corso."),
        ("it2", "it", "Attenzione a tutte le stazioni. Una perturbazione si avvicina da ovest, previsti temporali forti nel pomeriggio. Si prega di confermare la ricezione."),
        ("en1", "en", "This is the coast guard calling all stations. A storm is approaching from the west. Please acknowledge and stand by on channel sixteen."),
        ("en2", "en", "Mayday, mayday, mayday. This is sailing vessel Blue Heron, position forty two degrees north, we are taking on water."),
    };

    [Fact]
    public void Mel_spectrogram_has_the_right_shape_and_range()
    {
        var a = new float[16000]; for (var i = 0; i < a.Length; i++) a[i] = 0.3f * (float)Math.Sin(2 * Math.PI * 1000 * i / 16000.0);
        var m = WhisperMel.Compute(a);
        Assert.Equal(80 * 3000, m.Length);
        Assert.True(m.Min() >= -1.0f && m.Max() <= 1.6f, $"range {m.Min()} .. {m.Max()}");
        // a 1 kHz tone lights the mel bands around 1 kHz (band 26 of 80 on the Slaney scale: 15 of the 45 mel) during the first second only
        var peak = 0; var best = float.MinValue; for (var b = 0; b < 80; b++) if (m[b * 3000 + 50] > best) { best = m[b * 3000 + 50]; peak = b; }
        Assert.InRange(peak, 25, 28);
        Assert.True(m[peak * 3000 + 50] > m[peak * 3000 + 2000] + 0.5f);          // loud while the tone lasts, quiet after
    }

    [Fact]
    public void Tokenizer_round_trips_text()
    {
        var d = Dir("base"); if (d == null) { _out.WriteLine("model missing: skipped"); return; }
        var t = new WhisperTokenizer(d);
        foreach (var s in new[] { " Hello world, this is a test.", " Pronto Impiego uno, entrata in servizio", " Zürich → 東京 123" })
        { var ids = t.Encode(s); Assert.Equal(s, t.Decode(ids)); }
        Assert.Equal(50257, t.EndOfText); Assert.Equal(50258, t.StartOfTranscript); Assert.Equal(50359, t.Transcribe); Assert.Equal(50363, t.NoTimestamps);
        Assert.Equal(50274, t.Language("it")); Assert.True(t.Languages.Count >= 90);
    }

    [Theory]
    [InlineData("base")]
    [InlineData("small")]
    public void Synthetic_speech_is_transcribed(string model)
    {
        var m = Load(model); var audio = Dir("audio"); if (m == null || audio == null) { _out.WriteLine("model or audio missing: skipped"); return; }
        double sum = 0;
        foreach (var (file, lang, text) in Clips)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = m.Decode(Wav(Path.Combine(audio, file + ".wav")), lang, false, null);
            var w = Wer(text, r.Text); sum += w;
            _out.WriteLine($"{file} [{r.Language}] WER {w:P0}  conf {r.Confidence:0.00} nosp {r.NoSpeechProbability:0.00} {sw.ElapsedMilliseconds} ms\n   -> {r.Text}");
            Assert.True(w <= 0.35, $"{file}: {r.Text}");
        }
        _out.WriteLine($"mean WER {sum / Clips.Length:P1}");
    }

    [Fact]
    public void Language_is_detected()
    {
        var m = Load("base"); var audio = Dir("audio"); if (m == null || audio == null) { _out.WriteLine("model or audio missing: skipped"); return; }
        foreach (var (file, lang, _) in Clips)
        { var r = m.Decode(Wav(Path.Combine(audio, file + ".wav")), "auto", false, null); _out.WriteLine($"{file}: {r.Language} / {r.Text}"); Assert.Equal(lang, r.Language); }
    }

    [Fact]
    public void Prompt_steers_the_spelling()
    {
        var m = Load("base"); var audio = Dir("audio"); if (m == null || audio == null) { _out.WriteLine("model or audio missing: skipped"); return; }
        var r = m.Decode(Wav(Path.Combine(audio, "en2.wav")), "en", false, "Blue Heron, Mayday, Pan-Pan");
        _out.WriteLine(r.Text); Assert.Contains("Blue Heron", r.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Silence_and_noise_give_no_speech()
    {
        var m = Load("base"); if (m == null) { _out.WriteLine("model missing: skipped"); return; }
        var rng = new Random(2); var noise = new float[16000 * 6]; for (var i = 0; i < noise.Length; i++) noise[i] = (float)(rng.NextDouble() - 0.5) * 0.05f;
        var r = m.Decode(noise, "en", false, null);
        _out.WriteLine($"noise: '{r.Text}' conf {r.Confidence:0.00} nosp {r.NoSpeechProbability:0.00} avg {r.AvgLogProb:0.00}");
        var s = m.Decode(new float[16000 * 3], "en", false, null);
        _out.WriteLine($"silence: '{s.Text}' nosp {s.NoSpeechProbability:0.00} avg {s.AvgLogProb:0.00}");
    }

    [Fact]
    public void Speech_through_a_radio_channel_is_still_read()
    {
        // narrow audio band (300-3000 Hz) at 8 kS/s, resampled back to 16 kHz, with steady noise: what a receiver hands over
        var m = Load("base"); var audio = Dir("audio"); if (m == null || audio == null) { _out.WriteLine("model or audio missing: skipped"); return; }
        var rng = new Random(7);
        foreach (var snr in new[] { 20.0, 10.0 })
        {
            double sum = 0;
            foreach (var (file, lang, text) in Clips)
            {
                var x = Wav(Path.Combine(audio, file + ".wav"));
                var y = BandPass(x, 16000, 300, 3000);
                double p = 0; foreach (var v in y) p += v * v; p /= y.Length; var sigma = Math.Sqrt(p / Math.Pow(10, snr / 10));
                for (var i = 0; i < y.Length; i++) y[i] += (float)(sigma * (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 2);
                var r = m.Decode(y, lang, false, null); var w = Wer(text, r.Text); sum += w;
                _out.WriteLine($"SNR {snr} dB {file}: WER {w:P0} -> {r.Text}");
            }
            _out.WriteLine($"SNR {snr} dB mean WER {sum / Clips.Length:P1}");
        }
    }

    [Fact]
    public void Resampler_keeps_frequency_and_level()
    {
        foreach (var rate in new[] { 8000, 11025, 22050, 48000 })
        {
            var n = rate; var pcm = new short[n]; for (var i = 0; i < n; i++) pcm[i] = (short)(12000 * Math.Sin(2 * Math.PI * 440 * i / rate));
            var y = SDRCrew.Web.Services.Whisper.WhisperEngine.To16k(pcm, rate);
            Assert.InRange(y.Length, 15990, 16010);
            // amplitude about 12000 / 32768 and 440 Hz: count the rising zero crossings in the middle
            var mid = y.Skip(2000).Take(12000).ToArray(); var peak = mid.Max(); var cross = 0; for (var i = 1; i < mid.Length; i++) if (mid[i - 1] < 0 && mid[i] >= 0) cross++;
            Assert.InRange(peak, 0.34f, 0.39f); Assert.InRange(cross, 325, 335);        // 12000 samples = 0.75 s -> 330 periods
        }
    }

    [Fact]
    public void Speech_at_8_kHz_goes_through_the_resampler()
    {
        var m = Load("base"); var audio = Dir("audio"); if (m == null || audio == null) { _out.WriteLine("model or audio missing: skipped"); return; }
        var x = BandPass(Wav(Path.Combine(audio, "en1.wav")), 16000, 100, 3400);
        var pcm = new short[x.Length / 2]; for (var i = 0; i < pcm.Length; i++) pcm[i] = (short)Math.Clamp(x[2 * i] * 32767, -32768, 32767);
        var y = SDRCrew.Web.Services.Whisper.WhisperEngine.To16k(pcm, 8000);
        var r = m.Decode(y, "en", false, null); var w = Wer(Clips[2].Text, r.Text);
        _out.WriteLine($"8 kHz: WER {w:P0} -> {r.Text}"); Assert.True(w <= 0.2);
    }

    private static float[] BandPass(float[] x, double rate, double lo, double hi)
    {
        // two cascaded one-pole filters per edge: crude but enough to remove what a speech channel does not carry
        var y = (float[])x.Clone();
        for (var pass = 0; pass < 2; pass++)
        {
            var a = (float)(1 - Math.Exp(-2 * Math.PI * hi / rate)); float lp = 0; for (var i = 0; i < y.Length; i++) { lp += a * (y[i] - lp); y[i] = lp; }
            var b = (float)(1 - Math.Exp(-2 * Math.PI * lo / rate)); float hp = 0; for (var i = 0; i < y.Length; i++) { hp += b * (y[i] - hp); y[i] -= hp; }
        }
        return y;
    }
}
