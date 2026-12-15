using System;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// DTMF with short tones (20 ms and up, gaps down to 5 ms). A Goertzel filter for each of the 8 frequencies runs on a 16 ms window
    /// that slides every 2.5 ms; a digit is a row tone and a column tone that clearly beat the rest, it must hold for two steps in a row, and it is reported once
    /// when the tone ends or changes. Extended digits A-D are included.
    /// </summary>
    public sealed class DtmfFastDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int Window = 128, Hop = 20;                       // 16 ms, 2.5 ms
        private static readonly double[] Rows = { 697, 770, 852, 941 };
        private static readonly double[] Cols = { 1209, 1336, 1477, 1633 };
        private static readonly char[,] Keys = { { '1', '2', '3', 'A' }, { '4', '5', '6', 'B' }, { '7', '8', '9', 'C' }, { '*', '0', '#', 'D' } };

        private readonly double[] _coeff = new double[8];
        private readonly short[] _ring = new short[Window];
        private int _pos, _filled, _sinceHop;
        private char _cur = '\0'; private int _curRun, _quiet;
        private char _emitted = '\0';
        private int _count;

        public event Action<string>? Text;
        public event Action<string>? Info;

        public DtmfFastDecoder()
        {
            for (var i = 0; i < 4; i++) { _coeff[i] = 2 * Math.Cos(2 * Math.PI * Rows[i] / Fs); _coeff[4 + i] = 2 * Math.Cos(2 * Math.PI * Cols[i] / Fs); }
            Info?.Invoke(Loc.T("DTMF veloce · in ascolto…", "Fast DTMF · listening…"));
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _ring[_pos] = s; _pos = (_pos + 1) % Window; if (_filled < Window) _filled++;
                if (_filled < Window || ++_sinceHop < Hop) continue;
                _sinceHop = 0;
                Step();
            }
        }

        private void Step()
        {
            var p = new double[8]; double total = 0;
            for (var k = 0; k < 8; k++)
            {
                double s1 = 0, s2 = 0;
                for (var i = 0; i < Window; i++)
                {
                    var x = _ring[(_pos + i) % Window] * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (Window - 1)));
                    var s0 = x + _coeff[k] * s1 - s2; s2 = s1; s1 = s0;
                }
                p[k] = s1 * s1 + s2 * s2 - _coeff[k] * s1 * s2; total += p[k];
            }
            int r = 0, c = 4;
            for (var i = 1; i < 4; i++) { if (p[i] > p[r]) r = i; if (p[4 + i] > p[c]) c = 4 + i; }
            double Second(int from) { double m = 0; for (var i = from; i < from + 4; i++) if (i != (from == 0 ? r : c) && p[i] > m) m = p[i]; return m; }
            var strong = p[r] > 1e9 && p[c - 0] > 1e9 && p[r] > 6 * Second(0) && p[c] > 6 * Second(4)
                         && p[r] + p[c] > 0.55 * total && Math.Max(p[r], p[c]) < 30 * Math.Min(p[r], p[c]);
            var key = strong ? Keys[r, c - 4] : '\0';
            if (key != '\0')
            {
                _quiet = 0;
                if (key == _cur) _curRun++; else { _cur = key; _curRun = 1; }
                // two steps in a row (5 ms) and the same key: the tone is real; report it once per tone
                if (_curRun >= 2 && _emitted != key) { _emitted = key; _count++; Text?.Invoke(key.ToString()); }
            }
            else
            {
                if (++_quiet >= 2) { _emitted = '\0'; _cur = '\0'; _curRun = 0; }
            }
        }

        public void Dispose() { }
    }
}
