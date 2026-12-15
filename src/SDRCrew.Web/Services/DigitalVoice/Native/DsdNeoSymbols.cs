// SPDX-License-Identifier: GPL-3.0-or-later
// Symbol sampler of DSD-neo (https://github.com/arancormonk/dsd-neo, Copyright (C) arancormonk and contributors), ported to C#:
// dsd_symbol.c (grid and zero-crossing timing), symbol_anchor.c (grid placed on a sync word), sync_calibration.c (levels from the
// sync word) and dsd_filters.c (DMR matched filter). DSD-neo derives from DSD, Copyright (C) 2010 DSD Author (ISC licence).
using System;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// FM discriminator samples at 48 kHz in, one value per 4800 baud symbol out. A fixed grid of 10 samples per symbol that moves by one sample on the zero crossings while a sync is hunted
    /// and by at most two samples on a sync word while a frame is read; the slicing levels are taken from the sync word itself.
    /// </summary>
    internal sealed class DsdNeoSymbolSampler
    {
        private const int Ring = 8192, Mask = Ring - 1;
        private const int Half = 80;                  // half length of the longest matched filter

        private readonly int Sps, Centre; private readonly float[] _filter;

        /// <summary>DSD-neo's DMR and D-STAR settings: GFSK timing and window, 10 samples per symbol, DMR matched filter.</summary>
        public DsdNeoSymbolSampler() : this(10, DsdNeoTaps.Dmr, 10) { }

        /// <param name="filter">matched filter taps at <paramref name="filterSps"/> samples per symbol, null = none</param>
        public DsdNeoSymbolSampler(int sps, float[]? filter, int filterSps)
        {
            Sps = sps; Centre = (sps - 1) / 2;
            _filter = filter == null ? Array.Empty<float>() : Design(filter, filterSps, sps);
        }

        // as DSD-neo's sps_fir: the taps as they are at their own rate, else interpolated over the same span; unity gain at DC
        private static float[] Design(float[] t, int from, int to)
        {
            var n = from == to ? t.Length : (int)((t.Length - 1) / (double)from * to + 0.5) + 1; n |= 1;
            var r = new float[n]; double sum = 0;
            for (var k = 0; k < n; k++)
            {
                if (from == to) r[k] = t[k];
                else
                {
                    var x = Math.Clamp((k - (n - 1) / 2.0) / to * from + (t.Length - 1) / 2.0, 0, t.Length - 1.000001);
                    var lo = (int)x; var f = x - lo; r[k] = (float)(t[lo] * (1 - f) + t[lo + 1] * f);
                }
                sum += r[k];
            }
            for (var k = 0; k < n; k++) r[k] = (float)(r[k] / sum);
            return r;
        }

        private readonly float[] _raw = new float[Ring];
        private readonly float[] _flt = new float[Ring]; private readonly long[] _fltAt = new long[Ring];   // matched filter output already computed, and for which sample
        private long _count, _pos;                    // samples received, next sample of the grid
        private int _jitter = -1, _slip;
        private float _last;

        private float _max = 15000, _min = -15000, _centre, _umid, _lmid, _maxRef = 12000, _minRef = -12000;

        private readonly float[] _history = new float[256]; private readonly long[] _centres = new long[256];
        private long _symbols;                        // symbols produced so far
        private readonly int[] _anchor = new int[24]; private long _anchorEnd = -1;

        /// <summary>The DMR matched filter is used once a DMR sync has been seen.</summary>
        public bool Matched;

        public long Symbols => _symbols;

        /// <summary>A symbol about the slicing centre, with the outer levels of the last sync word at -1 and +1.</summary>
        public float Normalised(float symbol) => (symbol - _centre) / Math.Max(1f, (_max - _min) / 2);

        /// <summary>No carrier: the levels of the last sync word are forgotten.</summary>
        public void ResetLevels() { _max = 15000; _min = -15000; _centre = 0; _umid = 9375; _lmid = -9375; _maxRef = 12000; _minRef = -12000; _jitter = -1; }

        public void Push(float sample) { _raw[_count & Mask] = sample; _count++; }

        public bool Ready => _pos + Sps + 3 + Half < _count;

        public float Centre0 => _centre;

        private float At(long n)
        {
            if (!Matched || _filter.Length == 0) return _raw[n & Mask];
            var slot = n & Mask;
            if (n >= 0 && _fltAt[slot] == n + 1) return _flt[slot];
            var half = _filter.Length / 2;
            float acc = 0; for (var k = 0; k < _filter.Length; k++) acc += _filter[k] * _raw[(n - half + k) & Mask];
            if (n >= 0 && n + half < _count) { _flt[slot] = acc; _fltAt[slot] = n + 1; }
            return acc;
        }

        /// <summary>The next symbol. <paramref name="inFrame"/>: a frame is being read, the zero crossings do not move the grid.</summary>
        public float Next(bool inFrame)
        {
            var i = 0;
            if (_slip != 0) { i = -_slip; _slip = 0; _jitter = -1; }
            float sum = 0; var n = 0; long centreAt = _pos;
            while (i < Sps)
            {
                if (i == 0 && !inFrame && _jitter >= 0)
                {
                    if (Sps == 20) { if (20 * _jitter > 6 * Sps && 20 * _jitter <= 10 * Sps) i--; else if (20 * _jitter > 10 * Sps && 20 * _jitter <= 14 * Sps) i++; }
                    else if (_jitter >= Centre - 1 && _jitter <= Centre) i--;
                    else if (_jitter >= Centre + 1 && _jitter <= Centre + 2) i++;
                    _jitter = -1;
                }
                var x = At(_pos);
                if (x > _centre) { if (!(x > _maxRef * 1.25f) && _jitter < 0 && _last < _centre) _jitter = i; }
                else { if (!(x < _minRef * 1.25f) && _jitter < 0 && _last > _centre) _jitter = i; }
                if (Sps == 20 && 20 * i >= 7 * Sps && 20 * i <= 13 * Sps) { sum += x; n++; }
                if (i == Centre - 1 || i == Centre + 1) { sum += x; n++; }
                if (i == Centre) centreAt = _pos;
                _last = x; _pos++; i++;
            }
            var symbol = n > 0 ? sum / n : 0;
            _history[_symbols & 255] = symbol; _centres[_symbols & 255] = centreAt; _symbols++;
            if (_anchorEnd >= 0 && _symbols > _anchorEnd) MeasureAnchor();
            return symbol;
        }

        /// <summary>The symbol <paramref name="back"/> places ago (0 = the last one).</summary>
        public float Back(int back) => back < _symbols && back < 256 ? _history[(_symbols - 1 - back) & 255] : 0;

        /// <summary>Levels from the last <paramref name="length"/> symbols, which are a sync word (outer levels only).</summary>
        public void WarmStart(int length, float split = 0)
        {
            float pos = 0, neg = 0; int np = 0, nn = 0;
            for (var k = 0; k < length; k++) { var s = Back(k); if (s > split) { pos += s; np++; } else { neg += s; nn++; } }
            if (np == 0 || nn == 0) return;
            float hi = pos / np, lo = neg / nn;
            if (Math.Abs(hi - lo) < 1f) return;
            SetLevels(hi, lo);
        }

        /// <summary>The slicing levels of a sync word: its mean above and below.</summary>
        public void SetLevels(float hi, float lo)
        {
            _max = hi; _min = lo; _centre = (hi + lo) / 2;
            _umid = _centre + (hi - _centre) * 0.625f; _lmid = _centre + (lo - _centre) * 0.625f;
            _maxRef = hi * 0.8f; _minRef = lo * 0.8f;
            _jitter = -1;
        }

        public byte Dibit(float symbol) => symbol > _centre ? (byte)(symbol > _umid ? 1 : 0) : (byte)(symbol < _lmid ? 3 : 2);

        /// <summary>The last 24 symbols are this sync word: place the grid on it once one more symbol has been read.</summary>
        public void Anchor(int[] dibits) { Array.Copy(dibits, _anchor, 24); _anchorEnd = _symbols; }

        private static int Level(int dibit) => dibit switch { 0 => 1, 1 => 3, 2 => -1, _ => -3 };

        private void MeasureAnchor()
        {
            var end = _anchorEnd; _anchorEnd = -1;
            if (end < 24 || _symbols - (end - 24) > 255) return;
            Span<long> c = stackalloc long[24];
            for (var k = 0; k < 24; k++) c[k] = _centres[(end - 24 + k) & 255];
            var reach = Sps / 2 - 1;
            if (c[23] + Sps >= _pos + 1 || _count - (c[0] - Sps - Half) >= Ring) return;
            double Score(Span<long> cc, int shift)
            {
                double s = 0;
                for (var k = 0; k < 24; k++) s += Level(_anchor[k]) * (double)(At(cc[k] + shift - 1) + At(cc[k] + shift) + At(cc[k] + shift + 1));
                return s;
            }
            var sign = Score(c, 0) < 0 ? -1.0 : 1.0;
            var best = -reach; var bestScore = sign * Score(c, -reach);
            for (var shift = -reach + 1; shift <= reach; shift++) { var s = sign * Score(c, shift); if (s > bestScore) { bestScore = s; best = shift; } }
            if (!(bestScore > 0)) return;
            // the sign changes are the sharpest: fit the one delay that moves every crossing onto the middle between two symbols
            double num = 0, den = 0;
            for (var k = 1; k < 24; k++)
            {
                if (Level(_anchor[k]) * Level(_anchor[k - 1]) >= 0) continue;
                var mid = 0.5 * (c[k - 1] + c[k]) + best;
                double Sample(double at) { var lo = (long)Math.Floor(at); var f = at - lo; return (1 - f) * At(lo) + f * At(lo + 1); }
                var value = Sample(mid); var slope = 0.5 * (Sample(mid + 1) - Sample(mid - 1));
                num += value * slope; den += slope * slope;
            }
            var fine = den > 1e-12 ? Math.Max(-1.0, Math.Min(1.0, -num / den)) : 0.0;
            var offset = best + fine;
            var magnitude = Math.Abs(offset);
            if (magnitude > 0.5) _slip = Math.Sign(offset) * Math.Min(2, (int)Math.Ceiling(magnitude - 0.5));
        }
    }
}
