using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Vor
{
    /// <summary>
    /// Reads the Morse identification of a navigation aid: a 1020 Hz tone keyed on the carrier, a few letters repeated every half minute at
    /// about 7 words per minute. The tone is known, so it is mixed to zero and its envelope followed; the keying is cut into marks and gaps
    /// and read when the message ends.
    /// </summary>
    public sealed class MorseKeyer
    {
        private static readonly Dictionary<string, char> Table = new()
        {
            [".-"] = 'A', ["-..."] = 'B', ["-.-."] = 'C', ["-.."] = 'D', ["."] = 'E', ["..-."] = 'F', ["--."] = 'G', ["...."] = 'H',
            [".."] = 'I', [".---"] = 'J', ["-.-"] = 'K', [".-.."] = 'L', ["--"] = 'M', ["-."] = 'N', ["---"] = 'O', [".--."] = 'P',
            ["--.-"] = 'Q', [".-."] = 'R', ["..."] = 'S', ["-"] = 'T', ["..-"] = 'U', ["...-"] = 'V', [".--"] = 'W', ["-..-"] = 'X',
            ["-.--"] = 'Y', ["--.."] = 'Z', ["-----"] = '0', [".----"] = '1', ["..---"] = '2', ["...--"] = '3', ["....-"] = '4',
            ["....."] = '5', ["-...."] = '6', ["--..."] = '7', ["---.."] = '8', ["----."] = '9',
        };

        private const int Decimation = 100;
        private readonly double _w;
        private readonly double _alpha;
        private double _phase, _i1, _q1, _i2, _q2, _peak, _mean = 0.01;
        private int _count, _warm;
        private readonly int _rate;                   // envelope samples per second
        private readonly Queue<string> _recent = new();

        public event Action<string>? Decoded;
        /// <summary>The identification read most often among the last few messages ("" if none yet).</summary>
        public string Best { get; private set; } = "";
        /// <summary>What the last keyed message read as, even when it did not make an identification (for diagnostics).</summary>
        public string LastRaw { get; private set; } = "";

        public MorseKeyer(int sampleRate, double toneHz = 1020)
        {
            _w = 2 * Math.PI * toneHz / sampleRate;
            _rate = sampleRate / Decimation;
            _alpha = 1 - Math.Exp(-2 * Math.PI * 12.0 / sampleRate);   // narrow: tones close to 1020 Hz (and spurs) must not beat in
        }

        public void Reset() { _recent.Clear(); Best = ""; _mean = 0.01; _warm = 0; _msgStart = -1; _above = 0; }

        public void Feed(double x)
        {
            _phase += _w; if (_phase > 2 * Math.PI) _phase -= 2 * Math.PI;
            _i1 += _alpha * (x * Math.Cos(_phase) - _i1); _i2 += _alpha * (_i1 - _i2);
            _q1 += _alpha * (x * -Math.Sin(_phase) - _q1); _q2 += _alpha * (_q1 - _q2);
            if (++_count < Decimation) return;
            _count = 0;
            var env = Math.Sqrt(_i2 * _i2 + _q2 * _q2);
            if (_warm < 2 * _rate) { _warm++; return; }                 // the first seconds hold the settling of the detector, not a signal
            // noise level: an average that follows the low values (the long keyed tone must not raise it)
            _mean += (env - _mean) * (env > _mean ? 1.0 / (40 * _rate) : 1.0 / (1.5 * _rate));
            if (_mean < 1e-9) _mean = 1e-9;
            _hist[_hn % HistLen] = env;
            _hn++;
            // a message is a stretch with marks well above the noise, closed by a long quiet time; the keying inside is read afterwards,
            // with the threshold that best splits the levels of that stretch in two
            _above = env > 4.5 * _mean && env > 0.002 ? _above + 1 : 0;
            if (_above >= (int)(0.03 * _rate)) { if (_msgStart < 0) _msgStart = _hn - _above; _lastTrig = _hn - 1; }
            if (_msgStart >= 0)
            {
                if (_hn - 1 - _lastTrig > 1.8 * _rate) { EndMessage(_msgStart, _lastTrig); _msgStart = -1; }
                else if (_hn - _msgStart > 25 * _rate) _msgStart = -1;               // not a message
            }
        }

        private const int HistLen = 8192;
        private readonly double[] _hist = new double[HistLen];
        private long _hn, _msgStart = -1, _lastTrig;
        private int _above;

        private void EndMessage(long start, long end)
        {
            var from = Math.Max(Math.Max(start - (long)(0.25 * _rate), _hn - HistLen + 1), 0);
            var to = Math.Min(end + (long)(0.25 * _rate), _hn - 1);
            if (to - from < 20) return;
            var seg = new double[to - from + 1];
            for (var i = 0; i < seg.Length; i++) seg[i] = _hist[(from + i) % HistLen];
            var thr = OtsuThreshold(seg);
            var runs = new List<(bool On, int Len)>();
            foreach (var v in seg)
            {
                var on = v > thr;
                if (runs.Count > 0 && runs[^1].On == on) runs[^1] = (on, runs[^1].Len + 1);
                else runs.Add((on, 1));
            }
            // noise flips the key for a few milliseconds: bridge short gaps inside a mark, drop short marks (no identification is keyed faster than 20 wpm)
            var shortGap = (int)(0.035 * _rate); var shortMark = (int)(0.05 * _rate);
            var cleaned = new List<(bool On, int Len)>();
            foreach (var r in runs)
            {
                if (cleaned.Count > 0 && cleaned[^1].On == r.On) cleaned[^1] = (r.On, cleaned[^1].Len + r.Len);
                else cleaned.Add(r);
            }
            for (var i = 1; i + 1 < cleaned.Count; i++)
                if (!cleaned[i].On && cleaned[i].Len < shortGap && cleaned[i - 1].On && cleaned[i + 1].On)
                { cleaned[i - 1] = (true, cleaned[i - 1].Len + cleaned[i].Len + cleaned[i + 1].Len); cleaned.RemoveRange(i, 2); i--; }
            for (var i = 0; i < cleaned.Count; i++)
                if (cleaned[i].On && cleaned[i].Len < shortMark) cleaned[i] = (false, cleaned[i].Len);
            runs = new List<(bool On, int Len)>();
            foreach (var r in cleaned)
            {
                if (runs.Count > 0 && runs[^1].On == r.On) runs[^1] = (r.On, runs[^1].Len + r.Len);
                else runs.Add(r);
            }
            // drop a leading gap
            while (runs.Count > 0 && !runs[0].On) runs.RemoveAt(0);
            var marks = new List<int>();
            foreach (var r in runs) if (r.On && r.Len >= 3) marks.Add(r.Len);
            LastRaw = $"{marks.Count} marks of {string.Join(",", marks)} (x {1000.0 / _rate:0.0} ms), {runs.Count} runs";
            if (marks.Count == 0 || marks.Count > 20) return;
            marks.Sort();
            var shortest = marks[0];
            var dits = marks.FindAll(m => m < shortest * 1.8);
            var dit = dits[dits.Count / 2];
            var sb = new StringBuilder();
            var symbol = new StringBuilder();
            void Flush()
            {
                if (symbol.Length == 0) return;
                sb.Append(Table.TryGetValue(symbol.ToString(), out var c) ? c : '?');
                symbol.Clear();
            }
            foreach (var r in runs)
            {
                if (r.On) { if (r.Len >= 3) symbol.Append(r.Len > 2 * dit ? '-' : '.'); }
                else if (r.Len > 2 * dit) Flush();
            }
            Flush();
            var text = sb.ToString();
            LastRaw = $"{text} (dit {dit * 1000.0 / _rate:0} ms; runs {string.Join(",", runs.ConvertAll(r => (r.On ? "+" : "-") + (r.Len * 1000 / _rate)))})";
            if (text.Length is < 2 or > 4 || text.Contains('?')) return;
            _recent.Enqueue(text);
            while (_recent.Count > 5) _recent.Dequeue();
            var counts = new Dictionary<string, int>();
            foreach (var s in _recent) counts[s] = counts.GetValueOrDefault(s) + 1;
            var best = text;
            foreach (var kv in counts) if (kv.Value > counts[best]) best = kv.Key;
            Best = best;
            Decoded?.Invoke(text);
        }

        /// <summary>The level that splits the values into a low and a high group with the largest difference between them (Otsu).</summary>
        private static double OtsuThreshold(double[] v)
        {
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (var x in v) { if (x < lo) lo = x; if (x > hi) hi = x; }
            if (hi - lo < 1e-12) return hi;
            const int bins = 48;
            var h = new double[bins];
            foreach (var x in v) h[Math.Min(bins - 1, (int)((x - lo) / (hi - lo) * bins))]++;
            double total = v.Length, sumAll = 0;
            for (var i = 0; i < bins; i++) sumAll += i * h[i];
            double wB = 0, sumB = 0, best = -1; var bestBin = bins / 2;
            for (var i = 0; i < bins; i++)
            {
                wB += h[i]; if (wB == 0) continue;
                var wF = total - wB; if (wF == 0) break;
                sumB += i * h[i];
                var mB = sumB / wB; var mF = (sumAll - sumB) / wF;
                var between = wB * wF * (mB - mF) * (mB - mF);
                if (between > best) { best = between; bestBin = i; }
            }
            return lo + (bestBin + 1) * (hi - lo) / bins;
        }
    }
}
