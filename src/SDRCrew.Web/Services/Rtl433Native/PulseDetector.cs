using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Port of the OOK envelope, FM demodulator, adaptive-level pulse detector and classic FSK detector of rtl_433
    // (Tommy Vestermark, Benjamin Larsson, Christian W. Zuckschwerdt; GPL-2.0-or-later).
    /// <summary>A package of pulses and gaps (widths in samples), the input of the slicers. <see cref="Fsk"/> packages come from the frequency (FM) detector.</summary>
    public sealed class PulseData
    {
        public int SampleRate;
        public long Offset;
        public bool Fsk;
        /// <summary>FSK packages from the other detectors (min/max, hysteresis, median), tried in this order after the classic one; <see cref="Speculative"/> = the classic detector did not see FSK, so the OOK package that follows is dropped only if one of these decodes.</summary>
        public List<PulseData>? Alts; public bool Speculative;
        public readonly List<int> Pulse = new(), Gap = new();
        public int Num => Pulse.Count;
        /// <summary>First and last sample of the package in the stream (for the raw recording) and the level estimates the detector had (for RSSI/SNR and the analyzer).</summary>
        public long StartSample, EndSample; public int HighEstimate, LowEstimate, FskF1, FskF2;
    }

    /// <summary>rtl_433's "-Y minsnr=", "-Y minlevel=" and "-Y autolevel" (the defaults are the ones of rtl_433).</summary>
    public sealed class PulseTuning
    {
        public double MinSnrDb = 9.0, MinLevelDb = -12.1442; public bool AutoLevel;
        /// <summary>The same options as in rtl_433's command line ("minsnr=3 autolevel minlevel=-10"), for the settings page.</summary>
        public static PulseTuning Parse(string? text)
        {
            var t = new PulseTuning();
            foreach (var w in (text ?? "").Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = w.Split('=', 2); var key = kv[0].Trim().ToLowerInvariant(); var has = kv.Length > 1 && double.TryParse(kv[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v);
                var val = has ? double.Parse(kv[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
                if (key == "autolevel") t.AutoLevel = !has || val > 0;
                else if (key == "minsnr" && has && val >= 1 && val <= 99) t.MinSnrDb = val;
                else if (key == "minlevel" && has) t.MinLevelDb = val;
            }
            return t;
        }
    }


    /// <summary>The min/max FSK detectors of rtl_433 (pulse_detect_fsk.c): plain, with hysteresis, and with a median filter.</summary>
    internal sealed class MinMaxFsk
    {
        private const int Decay = 10, HystDiv = 3, MinPulseSamples = 10;
        private readonly bool _hyst, _median; private readonly int _decay;
        private int _skip = 40, _max = short.MinValue, _min = short.MaxValue, _len, _state; // state 0 init, 1 FH, 2 FL
        private readonly short[] _med = new short[3]; private int _medCount;
        public readonly List<int> Pulse = new(), Gap = new();
        public MinMaxFsk(bool hysteresis, bool median) { _hyst = hysteresis; _median = median; _decay = median ? 0 : Decay; }
        public int Num => Gap.Count;
        public void Reset() { _skip = 40; _max = short.MinValue; _min = short.MaxValue; _len = 0; _state = 0; _medCount = 0; Pulse.Clear(); Gap.Clear(); _pending = 0; }
        private int _pending;
        private short Median3(short x)
        {
            if (_medCount < 3) { _med[_medCount++] = x; return x; }
            _med[0] = _med[1]; _med[1] = _med[2]; _med[2] = x;
            int a = _med[0], b = _med[1], c = _med[2];
            return (short)(a + b + c - Math.Min(a, Math.Min(b, c)) - Math.Max(a, Math.Max(b, c)));
        }
        public void Feed(short sample)
        {
            int fm = _median ? Median3(sample) : sample;
            if (_skip == 0)
            {
                _max = Math.Max(fm, _max); _min = Math.Min(fm, _min);
                var mid = (_max + _min) / 2;
                if (fm > mid) _max -= _decay;
                if (fm < mid) _min += _decay;
                var span = _max - _min; var hyst = _hyst && span > 0 ? span / HystDiv : 0;
                _len++;
                switch (_state)
                {
                    case 0: _state = fm > mid ? 1 : 2; break;
                    case 1: if (fm < mid - hyst) { _state = 2; _pending = _len; _len = 0; } break;
                    case 2:
                        if (fm > mid + hyst) { _state = 1; Pulse.Add(_pending); Gap.Add(_len); _len = 0; }
                        break;
                }
            }
            if (_skip > 0) _skip--;
        }
        /// <summary>The package, closed like rtl_433 does at the end of the carrier.</summary>
        public PulseData Finish(int rate)
        {
            var p = new PulseData { SampleRate = rate, Fsk = true };
            for (var i = 0; i < Pulse.Count; i++) { p.Pulse.Add(Pulse[i]); p.Gap.Add(Gap[i]); }
            if (_state == 1 && _len + 1 < MinPulseSamples) return p;   // junk run after the carrier dropped
            _len++;
            if (_state == 1) { p.Pulse.Add(_len); p.Gap.Add(0); }
            else { p.Pulse.Add(_pending); p.Gap.Add(_len); }
            return p;
        }
    }

    public sealed class PulseDetector
    {
        private const int OokMaxHighLevel = 16384, OokEstHighRatio = 64, OokEstLowRatio = 1024;
        private const int MaxPulses = 1200, MinPulses = 16, MinPulseSamples = 10, MinGapMs = 10, MaxGapMs = 100, MaxGapRatio = 10;
        private const int FskDefaultFmDelta = 6000, FskEstSlow = 64, FskEstFast = 16, FskMaxLeadinUs = 200, FskMinLeadinGapUs = 200, FskMinRestartBurstUs = 7500;
        private enum St { Idle, Pulse, GapStart, Gap }
        private enum FskSt { Init, FH, FL, Error }

        private readonly int _rate; private int _minHigh = 1000; private readonly int _ratio = 8;     // amplitude estimate: DB_TO_AMP(-12.1442) = 1000, DB_TO_AMP_F(9) = 8
        private readonly bool _autoLevel; private readonly double _minLevelDb; private double _noiseLevel, _minLevelAuto; private long _base;
        private static int DbToAmp(double db) => (int)Math.Pow(10, (db + 42.1442) / 10.0);
        private St _state; private int _pulseLength, _maxPulse, _lead, _low, _high; private PulseData? _cur; private int _lastPulse; private bool _spurious;

        // classic FSK detector state
        private FskSt _fskState; private int _fskLen, _f1, _f2, _fskPulseNum; private bool _fskRestarted;
        private int[] _fp = new int[MaxPulses], _fg = new int[MaxPulses]; private int _fn;
        private readonly MinMaxFsk[] _mm = { new(false, false), new(true, false), new(false, true) }; private bool _specDone;

        public PulseDetector(int sampleRate, PulseTuning? tuning = null)
        {
            _rate = sampleRate; _state = St.Idle;
            if (tuning != null) { _ratio = Math.Max(1, (int)(0.5 + Math.Pow(10, tuning.MinSnrDb / 10.0))); _minHigh = DbToAmp(tuning.MinLevelDb); _autoLevel = tuning.AutoLevel; _minLevelDb = tuning.MinLevelDb; _minLevelAuto = _minLevelDb; }
            _high = _minHigh;
        }

        /// <summary>Average level of the last block in dB (rtl_433's AMP_TO_DB of the mean squared amplitude), used for the automatic minimum level.</summary>
        public double LastAvgDb { get; private set; }

        // "-Y autolevel": rtl_433 follows the noise of the quiet frames and lowers the minimum level to 3 dB above it
        private void AutoLevel()
        {
            if (!_autoLevel) return;
            if (_minLevelAuto == 0) _minLevelAuto = _minLevelDb;
            if (_noiseLevel == 0) _noiseLevel = _minLevelAuto - 3.0;
            var noiseOnly = LastAvgDb < _noiseLevel + 3.0;
            if (noiseOnly)
            {
                _noiseLevel = (_noiseLevel * 7 + LastAvgDb) / 8;
                if (_noiseLevel < _minLevelDb - 3.0 && Math.Abs(_minLevelAuto - _noiseLevel - 3.0) > 1.0) { _minLevelAuto = _noiseLevel + 3.0; _minHigh = DbToAmp(_minLevelAuto); }
            }
            else _noiseLevel = (_noiseLevel * 31 + LastAvgDb) / 32;
        }

        /// <summary>The squared-amplitude envelope of an unsigned 8-bit I/Q stream, low-pass filtered like rtl_433 does (fixed-point first-order IIR).</summary>
        public int[] Envelope(ReadOnlySpan<byte> iq)
        {
            var n = iq.Length / 2; var x = new int[n]; long sum = 0;
            for (var i = 0; i < n; i++) { var a = 127 - iq[2 * i]; var b = 127 - iq[2 * i + 1]; x[i] = a * a + b * b; sum += x[i]; }
            LastAvgDb = 10.0 * Math.Log10(n > 0 && sum >= n ? (double)sum / n : 1.0) - 42.1442;
            const int a1 = (int)(0.85408 * 32768) >> 1, b0 = (int)(0.07296 * 32768) >> 1;
            var y = new int[n]; int yPrev = _envY, xPrev = _envX;
            for (var i = 0; i < n; i++)
            {
                var v = (short)((a1 * yPrev + b0 * (x[i] + xPrev)) >> 14);
                y[i] = v; yPrev = v; xPrev = x[i];
            }
            if (n > 0) { _envY = yPrev; _envX = xPrev; }
            return y;
        }
        private int _envX, _envY, _fmX0r, _fmX0i, _fmX0f, _fmY0f;

        private static int Atan2Int16(int y, int x)
        {
            const int Pi4 = short.MaxValue / 4, Pi34 = 3 * short.MaxValue / 4;
            var absY = Math.Abs(y); int angle;
            if (x == 0 && y == 0) return 0;
            if (x >= 0) { var denom = absY + x; if (denom == 0) denom = 1; angle = Pi4 - Pi4 * (x - absY) / denom; }
            else { var denom = absY - x; if (denom == 0) denom = 1; angle = Pi34 - Pi4 * (x + absY) / denom; }
            if (y < 0) angle = -angle;
            return angle;
        }

        /// <summary>The instantaneous-frequency estimate of rtl_433 (phase difference of consecutive samples, then a first-order low-pass), as 16-bit values.</summary>
        public short[] FmDemod(ReadOnlySpan<byte> iq, float lowPass = 0.1f)
        {
            var n = iq.Length / 2; var y = new short[n];
            var ita = 1.0 / Math.Tan(Math.PI / 2 * lowPass); var gain = 1.0 / (1.0 + ita) / 2;
            var alp1 = (int)((ita - 1.0) * gain * 32768); var blp0 = (int)(gain * 32768);
            int x0r = _fmX0r, x0i = _fmX0i, x0f = _fmX0f, y0f = _fmY0f;
            for (var k = 0; k < n; k++)
            {
                int x1r = x0r, x1i = x0i, y1f = y0f, x1f = x0f;
                x0r = iq[2 * k] - 128; x0i = iq[2 * k + 1] - 128;
                var pr = x0r * x1r + x0i * x1i; var pi = x0i * x1r - x0r * x1i;
                x0f = (short)Atan2Int16(pi, pr);
                y0f = (short)((alp1 * y1f + blp0 * (x0f + x1f)) >> 14);
                y[k] = (short)y0f;
            }
            _fmX0r = x0r; _fmX0i = x0i; _fmX0f = x0f; _fmY0f = y0f;
            return y;
        }

        private void FskInit() { foreach (var m in _mm) m.Reset(); _specDone = false; _fskState = FskSt.Init; _fskLen = 0; _f1 = 0; _f2 = 0; _fn = 0; Array.Clear(_fp); Array.Clear(_fg); }

        private void FskFeed(short fm)
        {
            var d1 = Math.Abs(fm - _f1); var d2 = Math.Abs(fm - _f2); _fskLen++;
            switch (_fskState)
            {
                case FskSt.Init:
                    if (_fskLen < MinPulseSamples) _f1 = _f1 / 2 + fm / 2;
                    else if (d1 > FskDefaultFmDelta / 2)
                    {
                        if (fm > _f1) { _fskState = FskSt.FH; _f2 = _f1; _f1 = fm; _fp[0] = 0; _fg[0] = _fskLen; _fn++; _fskLen = 0; }
                        else { _fskState = FskSt.FL; _f2 = fm; _fp[0] = _fskLen; _fskLen = 0; }
                    }
                    else _f1 += fm / FskEstFast - _f1 / FskEstFast;
                    break;
                case FskSt.FH:
                    if (d1 > d2)
                    {
                        _fskState = FskSt.FL;
                        if (_fskLen >= MinPulseSamples) { _fp[_fn] = _fskLen; _fskLen = 0; }
                        else
                        {
                            _fskLen += _fg[_fn - 1]; _fn--;
                            if (_fn == 0 && _fp[0] == 0) { _f1 = _f2; _fskState = FskSt.Init; }
                        }
                    }
                    else if (fm > _f1) _f1 += fm / FskEstFast - _f1 / FskEstFast; else _f1 += fm / FskEstSlow - _f1 / FskEstSlow;
                    break;
                case FskSt.FL:
                    if (d2 > d1)
                    {
                        _fskState = FskSt.FH;
                        if (_fskLen >= MinPulseSamples)
                        {
                            _fg[_fn] = _fskLen; _fn++; _fskLen = 0;
                            if (_fn >= MaxPulses) { var offs = MaxPulses / 2; Array.Copy(_fp, offs, _fp, 0, MaxPulses - offs); Array.Copy(_fg, offs, _fg, 0, MaxPulses - offs); _fn -= offs; }
                        }
                        else { _fskLen += _fp[_fn]; if (_fn == 0) _fskState = FskSt.Init; }
                    }
                    else if (fm < _f2) _f2 += fm / FskEstFast - _f2 / FskEstFast; else _f2 += fm / FskEstSlow - _f2 / FskEstSlow;
                    break;
            }
        }

        private PulseData FskFinish()
        {
            if (_fn < MaxPulses)
            {
                _fskLen++;
                if (_fskState == FskSt.FH) { _fp[_fn] = _fskLen; _fg[_fn] = 0; } else _fg[_fn] = _fskLen;
                _fn++;
            }
            var p = new PulseData { SampleRate = _rate, Fsk = true };
            for (var i = 0; i < _fn; i++) { p.Pulse.Add(_fp[i]); p.Gap.Add(_fg[i]); }
            return p;
        }

        private void Stamp(PulseData p, int i) { p.EndSample = _base + i; p.HighEstimate = _high; p.LowEstimate = Math.Max(1, _low); p.FskF1 = _f1; p.FskF2 = _f2; }

        /// <summary>Runs the detector over a whole envelope (and its FM demodulation) and returns every OOK or FSK package found.</summary>
        public void Detect(int[] env, short[]? fm, List<PulseData> packages)
        {
            var samplesPerMs = _rate / 1000;
            for (var i = 0; i < env.Length; i++)
            {
                var am = env[i];
                var threshold = (_low + Math.Min(_high, OokMaxHighLevel)) / 2; var hyst = threshold / 8;
                var feed = false;
                switch (_state)
                {
                    case St.Idle:
                        if (am > threshold + hyst && _lead > OokEstLowRatio)
                        {
                            _cur = new PulseData { SampleRate = _rate, Offset = _base + i, StartSample = _base + i }; _pulseLength = 0; _maxPulse = 0; _state = St.Pulse; _spurious = false;
                            _fskPulseNum = 0; _fskRestarted = false; FskInit();
                        }
                        else
                        {
                            var d = am - _low; _low += d / OokEstLowRatio; _low += d > 0 ? 1 : -1;
                            _high = Math.Max(_ratio * _low, _minHigh);
                            if (_lead <= OokEstLowRatio) _lead++;
                        }
                        break;
                    case St.Pulse:
                        _pulseLength++;
                        if (am < threshold - hyst)
                        {
                            if (_pulseLength < MinPulseSamples)
                            {
                                if (_cur!.Gap.Count <= 1) _state = St.Idle;
                                else { _state = St.Gap; _spurious = true; }
                            }
                            else { _lastPulse = _pulseLength; _maxPulse = Math.Max(_pulseLength, _maxPulse); _pulseLength = 0; _state = St.GapStart; }
                        }
                        else { _high += am / OokEstHighRatio - _high / OokEstHighRatio; _high = Math.Max(_high, _minHigh); }
                        feed = true;
                        break;
                    case St.GapStart:
                        _pulseLength++;
                        if (am > threshold + hyst) { _pulseLength += _lastPulse; _state = St.Pulse; feed = true; }
                        else if (_pulseLength >= MinPulseSamples)
                        {
                            // a real gap: the carrier detector may have seen a frequency-shift keyed package
                            var restartedShort = _fskRestarted && _lastPulse < (int)(FskMinRestartBurstUs * (_rate / 1000) / 1000);
                            if (fm != null && !restartedShort && (_fn > MinPulses || (!_specDone && _mm.Any(m => m.Num > MinPulses))))
                            {
                                var alts = new List<PulseData>();
                                foreach (var m in _mm) if (m.Num > MinPulses) alts.Add(m.Finish(_rate));
                                if (_fn > MinPulses)
                                {
                                    var pk = FskFinish(); pk.Alts = alts; pk.StartSample = _cur?.StartSample ?? _base + i; Stamp(pk, i); packages.Add(pk); _state = St.Idle; _cur = null; _spurious = false; i--; break;
                                }
                                // classic does not see FSK: offer the other detectors, the OOK package that follows is dropped only if one decodes
                                packages.Add(new PulseData { SampleRate = _rate, Fsk = true, Speculative = true, Alts = alts });
                                // a long carrier burst (an FSK telegram) is followed by more of them: start the detectors again on the next one; short OOK pulses are not
                                if (_lastPulse >= 5 * samplesPerMs) { FskInit(); _fskPulseNum = _cur!.Gap.Count + 1; } else _specDone = true;
                            }
                            _cur!.Pulse.Add(_lastPulse); _state = St.Gap; feed = true;
                        }
                        else feed = true;
                        break;
                    case St.Gap:
                        _pulseLength++;
                        if (am > threshold + hyst)
                        {
                            _cur!.Gap.Add(_pulseLength);
                            if (_cur.Gap.Count >= MaxPulses) { Stamp(_cur, i); packages.Add(_cur); _state = St.Idle; _spurious = false; break; }
                            _pulseLength = 0; _state = St.Pulse;
                            // a short first pulse followed by a clear gap is a key-up transient: restart the FSK detector on this second pulse
                            if (_cur.Gap.Count == 1 && _cur.Pulse[0] < FskMaxLeadinUs * samplesPerMs / 1000 && _cur.Gap[0] >= FskMinLeadinGapUs * samplesPerMs / 1000)
                            { _fskPulseNum = 1; _fskRestarted = true; FskInit(); break; }
                        }
                        if (_state == St.Gap && (_spurious || (_pulseLength > MaxGapRatio * _maxPulse && _pulseLength > MinGapMs * samplesPerMs) || _pulseLength > MaxGapMs * samplesPerMs))
                        {
                            if (!_spurious || _cur!.Gap.Count < _cur.Pulse.Count) _cur!.Gap.Add(_pulseLength);
                            Stamp(_cur!, i); packages.Add(_cur!); _state = St.Idle; _spurious = false;
                        }
                        break;
                }
                if (feed && fm != null && _cur != null && _cur.Gap.Count == _fskPulseNum) { FskFeed(fm[i]); foreach (var m in _mm) m.Feed(fm[i]); }
            }
        }

        /// <summary>Feeds a block of unsigned 8-bit I/Q; the state of the filters and of the detector is kept for the next block.</summary>
        public void Feed(ReadOnlySpan<byte> cu8, List<PulseData> packages)
        {
            var env = Envelope(cu8); AutoLevel();
            Detect(env, FmDemod(cu8), packages); _base += env.Length;
        }

        /// <summary>Ends the stream: a package still open is closed and returned (like the end of a file in rtl_433).</summary>
        public void Flush(List<PulseData> packages)
        {
            // like rtl_433 at the end of an input file: a block of silence closes a package that was still open (an FSK telegram with the carrier on to the very end)
            if (_state != St.Idle && _cur != null) { var n = (MaxGapMs + 2) * (_rate / 1000); Detect(new int[n], new short[n], packages); }
            if (_state != St.Idle && _cur != null && _cur.Pulse.Count > _cur.Gap.Count) { _cur.Gap.Add(_pulseLength); Stamp(_cur, 0); _cur.EndSample = _cur.StartSample + _cur.Pulse.Sum() + _cur.Gap.Sum(); packages.Add(_cur); }
            _state = St.Idle; _cur = null;
        }
    }
}
