using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// A sequential-tone selective call system (one audio tone per digit, the tones one after the other): the tone of each digit,
    /// the tone that stands for "repeat the last digit" and the duration of one tone.
    /// The frequencies and durations come from the published tone charts of the signal identification community
    /// (sigidwiki.com, "Tone signaling charts"); the group and reset tones are not decoded.
    /// </summary>
    public sealed record FiveToneSystem(string Id, string Name, double WidthMs, string Labels, double[] Hz, int MaxTones)
    {
        /// <summary>Label of the tone that repeats the previous digit.</summary>
        public const char Repeat = 'E';

        public static readonly FiveToneSystem Ccir2 = new("ccir2", "CCIR-2 (CCIR-7)", 70, "0123456789E",
            new double[] { 1981, 1124, 1197, 1275, 1358, 1446, 1540, 1640, 1747, 1860, 2110 }, 5);
        public static readonly FiveToneSystem Pccir = new("pccir", "PCCIR", 100, "0123456789E",
            new double[] { 1981, 1124, 1197, 1275, 1358, 1446, 1540, 1640, 1747, 1860, 2110 }, 5);
        public static readonly FiveToneSystem Pdzvei = new("pdzvei", "PDZVEI", 70, "0123456789E",
            new double[] { 2200, 970, 1060, 1160, 1270, 1400, 1530, 1670, 1830, 2000, 2400 }, 5);
        public static readonly FiveToneSystem Euro = new("euro", "EURO", 100, "0123456789E",
            new double[] { 979.8, 903.1, 832.5, 767.4, 707.4, 652.0, 601.0, 554.0, 510.7, 470.8, 1062.9 }, 7);
        public static readonly FiveToneSystem Natel = new("natel", "NATEL", 70, "0123456789E",
            new double[] { 1633, 631, 697, 770, 852, 941, 1040, 1209, 1336, 1477, 1805 }, 5);
        public static readonly FiveToneSystem Modat = new("modat", "MODAT", 40, "0123456789E",
            new double[] { 637.5, 787.5, 937.5, 1087.5, 1237.5, 1387.5, 1537.5, 1687.5, 1837.5, 1987.5, 487.5 }, 5);
        public static readonly FiveToneSystem Ccitt = new("ccitt", "CCITT", 100, "0123456789ABCDE",
            new double[] { 400, 697, 770, 852, 941, 1209, 1335, 1477, 1633, 1800, 1900, 2000, 2100, 2200, 2300 }, 5);
        public static readonly FiveToneSystem Vdew = new("vdew", "VDEW", 100, "0123456789ABCDE",
            new double[] { 2280, 370, 450, 550, 675, 825, 1010, 1240, 1520, 1860, 2000, 2100, 2200, 2300, 2400 }, 5);
        // REACH "11th root of 2": ten tones, no repeat tone, 40 ms, five or six tones in a call; the high and the low set are two systems
        public static readonly FiveToneSystem ReachHigh = new("reachhi", "REACH HI", 40, "0123456789",
            new double[] { 2400, 2253, 2116, 1987, 1865, 1751, 1644, 1544, 1450, 1361 }, 6);
        public static readonly FiveToneSystem ReachLow = new("reachlo", "REACH LO", 40, "0123456789",
            new double[] { 1200, 1127, 1058, 993, 933, 876, 822, 772, 725, 681 }, 6);

        // the 16 symbol systems of the sequential tone selective call (0-9 digits, A group, B, C reset, D, E repeat, F); tone tables as published by the signal identification
        // community and in the literature; the tone duration is the nominal one (ZVEI 70 ms, CCIR 100 ms), the others are working values
        private const string Sixteen = "0123456789ABCDEF";
        public static readonly FiveToneSystem Zvei1 = new("zvei1", "ZVEI1", 70, Sixteen,
            new double[] { 2400, 1060, 1160, 1270, 1400, 1530, 1670, 1830, 2000, 2200, 2800, 810, 970, 885, 2600, 680 }, 5);
        public static readonly FiveToneSystem Zvei2 = new("zvei2", "ZVEI2", 70, Sixteen,
            new double[] { 2400, 1060, 1160, 1270, 1400, 1530, 1670, 1830, 2000, 2200, 885, 825, 740, 680, 970, 2600 }, 5);
        public static readonly FiveToneSystem Zvei3 = new("zvei3", "ZVEI3", 70, Sixteen,
            new double[] { 2400, 1060, 1160, 1270, 1400, 1530, 1670, 1830, 2000, 2200, 885, 810, 2800, 680, 970, 2600 }, 5);
        public static readonly FiveToneSystem Dzvei = new("dzvei", "DZVEI", 70, Sixteen,
            new double[] { 2200, 970, 1060, 1160, 1270, 1400, 1530, 1670, 1830, 2000, 825, 740, 2600, 885, 2400, 680 }, 5);
        public static readonly FiveToneSystem Pzvei = new("pzvei", "PZVEI", 70, Sixteen,
            new double[] { 2400, 1060, 1160, 1270, 1400, 1530, 1670, 1830, 2000, 2200, 970, 810, 2800, 885, 2600, 680 }, 5);
        public static readonly FiveToneSystem Ccir = new("ccir", "CCIR", 100, Sixteen,
            new double[] { 1981, 1124, 1197, 1275, 1358, 1446, 1540, 1640, 1747, 1860, 2400, 930, 2247, 991, 2110, 1055 }, 5);
        public static readonly FiveToneSystem Eea = new("eea", "EEA", 40, Sixteen,
            new double[] { 1981, 1124, 1197, 1275, 1358, 1446, 1540, 1640, 1747, 1860, 1055, 930, 2400, 991, 2110, 2247 }, 5);
        public static readonly FiveToneSystem Eia = new("eia", "EIA", 40, Sixteen,
            new double[] { 600, 741, 882, 1023, 1164, 1305, 1446, 1587, 1728, 1869, 2151, 2433, 2010, 2292, 459, 1091 }, 5);

        public static readonly IReadOnlyList<FiveToneSystem> All = new[] { Ccir2, Pccir, Pdzvei, Euro, Natel, Modat, Ccitt, Vdew, ReachHigh, ReachLow, Zvei1, Zvei2, Zvei3, Dzvei, Pzvei, Ccir, Eea, Eia };
    }

    /// <summary>
    /// Decoder of a <see cref="FiveToneSystem"/>: a short sliding Goertzel analysis picks the tone of each frame (it must hold most of the
    /// energy and stand well above the second best), a run of equal frames is one tone, tones that follow each other make a call.
    /// </summary>
    public sealed class FiveToneDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;

        private readonly FiveToneSystem _sys;
        private readonly int _n, _hop;
        private readonly double[] _coef;
        private readonly double[] _win;           // the last _n samples, oldest first (rebuilt each frame)
        private readonly short[] _ring;
        private int _fill, _sinceHop;
        private int _run = -1, _runFrames;
        private int _quiet;                       // frames since the last tone
        private readonly List<char> _seq = new();
        private readonly int _minRun, _maxRun, _gapFrames;
        private string _lastLine = "";
        private DateTime _lastLineAt;

        public event Action<string>? Text;
        public event Action<string>? Info;

        public FiveToneDecoder(FiveToneSystem sys)
        {
            _sys = sys;
            _n = (int)Math.Round(0.5 * sys.WidthMs * Fs / 1000);
            _hop = Math.Max(1, _n / 4);
            _ring = new short[_n];
            _win = new double[_n];
            _coef = sys.Hz.Select(f => 2 * Math.Cos(2 * Math.PI * f / Fs)).ToArray();
            var frameMs = 1000.0 * _hop / Fs;
            _minRun = 3;
            _maxRun = (int)Math.Ceiling(2.4 * sys.WidthMs / frameMs);        // a longer steady tone is not a call
            _gapFrames = (int)Math.Ceiling(1.2 * sys.WidthMs / frameMs);
            Info?.Invoke(sys.Name + ": " + Loc.T("in ascolto…", "listening…"));
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _ring[_fill] = s;
                _fill = (_fill + 1) % _n;
                if (++_sinceHop < _hop) continue;
                _sinceHop = 0;
                Frame();
            }
        }

        private void Frame()
        {
            var best = -1; double bestP = 0, second = 0, energy = 0;
            // the ring holds the last _n samples; _fill points at the oldest
            for (var i = 0; i < _n; i++) { var x = _ring[(_fill + i) % _n]; _win[i] = x; energy += (double)x * x; }
            if (energy / _n >= 30.0 * 30.0)
            {
                for (var k = 0; k < _coef.Length; k++)
                {
                    double s1 = 0, s2 = 0, c = _coef[k];
                    for (var i = 0; i < _n; i++)
                    {
                        var s0 = _win[i] + c * s1 - s2;
                        s2 = s1; s1 = s0;
                    }
                    var p = (s1 * s1 + s2 * s2 - c * s1 * s2) * 2 / (_n * energy);     // share of the frame's energy at this tone
                    if (p > bestP) { second = bestP; bestP = p; best = k; }
                    else if (p > second) second = p;
                }
                if (bestP < 0.45 || bestP < 3 * second) best = -1;
            }

            if (best >= 0 && best == _run) { _runFrames++; _quiet = 0; return; }
            EndRun();
            if (best >= 0) { _run = best; _runFrames = 1; _quiet = 0; }
            else if (++_quiet == _gapFrames) Flush();
        }

        private void EndRun()
        {
            var run = _run; var frames = _runFrames;
            _run = -1; _runFrames = 0;
            if (run < 0) return;
            if (frames >= _minRun && frames <= _maxRun)
            {
                _seq.Add(_sys.Labels[run]);
                if (_seq.Count >= _sys.MaxTones) Print();
            }
            else if (frames > _maxRun) _seq.Clear();     // a steady tone, not a call
        }

        private void Flush() { EndRun(); Print(); }

        private void Print()
        {
            if (_seq.Count >= 4)
            {
                var sb = new StringBuilder();
                char last = (char)0;
                foreach (var c in _seq)
                {
                    if (c == FiveToneSystem.Repeat && last != 0) sb.Append(last);
                    else { sb.Append(c); if (c != FiveToneSystem.Repeat) last = c; }
                }
                var line = string.Format("[{0:HH:mm:ss}] {1}: {2}", DateTime.UtcNow, _sys.Name, sb);
                // a call is often sent twice in a row: show it once
                var body = sb.ToString();
                if (!(body == _lastLine && DateTime.Now - _lastLineAt < TimeSpan.FromSeconds(4))) Text?.Invoke(line + (char)10);
                _lastLine = body; _lastLineAt = DateTime.Now;
                Info?.Invoke(_sys.Name + ": " + sb);
            }
            _seq.Clear();
        }

        public void Dispose() { }
    }
}
