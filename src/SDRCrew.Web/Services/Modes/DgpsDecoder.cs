using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Marine DGPS radiobeacon (283.5-325 kHz, MSK 50/100/200 bit/s) heard as an SSB audio tone, RTCM SC-104 version 2 messages
    /// (ITU-R M.823): 30-bit words with the GPS parity, header of two words (preamble 01100110, type, station, Z-count, length, health).
    /// The receiver looks for the carrier and the bit rate by trying them and keeping the one that gives valid parity words and headers,
    /// demodulates with a frequency discriminator integrated over a bit, follows the bit timing and prints the messages: type 1/9
    /// corrections, 3 (reference station position), 5, 7 (beacon almanac), 16 (text).
    /// </summary>
    public sealed class DgpsDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int Sps = 8;                                  // decimated samples per bit
        public event Action<string>? Text;
        public event Action<string>? Info;
        public Action<string>? Trace;
        public void Dispose() { }

        private static readonly int[] Rates = { 100, 200, 50 };

        // ---- parity (GPS scheme) ---------------------------------------------------------------------------------------------------
        private static readonly int[] PMask = BuildMasks();
        private static int[] BuildMasks()
        {
            int M(params int[] d) { var m = 0; foreach (var i in d) m |= 1 << (24 - i); return m; }
            return new[]
            {
                M(1,2,3,5,6,10,11,12,13,14,17,18,20,23),
                M(2,3,4,6,7,11,12,13,14,15,18,19,21,24),
                M(1,3,4,5,7,8,12,13,14,15,16,19,20,22),
                M(2,4,5,6,8,9,13,14,15,16,17,20,21,23),
                M(1,3,5,6,7,9,10,14,15,16,17,18,21,22,24),
                M(3,5,6,8,9,10,11,13,15,19,22,23,24)
            };
        }

        /// <summary>Checks the word at bits[p..p+29] (the two bits before it are D29*, D30*); returns the 24 data bits or -1.</summary>
        private static int CheckWord(IList<byte> b, int p)
        {
            if (p < 2 || p + 30 > b.Count) return -1;
            int d29 = b[p - 2], d30 = b[p - 1];
            var d = 0;
            for (var i = 0; i < 24; i++) d = (d << 1) | (b[p + i] ^ d30);
            var par = 0; for (var i = 0; i < 6; i++) par = (par << 1) | b[p + 24 + i];
            var calc = 0;
            for (var i = 0; i < 6; i++)
            {
                var x = System.Numerics.BitOperations.PopCount((uint)(d & PMask[i])) & 1;
                x ^= (i == 0 || i == 2 || i == 5) ? d29 : d30;
                calc = (calc << 1) | x;
            }
            return par == calc ? d : -1;
        }

        // ---- search: carrier, bit rate, timing, differential coding -------------------------------------------------------------
        private readonly List<float> _buf = new();
        private long _sinceSearch;
        private enum St { Search, Track }
        private St _st = St.Search;
        private string _lastInfo = "";

        // track state
        private int _rate, _dec; private double _fc; private bool _diff;
        private double _accRe, _accIm; private double _zPrevRe, _zPrevIm; private bool _hasPrev;
        private readonly List<float> _d = new();
        private double _ptr; private int _prevBit;
        private readonly List<byte> _bits = new();
        private int _parsePos;
        private long _lastGood, _samples; private int _messages;
        private int _station = -1;

        public DgpsDecoder() { Status(Loc.T("DGPS: in ascolto…", "DGPS: listening…")); }
        private void Status(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }
        private void Emit(string s) => Text?.Invoke(s);

        public void Feed(ReadOnlySpan<short> pcm)
        {
            if (_st == St.Search)
            {
                foreach (var s in pcm) _buf.Add(s);
                _sinceSearch += pcm.Length;
                if (_buf.Count > 3 * Fs) _buf.RemoveRange(0, _buf.Count - 3 * Fs);
                if (_buf.Count >= 2 * Fs && _sinceSearch >= 2 * Fs) { _sinceSearch = 0; if (Search()) return; Status(Loc.T("DGPS: nessun segnale", "DGPS: no signal")); }
                return;
            }
            foreach (var s in pcm) { Sample(s); _samples++; }
            ParseBits();
            if (_samples - _lastGood > 6L * Fs) { Lose(); }
        }

        private void Lose()
        {
            Emit(string.Format("[{0:HH:mm:ss}] DGPS {1}\n", DateTime.UtcNow, Loc.T("segnale perso", "signal lost")));
            _st = St.Search; _buf.Clear(); _sinceSearch = 0; Status(Loc.T("DGPS: nessun segnale", "DGPS: no signal"));
        }


        /// <summary>Mixes the audio down by the carrier and low-passes it with a boxcar of <see cref="Width"/> decimation periods, one output every <c>dec</c> samples.</summary>
        private sealed class Front
        {
            private const double Width = 1;
            private readonly int _dec, _len; private readonly double[] _re, _im; private int _pos, _n;
            private double _sr, _si, _phase; private readonly double _step;
            public Front(double fc, int dec) { _dec = dec; _len = Math.Max(dec, (int)(dec * Width)); _re = new double[_len]; _im = new double[_len]; _step = 2 * Math.PI * fc / Fs; }
            public bool Push(float v, out double re, out double im)
            {
                var c = v * Math.Cos(_phase); var s = -v * Math.Sin(_phase);
                _phase += _step; if (_phase > 2 * Math.PI) _phase -= 2 * Math.PI;
                _sr += c - _re[_pos]; _si += s - _im[_pos]; _re[_pos] = c; _im[_pos] = s; _pos = (_pos + 1) % _len;
                if (++_n < _dec) { re = im = 0; return false; }
                _n = 0; re = _sr; im = _si; return true;
            }
        }
        // demodulates a window of audio into the discriminator stream, for the given carrier and bit rate
        private static float[] Discriminate(IReadOnlyList<float> x, int from, int count, double fc, int dec)
        {
            var d = new List<float>(count / dec + 2); var f = new Front(fc, dec);
            double zr0 = 0, zi0 = 0; var has = false;
            for (var i = 0; i < count; i++)
            {
                if (!f.Push(x[from + i], out var ar, out var ai)) continue;
                d.Add(has ? (float)Math.Atan2(ai * zr0 - ar * zi0, ar * zr0 + ai * zi0) : 0f); has = true;
                zr0 = ar; zi0 = ai;
            }
            return d.ToArray();
        }

        private static byte[] BitsFrom(float[] d, int offset, bool diff)
        {
            var n = (d.Length - offset) / Sps; var b = new byte[n]; byte prev = 0;
            for (var j = 0; j < n; j++)
            {
                double sum = 0; for (var k = 0; k < Sps; k++) sum += d[offset + j * Sps + k];
                var v = (byte)(sum > 0 ? 1 : 0);
                b[j] = diff ? (byte)(v ^ prev) : v; prev = v;
            }
            return b;
        }

        /// <summary>Quality of a bit stream: the number of valid words in the best word alignment, and the number of valid headers.</summary>
        private static (int words, int headers, int total) Score(byte[] b)
        {
            var cls = new int[30]; var hdr = new int[30];
            for (var p = 2; p + 30 <= b.Length; p++)
            {
                var w = CheckWord(b, p);
                if (w < 0) continue;
                cls[p % 30]++;
                if ((w >> 16) == 0x66 && CheckWord(b, p + 30) >= 0) hdr[p % 30]++;
            }
            var best = 0; for (var i = 1; i < 30; i++) if (cls[i] > cls[best]) best = i;
            return (cls[best], hdr[best], b.Length / 30);
        }


        private const int SpecN = 8192;
        /// <summary>Power spectrum (bins of Fs/SpecN) of the SpecN samples of the buffer starting at <paramref name="start"/>.</summary>
        private double[] Spectrum(int start)
        {
            var re = new double[SpecN]; var im = new double[SpecN];
            for (var i = 0; i < SpecN; i++) re[i] = _buf[start + i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (SpecN - 1)));
            for (int i = 1, j = 0; i < SpecN; i++)
            {
                var bit = SpecN >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit;
                if (i < j) { (re[i], re[j]) = (re[j], re[i]); }
            }
            for (var len = 2; len <= SpecN; len <<= 1)
            {
                var ang = -2 * Math.PI / len; double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (var i = 0; i < SpecN; i += len)
                {
                    double cr = 1, ci = 0;
                    for (var k = 0; k < len / 2; k++)
                    {
                        var ur = re[i + k]; var ui = im[i + k];
                        var vr = re[i + k + len / 2] * cr - im[i + k + len / 2] * ci; var vi = re[i + k + len / 2] * ci + im[i + k + len / 2] * cr;
                        re[i + k] = ur + vr; im[i + k] = ui + vi; re[i + k + len / 2] = ur - vr; im[i + k + len / 2] = ui - vi;
                        var nr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = nr;
                    }
                }
            }
            var p = new double[SpecN / 2];
            for (var i = 0; i < p.Length; i++) p[i] = re[i] * re[i] + im[i] * im[i];
            return p;
        }

        /// <summary>Centre frequencies (Hz) of the up to 5 strongest bumps of width about 1.2 times the bit rate, at least 5 dB above the median.</summary>
        private static List<double> Peaks(double[] p, int rate)
        {
            var binHz = (double)Fs / SpecN; var w = Math.Max(2, (int)(1.2 * rate / binHz));
            var sm = new double[p.Length]; double acc = 0;
            for (var i = 0; i < p.Length; i++) { acc += p[i]; if (i >= w) acc -= p[i - w]; sm[i] = acc / w; }          // sm[i]: mean of the w bins ending at i
            var lo = (int)(200 / binHz); var hi = Math.Min(p.Length - 1, (int)(3600 / binHz));
            var sorted = new List<double>(); for (var i = lo; i <= hi; i++) sorted.Add(sm[i]); sorted.Sort();
            var med = sorted[sorted.Count / 2] + 1e-9;
            var res = new List<(double v, double f)>();
            for (var i = lo + w; i <= hi; i++)
            {
                if (sm[i] < med * 3.2) continue;
                var isMax = true; for (var k = Math.Max(lo, i - w); k <= Math.Min(hi, i + w) && isMax; k++) if (sm[k] > sm[i]) isMax = false;
                if (isMax) res.Add((sm[i], (i - w / 2.0) * binHz));
            }
            res.Sort((a, b) => b.v.CompareTo(a.v));
            var o = new List<double>(); foreach (var (_, f) in res) { if (o.Count < 5) o.Add(f); }
            return o;
        }

        private bool Search()
        {
            var count = Math.Min(_buf.Count, 2 * Fs); var from = _buf.Count - count;
            // level check
            double e = 0; for (var i = from; i < _buf.Count; i++) e += _buf[i] * _buf[i];
            if (Math.Sqrt(e / count) < 15) return false;
            int bestR = 0, bestO = 0; double bestFc = 0; var bestDiff = false; var bestScore = 0; var bestHdr = 0; var bestTotal = 1;
            // only look where the spectrum has a bump about as wide as the signal (noise alone has none)
            var spec = Spectrum(from + count - SpecN);
            foreach (var r in Rates)
            {
                var dec = Fs / (Sps * r);
                foreach (var centre in Peaks(spec, r))
                    for (var fc = centre - r / 4.0; fc <= centre + r / 4.0 + 1e-9; fc += r / 8.0)
                    {
                        if (fc < 200 || fc > 3600) continue;
                        var d = Discriminate(_buf, from, count, fc, dec);
                        for (var o = 0; o < Sps; o++)
                            foreach (var diff in new[] { false, true })
                            {
                                var (w, h, t) = Score(BitsFrom(d, o, diff));
                                var sc = h * 100 + w;
                                if (sc > bestScore) { bestScore = sc; bestR = r; bestFc = fc; bestO = o; bestDiff = diff; bestHdr = h; bestTotal = Math.Max(t, 1); }
                            }
                    }
            }
            if (bestR == 0 || bestHdr < 1) return false;
            // refine the carrier
            {
                var dec = Fs / (Sps * bestR); var c0 = bestFc;
                for (var fc = c0 - bestR / 8.0; fc <= c0 + bestR / 8.0 + 1e-9; fc += bestR / 32.0)
                {
                    var d = Discriminate(_buf, from, count, fc, dec);
                    for (var o = 0; o < Sps; o++)
                    {
                        var (w, h, t) = Score(BitsFrom(d, o, bestDiff));
                        var sc = h * 100 + w;
                        if (sc > bestScore) { bestScore = sc; bestFc = fc; bestO = o; bestHdr = h; }
                    }
                }
            }
            var words = bestScore % 100;
            Trace?.Invoke($"search: {bestR} bit/s, {bestFc:0.0} Hz, offset {bestO}, diff {bestDiff}, valid words {words}/{bestTotal}, headers {bestHdr}");
            if (words < 4 || words < 0.6 * bestTotal) return false;
            // lock: replay the window through the tracking path
            _rate = bestR; _dec = Fs / (Sps * bestR); _fc = bestFc; _diff = bestDiff;
            _front = new Front(_fc, _dec); _hasPrev = false;
            _d.Clear(); _bits.Clear(); _parsePos = 0; _ptr = bestO; _prevBit = 0; _messages = 0; _station = -1;
            _samples = 0; _lastGood = 0; _st = St.Track;
            Emit(string.Format("\n[{0:HH:mm:ss}] DGPS {1} bit/s MSK, {2:0.0} Hz\n", DateTime.UtcNow, bestR, bestFc));
            var copy = new List<float>(_buf); _buf.Clear();
            for (var i = from; i < copy.Count; i++) { Sample(copy[i]); _samples++; }
            ParseBits();
            return true;
        }

        // ---- tracking: streaming demodulation with timing loop ----------------------------------------------------------------------
        private Front? _front;
        private void Sample(float v)
        {
            if (!_front!.Push(v, out var ar, out var ai)) return;
            _accRe = ar; _accIm = ai;
            if (_hasPrev) _d.Add((float)Math.Atan2(_accIm * _zPrevRe - _accRe * _zPrevIm, _accRe * _zPrevRe + _accIm * _zPrevIm)); else { _d.Add(0); _hasPrev = true; }
            _zPrevRe = _accRe; _zPrevIm = _accIm;
            // one bit every Sps decimated samples, the pointer follows the timing
            while (true)
            {
                var idx = (int)Math.Floor(_ptr);
                if (idx < 1 || idx + Sps + 1 >= _d.Count) { if (idx < 1) _ptr = 1; break; }
                double sum = 0, early = 0, late = 0;
                for (var k = 0; k < Sps; k++) sum += _d[idx + k];
                for (var k = -1; k < Sps - 1; k++) early += _d[idx + k];
                for (var k = 1; k < Sps + 1; k++) late += _d[idx + k];
                var bit = (byte)(sum > 0 ? 1 : 0);
                _bits.Add(_diff ? (byte)(bit ^ _prevBit) : bit); _prevBit = bit;
                var norm = Math.Abs(sum) + 1e-6;
                _ptr += Sps + 0.5 * Math.Clamp((Math.Abs(late) - Math.Abs(early)) / norm, -1, 1);
            }
            if (_d.Count > 4096 && _ptr > 3000) { var drop = (int)_ptr - 16; _d.RemoveRange(0, drop); _ptr -= drop; }
        }

        // ---- message parser -----------------------------------------------------------------------------------------------------------
        private void ParseBits()
        {
            while (true)
            {
                var p = _parsePos;
                // hunt for a header: preamble, two valid words
                var found = -1;
                for (; p + 62 <= _bits.Count; p++)
                {
                    var w1 = CheckWord(_bits, p);
                    if (w1 < 0 || (w1 >> 16) != 0x66) continue;
                    if (CheckWord(_bits, p + 30) < 0) continue;
                    found = p; break;
                }
                if (found < 0) { _parsePos = Math.Max(p, 2); TrimBits(); return; }
                var w2 = CheckWord(_bits, found + 30);
                var n = (w2 >> 3) & 31;
                if (found + 30 * (n + 2) > _bits.Count) { _parsePos = found; return; }
                var w1v = CheckWord(_bits, found);
                var type = (w1v >> 10) & 63; var station = w1v & 1023;
                var z = (w2 >> 11) & 0x1FFF; var seq = (w2 >> 8) & 7; var health = w2 & 7;
                var words = new int[n]; var ok = 0;
                for (var i = 0; i < n; i++) { words[i] = CheckWord(_bits, found + 30 * (i + 2)); if (words[i] >= 0) ok++; }
                _parsePos = found + 30 * (n + 2);
                _lastGood = _samples; _messages++; _station = station;
                Message(type, station, z * 0.6, seq, health, words, ok);
                Status(string.Format(CultureInfo.InvariantCulture, "DGPS · {0} bit/s · {1:0.0} Hz · {2} {3} · {4} {5}", _rate, _fc, Loc.T("stazione", "station"), station, _messages, Loc.T("messaggi", "messages")));
            }
        }

        private void TrimBits()
        {
            if (_parsePos > 4000) { _bits.RemoveRange(0, _parsePos - 4); _parsePos = 4; }
        }

        private static int Signed(long v, int bits) => (int)((v << (64 - bits)) >> (64 - bits));

        private void Message(int type, int station, double z, int seq, int health, int[] words, int ok)
        {
            var sb = new StringBuilder();
            sb.AppendFormat(CultureInfo.InvariantCulture, "[{0:HH:mm:ss}] {1} {2}{9} · {3} {4} · Z {5:0.0} s · {6} {7} · {8}",
                DateTime.UtcNow, Loc.T("Tipo", "Type"), type, Loc.T("stazione", "station"), station, z, Loc.T("salute", "health"), health,
                ok == words.Length ? Loc.T("parole ok", "words ok") : string.Format(Loc.T("{0}/{1} parole ok", "{0}/{1} words ok"), ok, words.Length),
                type == 6 ? Loc.T(" (frame nullo)", " (null frame)") : "");
            sb.Append('\n');
            // the data bits of all the words as a string of '0'/'1' (d1 first)
            var bits = new StringBuilder();
            foreach (var w in words) { if (w < 0) { bits.Append('x', 24); continue; } for (var i = 23; i >= 0; i--) bits.Append((w >> i & 1) != 0 ? '1' : '0'); }
            var s = bits.ToString();
            long Field(int at, int len) { long v = 0; for (var i = 0; i < len; i++) { var ch = s[at + i]; if (ch == 'x') return long.MinValue; v = (v << 1) | (ch == '1' ? 1L : 0L); } return v; }
            try
            {
                if (type == 1 || type == 9)
                {
                    for (var at = 0; at + 40 <= s.Length; at += 40)
                    {
                        var sf = Field(at, 1); var udre = Field(at + 1, 2); var sat = Field(at + 3, 5); var prc = Field(at + 8, 16); var rrc = Field(at + 24, 8); var iod = Field(at + 32, 8);
                        if (sat == long.MinValue || prc == long.MinValue || rrc == long.MinValue) continue;
                        if (sat == 0) sat = 32;
                        var prcm = Signed(prc, 16) * (sf == 1 ? 0.32 : 0.02); var rrcm = Signed(rrc, 8) * (sf == 1 ? 0.032 : 0.002);
                        if (Math.Abs(prcm) > 700 && at + 40 >= s.Length - 24) continue;     // the fill at the end of the message
                        sb.AppendFormat(CultureInfo.InvariantCulture, "    PRN {0,2}: PRC {1,8:+0.00;-0.00} m, RRC {2,7:+0.000;-0.000} m/s, IOD {3}, UDRE {4}\n", sat, prcm, rrcm, iod, udre);
                    }
                }
                else if (type == 3 && s.Length >= 96)
                {
                    var x = Field(0, 32); var y = Field(32, 32); var zz = Field(64, 32);
                    if (x != long.MinValue && y != long.MinValue && zz != long.MinValue)
                    {
                        Geodetic(Signed(x, 32) * 0.01, Signed(y, 32) * 0.01, Signed(zz, 32) * 0.01, out var lat, out var lon, out var h);
                        sb.AppendFormat(CultureInfo.InvariantCulture, "    {0}: {1:0.00000}° {2:0.00000}°, {3:0} m\n", Loc.T("posizione stazione di riferimento", "reference station position"), lat, lon, h);
                    }
                }
                else if (type == 7)
                {
                    for (var at = 0; at + 72 <= s.Length; at += 72)
                    {
                        var lat = Field(at, 16); var lon = Field(at + 16, 16); var range = Field(at + 32, 10); var freq = Field(at + 42, 12);
                        var hl = Field(at + 54, 2); var id = Field(at + 56, 10); var br = Field(at + 66, 3); var mod = Field(at + 69, 1);
                        if (lat == long.MinValue || lon == long.MinValue || freq == long.MinValue || id == long.MinValue || br == long.MinValue) continue;
                        var rates = new[] { 25, 50, 100, 110, 150, 200, 250, 300 };
                        sb.AppendFormat(CultureInfo.InvariantCulture, "    {0} {1}: {2:0.000}° {3:0.000}°, {4} km, {5:0.0} kHz, {6} bit/s {7}, {8} {9}\n",
                            Loc.T("radiofaro", "beacon"), id, Signed(lat, 16) * 0.002747, Signed(lon, 16) * 0.005493, range, 190 + freq * 0.1, rates[br], mod == 0 ? "MSK" : "FSK", Loc.T("salute", "health"), hl);
                    }
                }
                else if (type == 16)
                {
                    var t = new StringBuilder();
                    for (var at = 0; at + 8 <= s.Length; at += 8) { var ch = Field(at, 8); if (ch >= 32 && ch < 127) t.Append((char)ch); }
                    sb.Append("    \"").Append(t.ToString().TrimEnd()).Append("\"\n");
                }
            }
            catch (Exception) { /* a damaged message: the header line is enough */ }
            Emit(sb.ToString());
        }

        private static void Geodetic(double x, double y, double z, out double lat, out double lon, out double h)
        {
            const double a = 6378137.0, f = 1 / 298.257223563; var e2 = f * (2 - f);
            lon = Math.Atan2(y, x) * 180 / Math.PI;
            var p = Math.Sqrt(x * x + y * y); var phi = Math.Atan2(z, p * (1 - e2)); h = 0;
            for (var i = 0; i < 6; i++)
            {
                var n = a / Math.Sqrt(1 - e2 * Math.Sin(phi) * Math.Sin(phi));
                h = p / Math.Cos(phi) - n;
                phi = Math.Atan2(z, p * (1 - e2 * n / (n + h)));
            }
            lat = phi * 180 / Math.PI;
        }
    }
}
