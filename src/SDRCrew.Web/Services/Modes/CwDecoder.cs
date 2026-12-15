using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Morse code decoder: the strongest narrow tone between 300 and 1500 Hz is followed, its envelope is thresholded
    /// adaptively, and the dot length (speed) is tracked from the marks it hears, so it follows operators from about
    /// 5 to 45 words per minute without any setting.
    /// </summary>
    public sealed class CwDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;

        private static readonly Dictionary<string, char> Morse = new()
        {
            [".-"] = 'A', ["-..."] = 'B', ["-.-."] = 'C', ["-.."] = 'D', ["."] = 'E', ["..-."] = 'F', ["--."] = 'G', ["...."] = 'H',
            [".."] = 'I', [".---"] = 'J', ["-.-"] = 'K', [".-.."] = 'L', ["--"] = 'M', ["-."] = 'N', ["---"] = 'O', [".--."] = 'P',
            ["--.-"] = 'Q', [".-."] = 'R', ["..."] = 'S', ["-"] = 'T', ["..-"] = 'U', ["...-"] = 'V', [".--"] = 'W', ["-..-"] = 'X',
            ["-.--"] = 'Y', ["--.."] = 'Z',
            ["-----"] = '0', [".----"] = '1', ["..---"] = '2', ["...--"] = '3', ["....-"] = '4', ["....."] = '5', ["-...."] = '6',
            ["--..."] = '7', ["---.."] = '8', ["----."] = '9',
            [".-.-.-"] = '.', ["--..--"] = ',', ["..--.."] = '?', [".----."] = '\'', ["-.-.--"] = '!', ["-..-."] = '/', ["-.--."] = '(',
            ["-.--.-"] = ')', [".-..."] = '&', ["---..."] = ':', ["-.-.-."] = ';', ["-...-"] = '=', [".-.-."] = '+', ["-....-"] = '-',
            ["..--.-"] = '_', [".-..-."] = '"', ["...-..-"] = '$', [".--.-."] = '@',
            ["...-.-"] = '→',     // SK (end of contact)
        };

        private readonly AudioSpectrum _spectrum = new(2048, Fs, 0.6);
        private double _tone;
        private bool _toneLocked;
        private double _ph;
        private double _i1, _q1, _i2, _q2;
        private readonly double _alpha = 1 - Math.Exp(-2 * Math.PI * 70.0 / Fs);

        private double _signal = 1, _noise = 0.01;
        private bool _key;
        private long _t, _edge;
        private double _dot = Fs * 0.08;           // samples per dot, starts at 15 wpm
        private readonly StringBuilder _symbol = new();
        private bool _spaceSent = true;
        private string _lastInfo = "";

        public event Action<string>? Text;
        public event Action<string>? Info;

        public CwDecoder()
        {
            _spectrum.BlockDone += OnSpectrum;
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private void OnSpectrum()
        {
            var p = _spectrum.Power;
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(1500);
            var median = ModeDsp.Median(p, lo, hi) + 1e-9;
            var k = lo;
            for (var i = lo; i < hi; i++) if (p[i] > p[k]) k = i;
            if (p[k] / median < 25) { SetInfo(Loc.T("Nessun segnale CW", "No CW signal")); _toneLocked = false; return; }
            var f = (k + (p[k + 1] - p[k - 1]) / (p[k - 1] + p[k] + p[k + 1])) * _spectrum.BinHz;
            if (!_toneLocked || (!_key && Math.Abs(f - _tone) > 25)) { _tone = f; _toneLocked = true; }
            SetInfo(string.Format(CultureInfo.InvariantCulture, "CW {0:0} Hz · {1:0} WPM", _tone, 1.2 * Fs / _dot));
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _spectrum.Feed(pcm);
            if (!_toneLocked) return;
            var w = 2 * Math.PI * _tone / Fs;
            foreach (var s in pcm)
            {
                _ph += w; if (_ph > 2 * Math.PI) _ph -= 2 * Math.PI;
                _i1 += _alpha * (s * Math.Cos(_ph) - _i1); _i2 += _alpha * (_i1 - _i2);
                _q1 += _alpha * (s * -Math.Sin(_ph) - _q1); _q2 += _alpha * (_q1 - _q2);
                var env = Math.Sqrt(_i2 * _i2 + _q2 * _q2);
                // signal: fast attack / slow decay peak; noise: slow floor
                _signal = env > _signal ? env : _signal * 0.99995 + env * 0.00005;
                _noise = env < _noise ? env : _noise * 0.99998 + env * 0.00002;
                var thr = _noise + 0.5 * (_signal - _noise);
                var floor = _signal > _noise * 3;                   // a clear key-down above the floor
                var on = _key ? env > _noise + 0.35 * (_signal - _noise) : env > thr;
                on &= floor;
                _t++;
                if (on != _key) { Edge(on); _key = on; _edge = _t; }
                else if (!_key) Silence();
            }
        }

        private void Edge(bool keyDown)
        {
            var len = _t - _edge;
            if (keyDown)
            {
                // a gap just ended: letter gap or word gap decided by its length
                if (_symbol.Length > 0 && len >= 2 * _dot) FlushSymbol();
                if (len >= 5 * _dot && !_spaceSent) { Text?.Invoke(" "); _spaceSent = true; }
            }
            else
            {
                if (len < 0.35 * _dot) return;                      // a click
                if (len < 2 * _dot) { _symbol.Append('.'); _dot = 0.7 * _dot + 0.3 * len; }
                else { _symbol.Append('-'); _dot = 0.7 * _dot + 0.3 * (len / 3.0); }
                _dot = Math.Clamp(_dot, Fs * 0.02, Fs * 0.25);
            }
        }

        private void Silence()
        {
            var len = _t - _edge;
            if (_symbol.Length > 0 && len >= 2.5 * _dot) FlushSymbol();
            if (len >= 6 * _dot && !_spaceSent) { Text?.Invoke(" "); _spaceSent = true; }
        }

        private void FlushSymbol()
        {
            var code = _symbol.ToString(); _symbol.Clear();
            Text?.Invoke(Morse.TryGetValue(code, out var c) ? c.ToString() : "·");
            _spaceSent = false;
        }

        public void Dispose() { }
    }
}
