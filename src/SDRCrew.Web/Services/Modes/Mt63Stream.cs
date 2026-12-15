using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// MT63 as a stream decoder: finds the middle of the flat band in the spectrum (the receiver then tracks the rest by itself, ±8 carriers), runs the native
    /// receiver on the audio kept while looking, and passes on the characters the FEC is sure about (sync locked, signal-to-noise of the Walsh decoder above a threshold).
    /// </summary>
    internal sealed class Mt63StreamDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate, FftN = 4096;
        /// <summary>Walsh signal-to-noise below which characters are dropped (pure noise never gets there in 12 runs of 90 s at 2.0; a clean signal is in the thousands). Measured 2026-11-24: requiring the sync lock as well loses the weak signals (32 -> 18 %) and does not keep more noise out.</summary>
        public static double MinSnr = 2.5; public static bool RequireLock = false;
        private readonly Mt63Params _p;
        private readonly List<short> _hist = new();
        private readonly double[] _power = new double[FftN / 2]; private readonly double[] _win = ModeDsp.Hann(FftN); private int _powerCount; private long _lastFft, _lastSearch, _total, _lastCharAt;
        private Mt63Rx? _rx; private string _lastInfo = ""; private double _carrier; private bool _lastCr;

        public event Action<string>? Text;
        public event Action<string>? Info;

        public Mt63StreamDecoder(Mt63Params p)
        {
            _p = p;
            Info?.Invoke(Loc.T($"{p.Name} · in ascolto del segnale…", $"{p.Name} · listening for the signal…"));
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            var i0 = 0;
            for (var i = 0; i < pcm.Length && _rx == null; i++)
            {
                _total++; _hist.Add(pcm[i]); if (_hist.Count > Fs * 20) _hist.RemoveRange(0, _hist.Count - Fs * 20);
                if (_hist.Count >= FftN && _total - _lastFft >= FftN / 2)
                {
                    _lastFft = _total;
                    var re = new double[FftN]; var im = new double[FftN]; var start = _hist.Count - FftN;
                    for (var k = 0; k < FftN; k++) re[k] = _hist[start + k] * _win[k];
                    ModeDsp.Fft(re, im);
                    for (var k = 0; k < FftN / 2; k++) _power[k] = _power[k] * 0.98 + (re[k] * re[k] + im[k] * im[k]);
                    _powerCount++;
                }
                if (_total - _lastSearch >= Fs * 2 && _powerCount >= 20)
                {
                    _lastSearch = _total;
                    var carrier = FldigiDecoder.FindCarrierInPower(_power, FftN, _p.Bandwidth, 1.5);
                    if (carrier > 0)
                    {
                        Start(carrier); i0 = i + 1;
                        var arr = _hist.ToArray(); _hist.Clear(); Array.Clear(_power); _powerCount = 0;
                        Push(arr);                      // what was kept while looking for the band is decoded too
                    }
                }
            }
            if (_rx != null && i0 < pcm.Length)
            {
                var rest = pcm[i0..]; _total += Math.Max(0, rest.Length - 1);
                var d = new double[rest.Length]; for (var k = 0; k < d.Length; k++) d[k] = rest[k];
                Push(d);
                // no text for a long time: the signal is gone or it moved: look again
                if (_total - _lastCharAt > Fs * 90) { _rx = null; _hist.Clear(); Array.Clear(_power); _powerCount = 0; _lastSearch = _total; SetInfo(Loc.T($"{_p.Name} · in ascolto del segnale…", $"{_p.Name} · listening for the signal…")); }
            }
        }

        private void Start(double carrier)
        {
            _carrier = carrier; _rx = new Mt63Rx(); _rx.Preset(carrier, _p.Bandwidth, _p.LongInterleave, 16); _lastCharAt = _total;
            SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz", _p.Name, carrier));
        }

        private void Push(short[] samples) { var d = new double[samples.Length]; for (var i = 0; i < d.Length; i++) d[i] = samples[i]; Push(d); }

        private void Push(double[] samples)
        {
            for (var o = 0; o < samples.Length && _rx != null; o += 1024)
            {
                var n = Math.Min(1024, samples.Length - o); var chunk = new double[n];
                for (var k = 0; k < n; k++) chunk[k] = samples[o + k] / 32768.0;
                _rx.Output.Clear(); _rx.Process(chunk, n);
                if ((RequireLock && !_rx.Locked) || _rx.FecSnr < MinSnr) { continue; }
                var sb = new System.Text.StringBuilder();
                foreach (var c in _rx.Output)
                {
                    if (c == 13) { if (!_lastCr) sb.Append('\n'); _lastCr = true; continue; }
                    if (c == 10) { if (!_lastCr) sb.Append('\n'); _lastCr = false; continue; }
                    _lastCr = false;
                    if (c == 9) sb.Append(' '); else if (c >= 32 && c < 127) sb.Append((char)c);
                }
                if (sb.Length > 0) { _lastCharAt = _total; Text?.Invoke(sb.ToString()); }
                SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz · S/N {2:0.0}", _p.Name, _carrier + _rx.TotalFreqOffset, _rx.FecSnr));
            }
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Dispose() { }
    }
}
