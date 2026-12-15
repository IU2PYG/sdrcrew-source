// SPDX-License-Identifier: GPL-3.0-or-later
// Reception of the 4-level FSK protocols as DSD-neo (https://github.com/arancormonk/dsd-neo, Copyright (C) arancormonk and contributors) does it, ported to C#:
// radio path (DsdNeoRadio.cs), symbol sampler and matched filters per protocol, and the synchronisation words and level warm start of dsd_frame_sync.c / sync_calibration.c.
// The frames are decoded by the protocol receivers, which take the symbol levels this class puts out.
using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    public sealed class DsdNeoChannel
    {
        private sealed class Sync
        {
            public uint Word, Mask; public int Length, Hold, Period; public int[] Levels = Array.Empty<int>(); public long LastHit = long.MinValue / 2;
        }

        private const int Delay = 24;                 // symbols held back, so that a sync word goes out on the levels learnt from it
        private readonly DsdNeoSymbolSampler _sampler; private readonly Sync[] _syncs;
        private readonly float[] _sym = new float[256]; private readonly float[] _sorted = new float[Delay];
        private long _n, _out; private uint _signs; private int _held, _since = int.MaxValue / 2;
        private float _centre, _high, _low;           // levels of the last sync word
        private readonly DsdNeoFrontEnd _front; private List<float>? _sink;

        /// <summary>Sync words accepted.</summary>
        public long Synced { get; private set; }
        public long Symbols { get; private set; }
        public double CutoffHz { get; }

        private DsdNeoChannel(double sampleRateHz, double cutoffHz, DsdNeoSymbolSampler sampler, Sync[] syncs)
        {
            CutoffHz = cutoffHz; _sampler = sampler; _syncs = syncs;
            _front = new DsdNeoFrontEnd(sampleRateHz, cutoffHz, d => Push(d, _sink!));
        }

        // a word as DSD-neo writes it ('1' above the centre, '3' below); level dibits of the word when its inner levels are known (0 = +1, 1 = +3, 2 = -1, 3 = -3);
        // period: a short word is only believed when it comes back after that many symbols
        private static Sync Word(string word, int hold, string? dibits = null, int period = 0)
        {
            uint w = 0; foreach (var c in word) w = (w << 1) | (c == '1' ? 1u : 0u);
            var levels = new int[word.Length];
            for (var k = 0; k < word.Length; k++) levels[k] = dibits == null ? (word[k] == '1' ? 3 : -3) : dibits[k] switch { '0' => 1, '1' => 3, '2' => -1, _ => -3 };
            return new Sync { Word = w, Mask = word.Length >= 32 ? uint.MaxValue : (1u << word.Length) - 1, Length = word.Length, Hold = hold, Period = period, Levels = levels };
        }

        public static DsdNeoChannel P25(double fs = 48000) => new(fs, DsdNeoFrontEnd.Cutoff12k5, new DsdNeoSymbolSampler(10, DsdNeoTaps.P25, 10),
            new[] { Word("111113113311333313133333", 840), Word("333331331133111131311111", 840) });

        private static Sync[] Nxdn() => new[] { Word("3131331131", 182, "3031331121", 192), Word("1313113313", 182, "1213113303", 192) };
        public static DsdNeoChannel Nxdn96(double fs = 48000) => new(fs, DsdNeoFrontEnd.Cutoff12k5, new DsdNeoSymbolSampler(10, DsdNeoTaps.Nxdn, 20), Nxdn());
        public static DsdNeoChannel Nxdn48(double fs = 48000) => new(fs, DsdNeoFrontEnd.Cutoff6k25, new DsdNeoSymbolSampler(20, DsdNeoTaps.Nxdn, 20), Nxdn());

        public static DsdNeoChannel Ysf(double fs = 48000) => new(fs, DsdNeoFrontEnd.Cutoff12k5, new DsdNeoSymbolSampler(10, DsdNeoTaps.Dmr, 10),
            new[] { Word("31111311313113131131", 460, "31101301302112031031"), Word("13333133131331313313", 460, "13323123120330213213") });

        public static DsdNeoChannel M17(double fs = 48000) => new(fs, DsdNeoFrontEnd.Cutoff12k5, new DsdNeoSymbolSampler(10, DsdNeoTaps.M17, 10),
            new[] { Word("3131313133331131", 184), Word("1313131311113313", 184),                       // preamble and link setup frame
                    Word("11113313", 184, null, 192), Word("33331131", 184, null, 192), Word("31331111", 184, null, 192), Word("13113333", 184, null, 192) });

        public static DsdNeoChannel Dpmr(double fs = 48000) => new(fs, DsdNeoFrontEnd.Cutoff6k25, new DsdNeoSymbolSampler(20, DsdNeoTaps.Nxdn, 20),
            new[] { Word("111333331133131131111313", 372), Word("333111113311313313333131", 372), Word("113333131331", 372), Word("331111313113", 372) });

        public static DsdNeoChannel X2Tdma(double fs = 48000) => new(fs, DsdNeoFrontEnd.Cutoff12k5, new DsdNeoSymbolSampler(10, null, 10),
            new[] { Word("113131333331313331113311", 108), Word("331313111113131113331133", 108), Word("313113333111111133333313", 108), Word("131331111333333311111131", 108) });

        /// <summary>Baseband I/Q in, symbol levels (nominally -3, -1, 1, 3) appended to <paramref name="symbols"/>.</summary>
        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q, List<float> symbols) { _sink = symbols; _front.Process(i, q); }

        /// <summary>One discriminator sample of a <see cref="DsdNeoFrontEnd"/> with this channel's <see cref="CutoffHz"/>.</summary>
        internal void Push(float disc, List<float> symbols)
        {
            _sampler.Push(disc);
            while (_sampler.Ready) Symbol(_sampler.Next(_held > 0), symbols);
        }

        private void Symbol(float symbol, List<float> output)
        {
            _sym[_n & 255] = symbol; _n++; Symbols++;
            if (_held > 0) _held--;
            _signs = (_signs << 1) | (symbol > _sampler.Centre0 ? 1u : 0u);
            Hunt();
            // noCarrier of DSD-neo: the sync word's levels and the matched filter are forgotten
            if (_since < 1800) _since++; else if (_sampler.Matched) { _sampler.Matched = false; _sampler.ResetLevels(); }
            while (_n - _out > Delay) Emit(output);
        }

        private void Hunt()
        {
            if (_n < Delay) return;
            // our addition to DSD-neo's exact match: also about the middle of the word, for a signal the frequency correction has not yet caught up with
            foreach (var s in _syncs)
            {
                if (_n < s.Length) continue;
                var middle = _sampler.Centre0; var w = _signs & s.Mask;
                if (w != s.Word)
                {
                    float lo = float.MaxValue, hi = float.MinValue;
                    for (var k = 1; k <= s.Length; k++) { var v = _sym[(_n - k) & 255]; lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
                    middle = (lo + hi) / 2; w = 0;
                    for (var k = s.Length; k >= 1; k--) w = (w << 1) | (_sym[(_n - k) & 255] > middle ? 1u : 0u);
                    if (w != s.Word) continue;
                }
                if (s.Period > 0)
                {
                    var d = _n - s.LastHit; var repeated = false;
                    foreach (var other in _syncs)
                    {
                        var od = _n - other.LastHit;
                        for (var k = 1; k <= 3; k++) if (other.Period == s.Period && Math.Abs(od - k * s.Period) <= 2) repeated = true;
                    }
                    s.LastHit = _n;
                    if (!repeated) continue;
                }
                Accept(s); return;
            }
        }

        private void Accept(Sync s)
        {
            float pos = 0, neg = 0; int np = 0, nn = 0;
            for (var k = 0; k < s.Length; k++)
            {
                var v = _sym[(_n - s.Length + k) & 255];
                if (s.Levels[k] == 3) { pos += v; np++; } else if (s.Levels[k] == -3) { neg += v; nn++; }
            }
            if (np == 0 || nn == 0) return;
            var high = pos / np; var low = neg / nn; if (high - low < 1) return;
            _high = high; _low = low; _centre = (high + low) / 2;
            _sampler.Matched = true; _sampler.SetLevels(high, low);
            _since = 0; _held = s.Hold; Synced++;
        }

        private void Emit(List<float> output)
        {
            var symbol = _sym[_out & 255];
            float centre = _centre, high = _high, low = _low;
            if (_since >= 1800)
            {
                // no sync seen: levels from the symbols around this one, as DSD-neo's hunt does
                for (var k = 0; k < Delay; k++) _sorted[k] = _sym[(_out + k) & 255];
                Array.Sort(_sorted);
                low = (_sorted[1] + _sorted[2] + _sorted[3]) / 3; high = (_sorted[Delay - 2] + _sorted[Delay - 3] + _sorted[Delay - 4]) / 3; centre = (high + low) / 2;
            }
            _out++;
            var reference = (symbol > centre ? high - centre : centre - low) * 0.625f;      // the upper and lower decision thresholds of DSD-neo
            output.Add(reference > 1e-3f ? (symbol - centre) / reference * 2 : 0);
        }
    }
}
