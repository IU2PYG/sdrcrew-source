using System;
using System.Globalization;
using System.Numerics;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// AMTOR-A / SITOR-A (ARQ): the two stations take turns on one frequency, the sender (ISS) transmits blocks of three CCIR 476
    /// characters (21 bits, 210 ms at 100 baud) and the receiver answers with a 70 ms control signal. Listening to the sender is
    /// enough to read the text: bursts of about 210 ms are found from the level of the two tones, their 21 bits are sampled at the
    /// middle of each bit from the start of the burst and cut into three seven-bit characters (always four marks). A block that is
    /// an exact repeat of the one before (the receiver asked for it again) is shown once.
    /// </summary>
    public sealed class AmtorArqDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const double Baud = 100;
        private const int BitSamples = (int)(Fs / Baud);        // 80
        private const int BlockBits = 21;

        private readonly FskFrontEnd _fsk = new(Baud, new double[] { 170, 200, 85 });
        private readonly double[] _soft = new double[BitSamples * (BlockBits + 4)];
        private int _softLen;

        private double _level, _peak;
        private bool _inBurst;
        private int _burstSamples, _quietSamples;
        private int _balance;                   // votes: positive = normal polarity, negative = inverted
        private int _lastBlock = -1;
        private bool _figures;
        private string _lastInfo = "";
        private int _blocks;

        public event Action<string>? Text;
        public event Action<string>? Info;

        public AmtorArqDecoder()
        {
            _fsk.LockChanged += l => SetInfo(l
                ? string.Format(CultureInfo.InvariantCulture, "AMTOR-ARQ / SITOR-A · {0:0} Hz ({1:0}/{2:0})", _fsk.FHigh - _fsk.FLow, _fsk.FLow, _fsk.FHigh)
                : Loc.T("Nessun segnale", "No signal"));
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm) => _fsk.Feed(pcm, Sample);

        private void Sample(double soft)
        {
            var total = _fsk.MagLow + _fsk.MagHigh;
            _level += 0.08 * (total - _level);
            _peak = Math.Max(_level, _peak * 0.99995);
            var on = _level > 0.4 * _peak && _peak > 1;

            if (on)
            {
                _quietSamples = 0;
                if (!_inBurst)
                {
                    _inBurst = true; _burstSamples = 0; _softLen = 0;
                }
                _burstSamples++;
                if (_softLen < _soft.Length) _soft[_softLen++] = soft;
            }
            else if (_inBurst)
            {
                // the burst ends after a short quiet spell (the tones are keyed hard, so this is the end of the transmission)
                // keep recording the tail: the level filter drops below the threshold before the last bit is over
                if (_softLen < _soft.Length) _soft[_softLen++] = soft;
                if (++_quietSamples >= 60) { _inBurst = false; EndBurst(); }
            }
        }

        private void EndBurst()
        {
            // a sender block is about 210 ms (1680 samples); control signals (70 ms) and noise are ignored
            if (Environment.GetEnvironmentVariable("AMTOR_DEBUG") == "1") Console.Error.WriteLine($"[amtor] burst {_burstSamples} samples, soft {_softLen}");
            if (_burstSamples < 1350 || _burstSamples > 2200) return;
            // the level filter makes the burst show up ~12 samples late: bit centres are measured from the true start of the burst
            var offset = -12;
            var bits = new bool[BlockBits];
            for (var k = 0; k < BlockBits; k++)
            {
                var idx = offset + (int)((k + 0.5) * BitSamples);
                if (idx < 0 || idx >= _softLen) return;
                bits[k] = _soft[idx] > 0;
            }
            var normal = new int[3]; var inverted = new int[3];
            var validN = 0; var validI = 0;
            for (var c = 0; c < 3; c++)
            {
                int n = 0, v = 0;
                for (var q = 0; q < 7; q++) { if (bits[c * 7 + q]) n |= 1 << q; if (!bits[c * 7 + q]) v |= 1 << q; }
                normal[c] = n; inverted[c] = v;
                if (BitOperations.PopCount((uint)n) == 4) validN++;
                if (BitOperations.PopCount((uint)v) == 4) validI++;
            }
            if (validN != validI) _balance = Math.Clamp(_balance + (validN > validI ? 1 : -1), -6, 6);
            var codes = _balance >= 0 ? normal : inverted;
            var good = _balance >= 0 ? validN : validI;
            if (Environment.GetEnvironmentVariable("AMTOR_DEBUG") == "1" && good < 2) Console.Error.WriteLine($"[amtor] bad block {normal[0]:x2} {normal[1]:x2} {normal[2]:x2}");
            if (good < 3) return;                                       // a block with a character that is not a valid 4-of-7 code is damaged: showing the other two would print rubbish

            if (Environment.GetEnvironmentVariable("AMTOR_DEBUG") == "1") Console.Error.WriteLine($"[amtor] codes {codes[0]:x2} {codes[1]:x2} {codes[2]:x2} good={good} bal={_balance}");
            var block = codes[0] | codes[1] << 7 | codes[2] << 14;
            if (block == _lastBlock) return;                            // a repeat asked for by the receiver
            _lastBlock = block;
            _blocks++;
            SetInfo(string.Format(CultureInfo.InvariantCulture, "AMTOR-ARQ / SITOR-A · {0:0} Hz · " + Loc.T("blocchi", "blocks") + " {1}", _fsk.FHigh - _fsk.FLow, _blocks));
            foreach (var c in codes) Emit(c);
        }

        private void Emit(int code)
        {
            if (BitOperations.PopCount((uint)code) != 4) { Text?.Invoke("·"); return; }
            if (code == NavtexDecoder.Ltrs) { _figures = false; return; }
            if (code == NavtexDecoder.Figs) { _figures = true; return; }
            if (code == 0x0f || code == 0x33 || code == 0x66 || code == 0x6a) return;      // idle (alpha / beta), request for repeat, character 32
            var ch = (_figures ? NavtexDecoder.ToFigs : NavtexDecoder.ToLtrs)[code];
            if (ch == '\0' || ch == '\r') return;
            Text?.Invoke(ch.ToString());
        }

        public void Dispose() { }
    }
}
