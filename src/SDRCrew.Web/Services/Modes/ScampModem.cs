using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>The SCAMP modes of fldigi 4.2.x (scamp.cxx, KW4TI): bit length in samples at 8 kHz, FSK tone offset from the carrier, and the reading rate of the bit decoder.</summary>
    internal sealed record ScampParams(string Id, string Name, int Modem, int Protocol, int CircSamples, double ToneOffsetHz, bool Fsk, int SampleCountCheck, string DescIt, string DescEn)
    {
        public const int Rate = 8000;
        /// <summary>Distance between the two FSK tones.</summary>
        public double Separation => ToneOffsetHz * 2;
        public double Bandwidth => Fsk ? Separation + 2 * (Rate / (double)CircSamples) : 2 * (Rate / (double)CircSamples);
        public double Baud => Rate / (double)CircSamples;

        public static readonly ScampParams[] All =
        {
            new("scampfsk", "SCAMP FSK", 111, ScampProtocol.ProtocolFsk, 240, 33.3333333, true, 16, "SCAMP in FSK (testo, per segnali deboli).", "SCAMP FSK (text for weak signals)."),
            new("scampook", "SCAMP OOK", 112, ScampProtocol.ProtocolOok, 256, 0, false, 16, "SCAMP in OOK (testo, per segnali deboli).", "SCAMP OOK (text for weak signals)."),
            new("scfskfst", "SCAMP FSK veloce", 113, ScampProtocol.ProtocolFskFast, 96, 83.3333333, true, 16, "SCAMP FSK veloce.", "SCAMP FSK fast."),
            new("scfskslw", "SCAMP FSK lento", 114, ScampProtocol.ProtocolFskSlow, 576, 20.8333333, true, 16, "SCAMP FSK lento, molto stretto.", "SCAMP FSK slow, very narrow."),
            new("scookslw", "SCAMP OOK lento", 115, ScampProtocol.ProtocolOokSlow, 576, 0, false, 16, "SCAMP OOK lento, molto stretto.", "SCAMP OOK slow, very narrow."),
            new("scfskvsl", "SCAMP FSK lentissimo", 116, ScampProtocol.ProtocolFskVslw, 1152, 10.4166667, true, 32, "SCAMP FSK lentissimo, per segnali debolissimi.", "SCAMP FSK very slow, for extremely weak signals."),
        };

        public static ScampParams? Find(string id) => All.FirstOrDefault(m => m.Id == id);
    }

    /// <summary>
    /// SCAMP receiver (port of scamp.cxx, KW4TI, GPL-3 inside fldigi): the signal is multiplied by the carrier (for FSK by the two tone frequencies) and summed over one bit length,
    /// the magnitudes go to the protocol state machine every 16 samples. fldigi has the user click on the carrier; here the carrier is found in the spectrum. An FSK signal starts with a
    /// continuous tone, so the centre of the spectrum is not known until data flows: the receiver runs three candidates (the tone seen, and a tone offset either way) over the audio kept
    /// since the start, and keeps the one that produces text.
    /// </summary>
    internal sealed class ScampDecoder : IStreamDecoder
    {
        private readonly ScampParams _p;
        private readonly AudioSpectrum _spectrum = new(4096, ScampParams.Rate, 0.6);
        private readonly short[] _ring = new short[ScampParams.Rate * 14]; private int _ringFill, _ringHead;
        private List<Channel> _channels = new(); private Channel? _primary;
        private double _candidate; private int _misses; private string _lastInfo = ""; private double _searchSince;
        public event Action<string>? Text;
        public event Action<string>? Info;

        /// <summary>One detector at a fixed carrier: the correlators and the SCAMP state machine.</summary>
        private sealed class Channel
        {
            private readonly ScampParams _p; public readonly double Carrier; private readonly ScampProtocol _proto = new();
            private readonly double[] _b1r, _b1i, _b2r, _b2i; private double _a1r, _a1i, _a2r, _a2i; private int _head, _count;
            private double _carrierPhase, _circPhase; private readonly double _shiftRad, _scale; private readonly int _check;
            public readonly StringBuilder Text = new(); public int Frames;
            public Channel(ScampParams p, double carrier)
            {
                _p = p; Carrier = carrier; _proto.Init(p.Protocol); _proto.SetResyncRepeatFrames(0, 1);
                _b1r = new double[p.CircSamples]; _b1i = new double[p.CircSamples]; _b2r = new double[p.CircSamples]; _b2i = new double[p.CircSamples];
                _shiftRad = 2 * Math.PI * p.ToneOffsetHz / ScampParams.Rate; _scale = 1.0 / p.CircSamples; _check = p.SampleCountCheck;
            }

            public void Feed(double val)
            {
                const double fudge = 0.999999999999;       // keeps the running sums from accumulating rounding error
                double mag1, mag2 = 0;
                if (_p.Fsk)
                {
                    var re = val * Math.Cos(_carrierPhase + _circPhase); var im = val * Math.Sin(_carrierPhase + _circPhase);
                    _a1r += re - _b1r[_head]; _a1r *= fudge; _a1i += im - _b1i[_head]; _a1i *= fudge; _b1r[_head] = re; _b1i[_head] = im;
                    mag1 = Math.Sqrt(_a1r * _a1r + _a1i * _a1i);
                    re = val * Math.Cos(_carrierPhase - _circPhase); im = val * Math.Sin(_carrierPhase - _circPhase);
                    _a2r += re - _b2r[_head]; _a2r *= fudge; _a2i += im - _b2i[_head]; _a2i *= fudge; _b2r[_head] = re; _b2i[_head] = im;
                    mag2 = Math.Sqrt(_a2r * _a2r + _a2i * _a2i);
                    _circPhase += _shiftRad; if (_circPhase >= 2 * Math.PI) _circPhase -= 2 * Math.PI;
                }
                else
                {
                    var re = val * Math.Cos(_carrierPhase); var im = val * Math.Sin(_carrierPhase);
                    _a1r += re - _b1r[_head]; _a1r *= fudge; _a1i += im - _b1i[_head]; _a1i *= fudge; _b1r[_head] = re; _b1i[_head] = im;
                    mag1 = Math.Sqrt(_a1r * _a1r + _a1i * _a1i);
                }
                if (++_head >= _p.CircSamples) _head = 0;
                if (++_count >= _check)
                {
                    _count = 0;
                    _proto.DecodeProcess(mag1 * _scale, mag2 * _scale, out var c0, out var c1);
                    Emit(c0); Emit(c1);
                }
                _carrierPhase += 2 * Math.PI * Carrier / ScampParams.Rate; if (_carrierPhase >= 2 * Math.PI) _carrierPhase -= 2 * Math.PI;
            }

            private void Emit(int c)
            {
                if (c < 0) return;
                if (_proto.Uncorrectable) return;      // fldigi prints '#' for a frame the Golay code cannot repair
                Frames++;
                if (c == '\r') Text.Append('\n'); else if (c == '\b') { if (Text.Length > 0 && Text[^1] != '\n') Text.Length--; } else if (c >= 32 && c < 127) Text.Append((char)c);
            }
        }

        public ScampDecoder(ScampParams p)
        {
            _p = p; _spectrum.BlockDone += OnSpectrum;
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private void OnSpectrum()
        {
            var raw = _spectrum.Power; var n = raw.Length;
            var width = Math.Max(40.0, _p.Separation + 30);
            var w = Math.Max(2, (int)Math.Round(width / _spectrum.BinHz));
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3200);
            var pw = new double[n]; double run = 0;
            for (var i = 0; i < n; i++) { run += raw[i]; if (i >= w) run -= raw[i - w]; pw[i] = run / Math.Min(w, i + 1); }
            var median = ModeDsp.Median(pw, lo, hi) + 1e-9;
            var k = lo + w / 2;
            for (var i = lo + w / 2; i < Math.Min(n, hi + w / 2); i++) if (pw[i] > pw[k]) k = i;
            if (pw[k] / median < 6) { if (++_misses >= 6 && _primary == null && _channels.Count > 0) { _channels.Clear(); SetInfo(Loc.T("Nessun segnale SCAMP", "No SCAMP signal")); } return; }
            _misses = 0;
            var f = (k - w / 2.0) * _spectrum.BinHz;
            var floor = ModeDsp.Median(raw, lo, hi); var half = (int)Math.Round((width / 2 + 15) / _spectrum.BinHz); var c0 = (int)Math.Round(f / _spectrum.BinHz);
            double sw = 0, sf = 0;
            for (var i = Math.Max(0, c0 - half); i <= Math.Min(n - 1, c0 + half); i++) { var wgt = Math.Max(0, raw[i] - 3 * floor); sw += wgt; sf += wgt * i; }
            if (sw > 0) f = sf / sw * _spectrum.BinHz;
            if (_primary != null) return;       // text is flowing: the carrier is known
            if (_channels.Count > 0 && Math.Abs(f - _candidate) < 5) return;
            _candidate = f; Start(f);
        }

        private void Start(double f)
        {
            _channels = new List<Channel>();
            if (_p.Fsk) { _channels.Add(new Channel(_p, f - _p.ToneOffsetHz)); _channels.Add(new Channel(_p, f)); _channels.Add(new Channel(_p, f + _p.ToneOffsetHz)); }
            else _channels.Add(new Channel(_p, f));
            // the audio kept since the start goes through the new detectors first
            var start = _ringFill == _ring.Length ? _ringHead : 0;
            for (var i = 0; i < _ringFill; i++) { var v = _ring[(start + i) % _ring.Length] / 32768.0; foreach (var c in _channels) c.Feed(v); }
            Check();
            SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz", _p.Name, f));
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _spectrum.Feed(pcm);
            foreach (var s in pcm)
            {
                _ring[_ringHead] = s; _ringHead = (_ringHead + 1) % _ring.Length; if (_ringFill < _ring.Length) _ringFill++;
                if (_channels.Count == 0) continue;
                var v = s / 32768.0;
                if (_primary != null) { _primary.Feed(v); }
                else foreach (var c in _channels) c.Feed(v);
            }
            Check();
        }

        // the first detector to produce text is the carrier; the others are dropped
        private int _sent;
        private void Check()
        {
            if (_primary == null)
            {
                var best = _channels.OrderByDescending(c => c.Frames).FirstOrDefault();
                if (best == null || best.Frames < 2) return;
                _primary = best; _channels = new List<Channel> { best }; _sent = 0;
                SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz", _p.Name, best.Carrier));
            }
            var text = _primary.Text;
            if (text.Length > _sent) { var chunk = text.ToString(_sent, text.Length - _sent); _sent = text.Length; Text?.Invoke(chunk); }
            else if (text.Length < _sent) _sent = text.Length;      // a backspace took characters back
        }

        public void Dispose() { }
    }

    /// <summary>The transmitter, as fldigi's SCAMP modem builds it, to test the receiver (and to check it against fldigi's own decoder).</summary>
    internal static class ScampTx
    {
        /// <summary>8 kHz audio (16 bit, mono) of <paramref name="text"/> at <paramref name="carrierHz"/>.</summary>
        public static short[] Generate(ScampParams p, string text, double carrierHz, int repeat = 1, int resync = 0, int lead = 0, int tail = 0)
        {
            var proto = new ScampProtocol(); proto.Init(p.Protocol); proto.SetResyncRepeatFrames(resync, repeat);
            var frames = new List<uint>();
            foreach (var ch in text) frames.AddRange(proto.Send(ch));
            frames.AddRange(proto.Send(-1));
            var n = p.CircSamples; var o = new short[lead + frames.Count * 30 * n + tail];
            var phaseInc = 2 * Math.PI * carrierHz / ScampParams.Rate; var shift = 2 * Math.PI * p.ToneOffsetHz / ScampParams.Rate; double phase = 0; var k = lead;
            foreach (var frame0 in frames)
            {
                var frame = frame0 & 0x3FFFFFFF;
                for (var bit = 0; bit < 30; bit++)
                {
                    var one = (frame & 0x20000000) != 0; frame <<= 1;
                    if (p.Fsk)
                    {
                        var f = phaseInc + (one ? shift : -shift);
                        for (var i = 0; i < n; i++) { o[k++] = (short)(0.6 * 32767 * Math.Sin(phase)); phase += f; if (phase > 2 * Math.PI) phase -= 2 * Math.PI; }
                    }
                    else
                    {
                        var amp = one ? 1.0 : 0.0;
                        for (var i = 0; i < n; i++) { o[k++] = (short)(0.6 * 32767 * amp * Math.Sin(phase)); phase += phaseInc; if (phase > 2 * Math.PI) phase -= 2 * Math.PI; }
                    }
                }
            }
            return o;
        }
    }
}
