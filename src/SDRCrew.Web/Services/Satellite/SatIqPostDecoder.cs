using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SDRCrew.Web.Services.Aprs;
using SDRCrew.Web.Services.Modes;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Native decoding of a narrow IQ recording (u8, 288 kS/s) of a satellite that has no SatDump pipeline (ISS, cubesats, amateur beacons):
    /// AX.25 packets at 1200 baud (AFSK, after an FM discriminator) and at 9600 baud (G3RUH), the telemetry bytes of those packets, and a
    /// CW beacon (the strongest carrier is moved to 700 Hz and fed to the CW decoder). Everything found is written as text.
    /// </summary>
    public static class SatIqPostDecoder
    {
        public const int Rate = 288_000;

        public sealed record Result(int Packets1200, int Packets9600, string CwText, string Report);

        /// <summary>Decodes <paramref name="cu8"/> and writes <c>packets.txt</c> / <c>cw.txt</c> into <paramref name="outDir"/>.</summary>
        public static Result Decode(string cu8, string outDir, int rate = Rate, Action<double>? progress = null, Action<byte[]>? onFrame = null)
        {
            Directory.CreateDirectory(outDir);
            var packets = new List<string>(); var seen = new HashSet<string>();
            var n1200 = 0; var n9600 = 0;
            void Add(string tag, byte[] f)
            {
                var text = Ax25Text.Describe(f);
                if (!seen.Add(text)) return;
                onFrame?.Invoke(f);
                packets.Add(tag + "  " + text);
                packets.AddRange(SatTelemetry.Describe(f));
                if (tag.StartsWith("1200")) n1200++; else n9600++;
            }

            var afsk = new AfskDemodulator(48_000);
            afsk.FrameDecoded += f => Add("1200", f);
            // other families on the same discriminator audio: AX.25 FSK at 9600/4800 and the GomSpace AX100 radios (CSP packets, telemetry from the built-in layouts)
            var nOther = 0; var seenCsp = new HashSet<string>();
            void AddCsp(string tag, byte[] d)
            {
                if (!seenCsp.Add(Convert.ToHexString(d))) return;
                nOther++; onFrame?.Invoke(d);
                packets.Add($"{tag}  CSP {d.Length} byte: {Convert.ToHexString(d.Take(24).ToArray())}");
                packets.AddRange(SatTelemetry.DescribeCsp(d));
            }
            var others = new List<Action<float[]>>(); var flushers = new List<Action>();
            Action<byte[], bool> FskHandler(int baud) => (f, _) => { var t = Ax25Text.Describe(f); if (seen.Add(t)) { nOther++; onFrame?.Invoke(f); packets.Add($"FSK {baud}  " + t); packets.AddRange(SatTelemetry.Describe(f)); } };
            foreach (var baud in new[] { 9600, 4800 })
            {
                var fsk = new FskPacketEnsemble(48_000, baud); fsk.OnFrame = FskHandler(baud);
                others.Add(a => fsk.Process(a));
                var ax = new Ax100AudioReceiver(48_000, baud); ax.OnFrame = (d, _) => AddCsp($"AX100 {baud}", d); others.Add(a => ax.Process(a));
                var axr = new Ax100RsAudioReceiver(48_000, baud); axr.OnFrame = (d, _) => AddCsp($"AX100-RS {baud}", d); others.Add(a => axr.Process(a));
            }
            var u482 = new U482cAudioReceiver(48_000); u482.OnFrame = (d, _) => AddCsp("U482C 4800", d); others.Add(a => u482.Process(a));
            var mbx = new MobitexAudioReceiver(48_000);
            mbx.OnFrame = (f, nx) =>
            {
                var key = "MBX" + f.Callsign + Convert.ToHexString(f.Data); if (!seenCsp.Add(key)) return;
                nOther++; onFrame?.Invoke(f.Data);
                packets.Add($"Mobitex{(nx ? "-NX" : "")}  {f.Callsign}{(f.CallsignOk ? "" : "?")}  {f.GoodBlocks}/{f.Blocks} blocchi, {f.Data.Length} byte: {Convert.ToHexString(f.Data.Take(24).ToArray())}");
            };
            others.Add(a => mbx.Process(a));
            flushers.Add(() => mbx.Flush());
            G3ruhDemodulator? g3 = rate % 32 == 0 ? new G3ruhDemodulator(rate, 0) : null;
            if (g3 != null) g3.FrameDecoded += f => Add("9600", f);

            // the same receivers a second time behind a front end that follows the signal and cuts the band to it: 9600 baud on an 8 kHz filter, 4800 baud on 4.5 kHz
            NarrowFskFrontEnd? narrow = NarrowFskFrontEnd.Supports(rate) ? new NarrowFskFrontEnd(rate, 8000, 4500) : null;
            var narrowBanks = new[] { new List<Action<float[]>>(), new List<Action<float[]>>() };
            if (narrow != null)
            {
                foreach (var (idx, baud) in new[] { (0, 9600), (1, 4800) })
                {
                    var fsk = new FskPacketEnsemble(48_000, baud); fsk.OnFrame = FskHandler(baud); narrowBanks[idx].Add(a => fsk.Process(a));
                    var ax = new Ax100AudioReceiver(48_000, baud); ax.OnFrame = (d, _) => AddCsp($"AX100 {baud}", d); narrowBanks[idx].Add(a => ax.Process(a));
                    var axr = new Ax100RsAudioReceiver(48_000, baud); axr.OnFrame = (d, _) => AddCsp($"AX100-RS {baud}", d); narrowBanks[idx].Add(a => axr.Process(a));
                }
                var u482n = new U482cAudioReceiver(48_000); u482n.OnFrame = (d, _) => AddCsp("U482C 4800", d); narrowBanks[1].Add(a => u482n.Process(a));
                narrow.OnAudio = (k, a) => Normalise(a, narrowBanks[k]);
            }

            var carrier = FindCarrier(cu8, rate);
            var cw = new CwDecoder(); var cwText = new StringBuilder();
            cw.Text += t => cwText.Append(t);
            var cwMix = new Mixer(rate, carrier == null ? 0 : carrier.Value - 700);

            var len = new FileInfo(cu8).Length;
            var buf = new byte[65536 * 2]; long done = 0;
            float pRe = 0, pIm = 0; var dec = 0; double acc = 0;
            var audio = new List<float>(4096);
            // CW chain state: two cascaded box averages bring 288 kS/s to 8 kS/s
            var cwPcm = new List<short>(4096); double cr = 0, ci = 0; var cn = 0;
            using var fs = File.OpenRead(cu8);
            int got;
            while ((got = fs.Read(buf, 0, buf.Length)) >= 2)
            {
                var frames = got / 2;
                if (g3 != null) g3.ProcessIq(got == buf.Length ? buf : buf.AsSpan(0, got).ToArray(), frames);
                narrow?.Push(buf, got);
                for (var i = 0; i < frames; i++)
                {
                    var re = (buf[i * 2] - 127.5f) / 127.5f; var im = (buf[i * 2 + 1] - 127.5f) / 127.5f;
                    // FM discriminator -> averaged down to 48 kS/s for the AFSK demodulator
                    var d = (float)Math.Atan2(re * pIm - im * pRe, re * pRe + im * pIm); pRe = re; pIm = im;
                    acc += d; dec++;
                    if (dec == rate / 48_000)
                    {
                        audio.Add((float)(acc / dec) * 2f); acc = 0; dec = 0;
                        if (audio.Count == 4096) { Flush(afsk, audio, others); }
                    }
                    if (carrier != null)
                    {
                        var (mr, mi) = cwMix.Next(re, im);
                        cr += mr; ci += mi; cn++;
                        if (cn == rate / 8000)
                        {
                            cwPcm.Add((short)Math.Clamp(cr / cn * 12000, -32000, 32000)); cr = ci = 0; cn = 0;
                            if (cwPcm.Count == 2000) { cw.Feed(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(cwPcm)); cwPcm.Clear(); }
                        }
                    }
                }
                done += got; progress?.Invoke((double)done / Math.Max(1, len));
            }
            Flush(afsk, audio, others); foreach (var fl in flushers) fl();
            narrow?.Finish();
            if (cwPcm.Count > 0) cw.Feed(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(cwPcm));
            cw.Dispose();

            // nothing of the other kinds in the recording: look for LoRa (the spreading factors and bandwidths of the satellites), the signal is a chirp and not a tone, so it does not show above
            var nLora = 0;
            if (packets.Count == 0 && rate >= 150_000)
            {
                try
                {
                    foreach (var fr in SatLoraDecoder.Decode(cu8, rate)) { nLora++; packets.Add(SatLoraDecoder.Describe(fr)); packets.AddRange(SatTelemetry.Describe(fr.Payload)); }
                }
                catch (Exception ex) { AppLog.Write("Satellite", "LoRa: " + ex.Message); }
            }
            var sb = new StringBuilder();
            if (packets.Count > 0) { File.WriteAllLines(Path.Combine(outDir, "packets.txt"), packets, Encoding.UTF8); }
            var cwClean = cwText.ToString().Trim();
            if (cwClean.Length >= 6 && carrier != null)
                File.WriteAllText(Path.Combine(outDir, "cw.txt"), string.Format(CultureInfo.InvariantCulture, "{0} {1:+0.0;-0.0} kHz\n\n{2}\n", Loc.T("Portante a", "Carrier at"), carrier.Value / 1000.0, cwClean), Encoding.UTF8);
            sb.Append(Loc.T($"{n1200} pacchetti a 1200 baud, {n9600} a 9600 baud", $"{n1200} packets at 1200 baud, {n9600} at 9600 baud"));
            if (nOther > 0) sb.Append(Loc.T($", {nOther} da FSK/AX100/U482C/Mobitex", $", {nOther} from FSK/AX100/U482C/Mobitex"));
            if (nLora > 0) sb.Append(Loc.T($", {nLora} LoRa", $", {nLora} LoRa"));
            if (carrier != null) sb.Append(Loc.T($"; portante a {carrier.Value / 1000.0:+0.0;-0.0} kHz", $"; carrier at {carrier.Value / 1000.0:+0.0;-0.0} kHz")).Append(cwClean.Length >= 6 ? Loc.T(", CW decodificato", ", CW decoded") : "");
            return new Result(n1200, n9600, cwClean, sb.ToString());
        }

        /// <summary>Takes out the DC term of the discriminator (the offset left over), brings the level to a fixed value and gives the audio to the receivers.</summary>
        private static void Normalise(float[] arr, List<Action<float[]>> receivers)
        {
            if (arr.Length == 0) return;
            var mean = arr.Average(); for (var i = 0; i < arr.Length; i++) arr[i] -= mean;
            var rms = Math.Sqrt(arr.Sum(x => (double)x * x) / arr.Length) + 1e-9; var g = (float)(0.3 / rms);
            for (var i = 0; i < arr.Length; i++) arr[i] *= g;
            foreach (var r in receivers) r(arr);
        }

        private static void Flush(AfskDemodulator a, List<float> audio, List<Action<float[]>> others)
        {
            if (audio.Count == 0) return;
            var arr = audio.ToArray(); audio.Clear();
            var mean = arr.Average(); for (var i = 0; i < arr.Length; i++) arr[i] -= mean;       // the Doppler offset is a DC term of the discriminator
            var rms = Math.Sqrt(arr.Sum(x => (double)x * x) / arr.Length) + 1e-9; var g = (float)(0.3 / rms);
            for (var i = 0; i < arr.Length; i++) arr[i] *= g;
            a.Process(arr);
            foreach (var o in others) o(arr);
        }

        private sealed class Mixer
        {
            private readonly double _step; private double _ph;
            public Mixer(int rate, double hz) { _step = -2 * Math.PI * hz / rate; }
            public (double, double) Next(double re, double im)
            {
                var c = Math.Cos(_ph); var s = Math.Sin(_ph); _ph += _step; if (_ph < -Math.PI) _ph += 2 * Math.PI;
                return (re * c - im * s, re * s + im * c);
            }
        }

        /// <summary>The strongest narrow carriers (Hz from the centre, dB over the floor) in the IQ file, strongest first, at most <paramref name="max"/>.</summary>
        public static List<(double Hz, double Db)> Peaks(string cu8, int rate, int max = 5)
        {
            const int N = 8192;
            var pow = new double[N]; var blocks = 0;
            using var fs = File.OpenRead(cu8);
            var raw = new byte[N * 2]; var re = new double[N]; var im = new double[N];
            while (blocks < 200 && fs.Read(raw, 0, raw.Length) == raw.Length)
            {
                for (var i = 0; i < N; i++)
                {
                    var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N);
                    re[i] = (raw[i * 2] - 127.5) / 127.5 * w; im[i] = (raw[i * 2 + 1] - 127.5) / 127.5 * w;
                }
                Fft(re, im);
                for (var i = 0; i < N; i++) pow[i] += re[i] * re[i] + im[i] * im[i];
                blocks++;
            }
            var res = new List<(double, double)>();
            if (blocks == 0) return res;
            var sorted = pow.OrderBy(x => x).ToArray(); var median = sorted[N / 2] + 1e-12;
            var hzPerBin = (double)rate / N; var used = new bool[N];
            foreach (var k in Enumerable.Range(0, N).OrderByDescending(i => pow[i]))
            {
                if (res.Count >= max) break;
                if (used[k]) continue;
                var db = 10 * Math.Log10(pow[k] / median);
                if (db < 8) break;
                var bin = k >= N / 2 ? k - N : k;
                res.Add((bin * hzPerBin, db));
                for (var d = -40; d <= 40; d++) used[((k + d) % N + N) % N] = true;
            }
            return res;
        }

        /// <summary>The strongest narrow carrier within ±60 kHz of the centre in the first seconds of the file, 12 dB or more over the floor; null if none.</summary>
        public static double? FindCarrier(string cu8, int rate)
        {
            const int N = 8192;
            var pow = new double[N];
            var blocks = 0;
            using var fs = File.OpenRead(cu8);
            var raw = new byte[N * 2];
            var re = new double[N]; var im = new double[N];
            while (blocks < 120 && fs.Read(raw, 0, raw.Length) == raw.Length)
            {
                for (var i = 0; i < N; i++)
                {
                    var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N);
                    re[i] = (raw[i * 2] - 127.5) / 127.5 * w; im[i] = (raw[i * 2 + 1] - 127.5) / 127.5 * w;
                }
                Fft(re, im);
                for (var i = 0; i < N; i++) pow[i] += re[i] * re[i] + im[i] * im[i];
                blocks++;
                fs.Seek(N * 2 * 3L, SeekOrigin.Current);
            }
            if (blocks == 0) return null;
            var hzPerBin = (double)rate / N;
            var span = (int)(60_000 / hzPerBin);
            var cand = new List<(int bin, double p)>();
            for (var k = -span; k <= span; k++) cand.Add((k, pow[((k % N) + N) % N]));
            var sorted = cand.Select(c => c.p).OrderBy(x => x).ToArray();
            var median = sorted[sorted.Length / 2] + 1e-12;
            var best = cand.OrderByDescending(c => c.p).First();
            if (10 * Math.Log10(best.p / median) < 12) return null;
            // parabolic refinement
            double p0 = pow[(((best.bin - 1) % N) + N) % N], p1 = best.p, p2 = pow[(((best.bin + 1) % N) + N) % N];
            var den = p0 - 2 * p1 + p2; var delta = Math.Abs(den) < 1e-18 ? 0 : 0.5 * (p0 - p2) / den;
            return (best.bin + delta) * hzPerBin;
        }

        internal static void Fft(double[] re, double[] im)
        {
            var n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                var bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
            }
            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = -2 * Math.PI / len; double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (var i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (var k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = i + k + len / 2;
                        var tr = re[b] * cr - im[b] * ci; var ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr; im[b] = im[a] - ti; re[a] += tr; im[a] += ti;
                        var ncr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = ncr;
                    }
                }
            }
        }
    }

    /// <summary>Plain text for an AX.25 frame: "SRC&gt;DEST[,VIA]: text", or the hex of a binary (telemetry) information field.</summary>
    public static class Ax25Text
    {
        public static string Describe(byte[] f)
        {
            static string Call(byte[] b, int o)
            {
                var c = new string(Enumerable.Range(0, 6).Select(i => (char)(b[o + i] >> 1)).ToArray()).Trim();
                var ssid = (b[o + 6] >> 1) & 0x0F;
                return ssid > 0 ? $"{c}-{ssid}" : c;
            }
            if (f.Length < 16) return BitConverter.ToString(f);
            var i = 0; var calls = new List<string>();
            while (i + 7 <= f.Length) { calls.Add(Call(f, i)); var last = (f[i + 6] & 1) != 0; i += 7; if (last) break; }
            var infoStart = i + 2;
            var head = calls.Count >= 2 ? $"{calls[1]}>{calls[0]}" + (calls.Count > 2 ? "," + string.Join(",", calls.Skip(2)) : "") : string.Join(",", calls);
            if (infoStart >= f.Length) return head;
            var info = f.AsSpan(infoStart).ToArray();
            var printable = info.Count(b => b >= 32 && b < 127) >= info.Length * 0.85;
            var body = printable ? new string(info.Select(b => b >= 32 && b < 127 ? (char)b : '.').ToArray())
                                 : Loc.T($"[binario {info.Length} byte] ", $"[binary {info.Length} bytes] ") + BitConverter.ToString(info.Take(24).ToArray()).Replace("-", " ") + (info.Length > 24 ? " …" : "");
            return head + ": " + body;
        }
    }
}
