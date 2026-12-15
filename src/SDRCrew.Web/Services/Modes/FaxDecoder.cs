using System;
using System.Collections.Generic;
using System.Globalization;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>A decoder that builds a picture, line by line (weather fax).</summary>
    public interface IImageDecoder : IStreamDecoder
    {
        /// <summary>A new picture starts: its width in pixels.</summary>
        event Action<int>? ImageStarted;
        /// <summary>One more line (grey values, left to right).</summary>
        event Action<byte[]>? LineDecoded;
        /// <summary>The picture is complete (stop tone) or the signal went away.</summary>
        event Action? ImageEnded;
    }

    /// <summary>
    /// HF weather fax (WEFAX), 120 lines per minute: black is 1500 Hz and white 2300 Hz around a 1900 Hz subcarrier. The start tone
    /// (300 Hz for index of cooperation 576, 675 Hz for 288) announces a picture, the phasing lines give the start of the line, and
    /// the stop tone (450 Hz) ends it. Tune the receiver 1.9 kHz below the published carrier frequency (USB).
    /// </summary>
    public sealed class FaxDecoder : IImageDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private double _lineF = Fs / 2.0;                  // samples per line: 120 lines per minute unless the signal turns out slower or faster; refined while receiving
        private int LineSamples => (int)Math.Round(_lineF);
        private byte[]? _prevRow;
        private double _lineBase = Fs / 2.0;                // the line length the picture started with: corrections stay within 1.5 %
        private double _slant;                               // smoothed shift, in pixels, between one line and the next
        private const double Centre = 1900, Black = 1500, White = 2300;

        private readonly int _width;                      // pixels per line: pi * IOC
        private readonly bool _ioc288;

        // FM demodulator
        private double _ph;
        private double _i1, _q1, _i2, _q2, _prevI, _prevQ;
        private readonly double _alpha = 1 - Math.Exp(-2 * Math.PI * 800.0 / Fs);
        private double _lum;                              // smoothed luminance 0..1

        // history of the last lines
        private readonly float[] _ring = new float[Fs * 6];
        private long _t;

        // tone / pulse analysis
        private bool _above; private int _cross; private int _winSamples;
        private double _toneRate;
        private int _toneRun;
        private enum State { Idle, StartTone, Phasing, Image }
        private State _state = State.Idle;
        private long _lastPulse = -1; private int _pulses; private long _lowSince;
        private long _nextLineEnd, _imageStart;
        private int _lines;
        private int _stopRun, _blackRun;
        // stop tone (450 Hz), looked for directly in the audio: the FM demodulator cannot see it (it lies below the black level)
        private const double StopHz = 450;
        private readonly double _stopCoeff = 2 * Math.Cos(2 * Math.PI * StopHz / Fs);
        private double _g1, _g2, _gSumSq; private int _gCount;
        private int _stopToneRun;
        private long _freeBlockUntil;                        // after a stop tone: no picture is guessed from the audio until a new start tone
        private string _lastInfo = "";

        // picture caught in mid-transmission (no start tone): the line rate is measured from the picture itself
        private readonly float[] _free = new float[Fs * 24];
        private int _freeCount;
        private long _freeNext = Fs * 12;
        private double _lo = 0, _hi = 1;                    // levels of black and white, learnt from the picture

        public event Action<string>? Text;
        public event Action<string>? Info;
        public event Action<int>? ImageStarted;
        public event Action<byte[]>? LineDecoded;
        public event Action? ImageEnded;

        public FaxDecoder(bool ioc288)
        {
            _ioc288 = ioc288;
            _width = (int)Math.Round(Math.PI * (ioc288 ? 288 : 576));
            SetInfo(Loc.T("In attesa del tono di avvio…", "Waiting for the start tone…"));
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                StopToneStep(s);
                Demod(s);
                _ring[(int)(_t % _ring.Length)] = (float)_lum;
                _t++;
                Analyse();
            }
        }

        // Goertzel at 450 Hz over windows of 0.25 s: a pure tone gives a ratio near 1, a picture or noise stays far below
        private void StopToneStep(short s)
        {
            var g = s + _stopCoeff * _g1 - _g2; _g2 = _g1; _g1 = g; _gSumSq += (double)s * s;
            if (++_gCount < Fs / 4) return;
            var n = _gCount;
            var power = _g1 * _g1 + _g2 * _g2 - _stopCoeff * _g1 * _g2;
            var ratio = _gSumSq > 1e3 ? power / (_gSumSq * n / 2.0) : 0;
            _g1 = _g2 = _gSumSq = 0; _gCount = 0;
            if (_state == State.Image && ratio > 0.5)
            {
                if (++_stopToneRun >= 3) { _stopToneRun = 0; _freeBlockUntil = _t + 150L * Fs; End(); }   // the picture is saved; wait for the next start tone
            }
            else _stopToneRun = 0;
        }

        private void Demod(short s)
        {
            _ph += 2 * Math.PI * Centre / Fs; if (_ph > 2 * Math.PI) _ph -= 2 * Math.PI;
            var i = s * Math.Cos(_ph); var q = -s * Math.Sin(_ph);
            _i1 += _alpha * (i - _i1); _i2 += _alpha * (_i1 - _i2);
            _q1 += _alpha * (q - _q1); _q2 += _alpha * (_q1 - _q2);
            // instantaneous frequency from the phase step
            var re = _i2 * _prevI + _q2 * _prevQ; var im = _q2 * _prevI - _i2 * _prevQ;
            _prevI = _i2; _prevQ = _q2;
            var f = Centre + Math.Atan2(im, re) * Fs / (2 * Math.PI);
            var l = Math.Clamp((f - Black) / (White - Black), 0, 1);
            _lum += 0.5 * (l - _lum);
        }

        private void Analyse()
        {
            // tone rate: zero crossings of the luminance per window of 0.25 s
            var above = _above ? _lum > 0.32 : _lum > 0.68;      // hysteresis: noise must not count as crossings
            if (above != _above) { _cross++; _above = above; }
            if (++_winSamples >= Fs / 4)
            {
                _toneRate = _cross * 4.0;                   // crossings per second
                _cross = 0; _winSamples = 0;
                OnWindow();
            }
            // phasing pulses: a short white pulse after a long black stretch (hysteresis again, against noise)
            if (_lowSince < 0) { if (_lum < 0.3) _lowSince = _t; }
            else if (_lum > 0.7)
            {
                if (_t - _lowSince > LineSamples * 0.6 && (_state == State.StartTone || _state == State.Phasing)) OnPulse(_t);
                _lowSince = -1;
            }
            // the phasing lines stop: the picture starts on the line after the last phasing pulse
            if (_state == State.Phasing && _pulses >= 4 && _t - _lastPulse > LineSamples + 240)
            {
                _state = State.Image; _lines = 0; _stopRun = 0;
                _lineBase = _lineF; _nextLineEnd = _lastPulse + 2L * LineSamples; _prevRow = null; _slant = 0;
                ImageStarted?.Invoke(_width);
                SetInfo(Loc.T("Ricezione immagine", "Receiving picture") + $" ({(_ioc288 ? "IOC 288" : "IOC 576")}, 120 LPM)");
            }
            if (_state == State.Idle && _t >= _freeBlockUntil) FreeRun();
            if (_state == State.Image && _t >= _nextLineEnd) EmitLine();
        }

        private void OnWindow()
        {
            if (_state == State.Image && _toneRate < 4 && _lum < 0.05) { _blackRun++; if (_blackRun >= 80) { End(); return; } }
            else _blackRun = 0;

            var startRate = _ioc288 ? 1350 : 600;
            var isStart = Math.Abs(_toneRate - startRate) < startRate * 0.12;
            var isStop = Math.Abs(_toneRate - 900) < 90;
            switch (_state)
            {
                case State.Idle:
                    _toneRun = isStart ? _toneRun + 1 : 0;
                    if (_toneRun >= 8) { _freeBlockUntil = 0; _state = State.StartTone; _pulses = 0; _lastPulse = -1; SetInfo(Loc.T("Tono di avvio ricevuto", "Start tone received")); }
                    break;
                case State.StartTone:
                    if (!isStart && _toneRate < 60) { _state = State.Phasing; SetInfo(Loc.T("Fasatura…", "Phasing…")); }
                    break;
                case State.Image:
                    _stopRun = isStop ? _stopRun + 1 : 0;
                    if (_stopRun >= 4) { End(); }
                    break;
            }
        }

        private void OnPulse(long t)
        {
            if (_state == State.StartTone) _state = State.Phasing;
            if (_lastPulse >= 0 && Math.Abs(t - _lastPulse - LineSamples) < 40) _pulses++;
            else _pulses = 1;
            _lastPulse = t;
        }

        private void FreeRun()
        {
            // keep the last 24 s of luminance; every 4 s look for a repeating line structure (60, 90, 120 or 240 lines per minute)
            if (_freeCount < _free.Length) _free[_freeCount++] = (float)_lum;
            else { Array.Copy(_free, Fs, _free, 0, _free.Length - Fs); _freeCount = _free.Length - Fs; _free[_freeCount++] = (float)_lum; }
            if (_t < _freeNext || _freeCount < Fs * 12) return;
            _freeNext = _t + Fs * 4;
            var n = _freeCount;
            // the carrier must be there and the picture must vary
            double mean = 0; for (var i = 0; i < n; i++) mean += _free[i]; mean /= n;
            double var0 = 0; for (var i = 0; i < n; i++) { var d = _free[i] - mean; var0 += d * d; }
            if (var0 / n < 0.004) return;
            // a picture that repeats every line also repeats every two lines: take the highest line rate that still correlates well
            var found = new List<(int Lag, double R)>();
            foreach (var lpm in new[] { 240, 120, 90, 60 })
            {
                var nominal = Fs * 60 / lpm;
                double rBest = 0; var lagBest = nominal;
                for (var lag = nominal - 24; lag <= nominal + 24; lag += 1)
                {
                    double r = 0;
                    var step = 4;
                    for (var i = 0; i + lag < n; i += step) r += (_free[i] - mean) * (_free[i + lag] - mean);
                    r /= (var0 / step);
                    if (r > rBest) { rBest = r; lagBest = lag; }
                }
                found.Add((lagBest, rBest));
            }
            double bestR = 0; foreach (var f in found) if (f.R > bestR) bestR = f.R;
            var bestLag = 0;
            foreach (var f in found) if (f.R >= 0.75 * bestR && f.R > 0.45) { bestLag = f.Lag; break; }      // the list runs from the fastest rate down
            if (bestR < 0.45 || bestLag == 0) { SetInfo(Loc.T("Segnale fax senza tono di avvio: cerco le righe…", "Fax signal without a start tone: looking for the lines…")); return; }
            _lineF = bestLag; _lineBase = bestLag;
            _state = State.Image; _lines = 0; _stopRun = 0;
            _nextLineEnd = _t + LineSamples; _prevRow = null; _slant = 0;
            ImageStarted?.Invoke(_width);
            SetInfo(Loc.T("Ricezione immagine", "Receiving picture") + $" ({Fs * 60.0 / _lineF:0} LPM)");
        }

        // Slant: if the line length is slightly wrong every line starts a little earlier or later against the picture, so the lines
        // lean. The shift of each line against the previous one is measured and fed back into the line length.
        private void Track(byte[] row)
        {
            if (_prevRow != null && _lines > 2)
            {
                var sads = new double[11];
                for (var sh = -5; sh <= 5; sh++)
                {
                    double sad = 0; var cnt = 0;
                    for (var x = 8; x < _width - 8; x += 2) { sad += Math.Abs(row[x + sh] - _prevRow[x]); cnt++; }
                    sads[sh + 5] = sad / cnt;
                }
                var best = 0; for (var i = 1; i < 11; i++) if (sads[i] < sads[best]) best = i;
                double second = double.MaxValue; for (var i = 0; i < 11; i++) if (Math.Abs(i - best) > 1 && sads[i] < second) second = sads[i];
                // only lines with sharp detail say anything about the shift: the best match must clearly beat the rest, and the line must have edges
                double edges = 0; for (var x = 8; x < _width - 8; x++) edges += Math.Abs(row[x] - row[x + 1]);
                edges /= _width - 16;
                if (edges > 3 && second > 1.1 * sads[best] + 0.5)
                {
                    _slant = 0.92 * _slant + 0.08 * (best - 5);
                    // content that drifts right line after line (positive shift) means each line starts too early: make the line longer
                    if (_lines % 6 == 0 && Math.Abs(_slant) > 0.2)
                        _lineF = Math.Clamp(_lineF + Math.Clamp(_slant, -1.5, 1.5) * _lineF / _width * 0.4, _lineBase * 0.985, _lineBase * 1.015);
                }
            }
            _prevRow = row;
        }

        private void EmitLine()
        {
            // the last four phasing pulses are followed by more phasing lines until the picture starts; the first lines are simply white/black
            var end = _nextLineEnd; var start = end - LineSamples;
            // learn black and white from the line itself (a tuning error moves both): slow tracking of the extremes
            double mn = 1, mx = 0;
            for (var k = start; k < end; k += 4) { var v = _ring[(int)(((k % _ring.Length) + _ring.Length) % _ring.Length)]; if (v < mn) mn = v; if (v > mx) mx = v; }
            if (_lines == 0) { _lo = 0; _hi = 1; }
            if (mx - mn > 0.25) { _lo = _lines < 3 ? mn : 0.9 * _lo + 0.1 * mn; _hi = _lines < 3 ? mx : 0.9 * _hi + 0.1 * mx; }
            var row = new byte[_width];
            for (var x = 0; x < _width; x++)
            {
                var a = start + (long)x * LineSamples / _width; var b = start + (long)(x + 1) * LineSamples / _width;
                double sum = 0; var n = 0;
                for (var k = a; k < Math.Max(b, a + 1); k++) { sum += _ring[(int)(((k % _ring.Length) + _ring.Length) % _ring.Length)]; n++; }
                row[x] = (byte)Math.Clamp(((sum / n) - _lo) / Math.Max(_hi - _lo, 0.1) * 255, 0, 255);
            }
            Track(row);
            _nextLineEnd += LineSamples; _lines++;
            LineDecoded?.Invoke(row);
            if (_lines >= 2400) End();
        }

        private void End()
        {
            if (_state != State.Image) return;
            _state = State.Idle; _toneRun = 0; _freeCount = 0; _freeNext = _t + Fs * 12;
            ImageEnded?.Invoke();
            SetInfo(Loc.T("Immagine completata: ", "Picture complete: ") + _lines + Loc.T(" righe", " lines"));
        }

        public void Dispose() { }
    }
}
