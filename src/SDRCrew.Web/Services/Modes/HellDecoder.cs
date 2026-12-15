using System;
using System.Globalization;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Hellschreiber: the text is sent as a picture, 14 pixels per column, every pixel a short burst of tone (on-off keying, Feld Hell)
    /// or the higher of two tones (FSK Hell). The receiver does not read letters: it rebuilds the picture, so you read the text
    /// yourself, as with the original machine. The tone is found from the spectrum, the pixel clock is free-running at the nominal
    /// rate, and the 14 pixel rows are rotated so that the blank rows of the font sit at the top and bottom.
    /// </summary>
    public sealed class HellDecoder : IImageDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int Rows = 14;
        private const int Columns = 140;                       // pixels per picture line (20 characters)

        private readonly double _pixelRate;                    // pixels per second
        private readonly bool _fsk;
        private readonly AudioSpectrum _spectrum = new(2048, Fs, 0.6);
        private readonly FskFrontEnd? _front;

        // OOK
        private bool _locked; private double _f0, _ph; private int _misses;
        private double _i1, _q1, _i2, _q2;
        private readonly double _alpha;
        private double _peak = 1, _floor = 0;

        // pixel clock + picture
        private double _clock;
        private double _acc; private int _accN;
        private readonly double[] _col = new double[Rows * Columns + Rows];   // the pixel stream of one picture line, in time order
        private int _pix;
        private readonly double[] _rowEnergy = new double[Rows];
        private int _offset;                                    // row rotation
        private bool _started;
        private long _lastSignal;
        private long _t;
        private string _lastInfo = "";

        public event Action<string>? Text;
        public event Action<string>? Info;
        public event Action<int>? ImageStarted;
        public event Action<byte[]>? LineDecoded;
        public event Action? ImageEnded;

        public HellDecoder(double pixelRate, bool fsk)
        {
            _pixelRate = pixelRate; _fsk = fsk;
            _alpha = 1 - Math.Exp(-2 * Math.PI * Math.Min(pixelRate * 0.9, 400) / Fs);
            if (fsk) _front = new FskFrontEnd(pixelRate / 2, new double[] { 122.5, 105, 85, 170, 200, 245, 70, 60, 50, 35 });
            else _spectrum.BlockDone += OnSpectrum;
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        private void OnSpectrum()
        {
            var p = _spectrum.Power;
            var w = Math.Max(2, (int)Math.Round(_pixelRate * 1.2 / _spectrum.BinHz));
            var n = p.Length; var sm = new double[n]; double run = 0;
            for (var i = 0; i < n; i++) { run += p[i]; if (i >= w) run -= p[i - w]; sm[i] = run / Math.Min(w, i + 1); }
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3200);
            var median = ModeDsp.Median(sm, lo, hi) + 1e-9;
            var k = lo + w;
            for (var i = lo + w; i < hi; i++) if (sm[i] > sm[k]) k = i;
            if (sm[k] / median < 9) { if (++_misses >= 6) Lock(false, 0); return; }
            _misses = 0;
            var f = (k - w / 2.0) * _spectrum.BinHz;
            if (!_locked || Math.Abs(f - _f0) > 40) Lock(true, f);
        }

        private void Lock(bool locked, double f)
        {
            _locked = locked; if (locked) _f0 = f;
            SetInfo(locked ? string.Format(CultureInfo.InvariantCulture, "Hell {0:0.#} px/s · {1:0} Hz", _pixelRate, _f0) : Loc.T("Nessun segnale Hell", "No Hell signal"));
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            if (_fsk)
            {
                _front!.Feed(pcm, d => Pixel(0.5 - d * 0.5, true));      // the keyed pixel is the lower tone
                if (!_front.Locked) { _t += pcm.Length; if (_started && _t - _lastSignal > Fs * 6) End(); }
                if (_front.Locked) SetInfo(string.Format(CultureInfo.InvariantCulture, "FSK Hell {0:0.#} px/s · {1:0}/{2:0} Hz", _pixelRate, _front.FLow, _front.FHigh));
                return;
            }
            _spectrum.Feed(pcm);
            if (!_locked) { if (_started && _t - _lastSignal > Fs * 6) End(); _t += pcm.Length; return; }
            var w = 2 * Math.PI * _f0 / Fs;
            foreach (var s in pcm)
            {
                _ph += w; if (_ph > 2 * Math.PI) _ph -= 2 * Math.PI;
                _i1 += _alpha * (s * Math.Cos(_ph) - _i1); _i2 += _alpha * (_i1 - _i2);
                _q1 += _alpha * (s * -Math.Sin(_ph) - _q1); _q2 += _alpha * (_q1 - _q2);
                var env = Math.Sqrt(_i2 * _i2 + _q2 * _q2);
                _peak = env > _peak ? env : _peak * 0.99995 + env * 0.00005;
                _floor = env < _floor ? env : _floor * 0.99998 + env * 0.00002 + 1e-9;
                var v = (env - _floor) / Math.Max(_peak - _floor, 1e-6);
                _t++;
                Pixel(v, false);
            }
        }

        // v in 0..1: how much tone there is; called once per audio sample, averaged over each pixel
        private void Pixel(double v, bool fsk)
        {
            if (fsk) _t++;
            _acc += v; _accN++;
            _clock += _pixelRate / Fs;
            if (_clock < 1) return;
            _clock -= 1;
            var px = Math.Clamp(_acc / Math.Max(_accN, 1), 0, 1); _acc = 0; _accN = 0;
            if (px > 0.35) _lastSignal = _t;
            if (!_started && _lastSignal > 0 && _t - _lastSignal < Fs) { _started = true; ImageStarted?.Invoke(Columns); }
            if (!_started) return;
            _col[_pix] = px;
            _pix++;
            if (_pix >= Rows * Columns + Rows) EmitBlock();
            if (_t - _lastSignal > Fs * 8) End();
        }

        private void EmitBlock()
        {
            // the pixel stream has no marker for where a column starts; the font leaves four blank rows (two above and two below each
            // letter), so the position of the least active run of four pixels in every 14 shows where the columns begin
            // text is sparse: if most of the picture is "on" the tones are the other way round (the other sideband), so invert it
            double mean = 0; for (var k = 0; k < _col.Length; k++) mean += _col[k];
            if (mean / _col.Length > 0.6) for (var k = 0; k < _col.Length; k++) _col[k] = 1 - _col[k];
            // stretch the contrast between the quiet floor and the keyed pixels
            var sorted = (double[])_col.Clone(); Array.Sort(sorted);
            var lo = sorted[sorted.Length / 10]; var hi = sorted[sorted.Length * 97 / 100];
            if (hi - lo > 0.05) for (var k = 0; k < _col.Length; k++) _col[k] = Math.Clamp((_col[k] - lo) / (hi - lo), 0, 1);
            Array.Clear(_rowEnergy);
            for (var k = 0; k < _col.Length; k++) _rowEnergy[k % Rows] += _col[k];
            var m0 = 0; var bestE = double.MaxValue;
            for (var m = 0; m < Rows; m++)
            {
                var e = _rowEnergy[m] + _rowEnergy[(m + 1) % Rows] + _rowEnergy[(m + 2) % Rows] + _rowEnergy[(m + 3) % Rows];
                if (e < bestE) { bestE = e; m0 = m; }
            }
            var start = (m0 + 2) % Rows;                      // stream index of a pixel in row 0
            for (var row = 0; row < Rows; row++)
            {
                var line = new byte[Columns];
                for (var c = 0; c < Columns; c++) line[c] = (byte)(255 - Math.Clamp(_col[start + c * Rows + (Rows - 1 - row)], 0, 1) * 255);   // a column is sent bottom to top; tone = dark ink on white
                LineDecoded?.Invoke(line);
            }
            for (var gap = 0; gap < 3; gap++) LineDecoded?.Invoke(NewBlank());
            Array.Clear(_col); _pix = 0;
        }

        private static byte[] NewBlank() { var b = new byte[Columns]; Array.Fill(b, (byte)255); return b; }

        private void End()
        {
            if (!_started) return;
            if (_pix >= Rows * 20) { for (var k = _pix; k < _col.Length; k++) _col[k] = 0; EmitBlock(); }   // the last, partly filled line
            _started = false; _pix = 0; Array.Clear(_col);
            ImageEnded?.Invoke();
            SetInfo(Loc.T("Segnale terminato", "Signal ended"));
        }

        public void Dispose() { }
    }
}
