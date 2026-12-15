using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// SELCAL, the aircraft selective call on HF radiotelephone channels: four letters sent as two pulses of one second, each pulse made of
    /// two of sixteen tones sounding together (A..S, 312.6 Hz to 1479.1 Hz), with 0.2 s between the pulses. The decoder measures the
    /// sixteen tones every 0.1 s and reports "AB-CD" when two pairs follow one another.
    /// </summary>
    public sealed class SelcalDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int Block = Fs / 10;                       // 0.1 s
        private static readonly string Letters = "ABCDEFGHJKLMPQRS";
        private static readonly double[] Tones = { 312.6, 346.7, 384.6, 426.6, 473.2, 524.8, 582.1, 645.7, 716.1, 794.3, 881.0, 977.2, 1083.9, 1202.3, 1333.5, 1479.1 };

        // the dial of an SSB receiver is rarely exact, so the whole comb of tones is also tried a few Hz up and down
        private static readonly double[] Offsets = { 0, -6, 6, -12, 12, -18, 18, -24, 24, -30, 30 };
        private readonly double[][] _coeff = new double[Offsets.Length][];
        private readonly short[] _buf = new short[Block];
        private int _fill;

        private string _pair = "";                              // the pair currently sounding
        private int _run;                                       // blocks it has lasted
        private string _first = "";
        private int _gap;                                       // blocks since the first pair ended

        public event Action<string>? Text;
        public event Action<string>? Info;

        public SelcalDecoder()
        {
            for (var o = 0; o < Offsets.Length; o++)
            {
                _coeff[o] = new double[16];
                for (var i = 0; i < 16; i++) _coeff[o][i] = 2 * Math.Cos(2 * Math.PI * (Tones[i] + Offsets[o]) / Fs);
            }
            Info?.Invoke(Loc.T("In ascolto dei toni SELCAL…", "Listening for SELCAL tones…"));
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _buf[_fill++] = s;
                if (_fill < Block) continue;
                _fill = 0;
                Analyse();
            }
        }

        private void Analyse()
        {
            // keep the offset at which the two strongest tones are loudest
            var p = new double[16];
            var bestScore = -1.0;
            for (var o = 0; o < Offsets.Length; o++)
            {
                var q = new double[16];
                for (var i = 0; i < 16; i++)
                {
                    double s1 = 0, s2 = 0;
                    var c = _coeff[o][i];
                    foreach (var x in _buf) { var s0 = x + c * s1 - s2; s2 = s1; s1 = s0; }
                    q[i] = s1 * s1 + s2 * s2 - c * s1 * s2;
                }
                var top = q.OrderByDescending(v => v).Take(2).Sum();
                if (top > bestScore) { bestScore = top; p = q; }
            }
            // the two strongest tones, both clearly above the rest (their levels can differ a lot after the radio and voice-channel filtering)
            var order = Enumerable.Range(0, 16).OrderByDescending(i => p[i]).ToArray();
            var a = order[0]; var b = order[1]; var third = p[order[2]];
            var pair = "";
            if (p[b] > 3 * third && p[b] > 0.01 * p[a] && p[a] > 1e9)
                pair = a < b ? $"{Letters[a]}{Letters[b]}" : $"{Letters[b]}{Letters[a]}";

            if (pair.Length > 0 && pair == _pair) _run++;
            else
            {
                // a pair that sounded for at least 0.6 s is a real pulse
                if (_pair.Length > 0 && _run >= 6) Pulse(_pair);
                _pair = pair; _run = pair.Length > 0 ? 1 : 0;
            }
            if (_first.Length > 0 && pair.Length == 0) { _gap++; if (_gap > 12) _first = ""; }
        }

        private void Pulse(string pair)
        {
            if (_first.Length > 0 && _gap <= 12 && pair != _first)
            {
                Text?.Invoke($"SELCAL {_first}-{pair}\n");
                _first = "";
            }
            else { _first = pair; }
            _gap = 0;
        }

        public void Dispose() { }
    }
}
