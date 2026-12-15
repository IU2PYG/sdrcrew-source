using System;
using SDRCrew.Web.Services.Aprs;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// HF packet radio (AX.25, 300 baud FSK, 200 Hz shift) on the amateur bands. The tones are found automatically, a clock is recovered
    /// from the bit edges, then NRZI / bit-unstuffing / CRC-16 as on VHF packet. Valid frames are shown as SOURCE&gt;DEST,PATH:text.
    /// </summary>
    public sealed class PacketDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const double Baud = 300;
        private const double BitSamples = Fs / Baud;
        private const int MaxFrame = 330;

        private readonly FskFrontEnd _fsk = new(Baud, new double[] { 200, 170, 100 }, 0.3);
        private double _clock;
        private bool _lastSign;
        private double _lastSoft;
        private string _lastInfo = "";

        // HDLC state
        private bool _prevRaw;
        private int _pat, _oacc, _olen, _len;
        private bool _open;
        private readonly byte[] _buf = new byte[MaxFrame];

        public event Action<string>? Text;
        public event Action<string>? Info;

        public PacketDecoder()
        {
            _fsk.LockChanged += l => SetInfo(l
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "Packet 300 · {0:0} Hz ({1:0}/{2:0})", _fsk.FHigh - _fsk.FLow, _fsk.FLow, _fsk.FHigh)
                : Loc.T("Nessun segnale packet", "No packet signal"));
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm) => _fsk.Feed(pcm, Soft);

        private void Soft(double d)
        {
            var sign = d > 0;
            if (sign != _lastSign)
            {
                var frac = _lastSoft / (_lastSoft - d + 1e-12);
                var t = _clock - (1 - frac);
                var err = t < BitSamples / 2 ? t : t - BitSamples;
                _clock -= 0.2 * err;
            }
            _lastSign = sign; _lastSoft = d;
            var before = _clock;
            _clock += 1;
            if (_clock >= BitSamples) _clock -= BitSamples;
            if (before < BitSamples / 2 && _clock >= BitSamples / 2 || before > _clock && _clock >= BitSamples / 2)
                Bit(sign);
        }

        private void Bit(bool raw)
        {
            var bit = raw == _prevRaw;   // NRZI: no change = 1
            _prevRaw = raw;
            _pat = (_pat >> 1) | (bit ? 0x80 : 0);
            if (_pat == 0x7E)
            {
                if (_open && _olen == 7 && _len >= 17) Finish();
                _open = true; _len = 0; _olen = 0; _oacc = 0;
                return;
            }
            if (_pat == 0xFE) { _open = false; return; }
            if (!_open) return;
            if ((_pat & 0xFC) == 0x7C) return;   // stuffed zero
            _oacc = (_oacc >> 1) | (bit ? 0x80 : 0);
            if (++_olen == 8)
            {
                if (_len < MaxFrame) _buf[_len++] = (byte)_oacc; else _open = false;
                _olen = 0;
            }
        }

        private void Finish()
        {
            if (AfskDemodulator.Crc16(_buf, _len) != 0x0F47) return;
            var frame = new byte[_len - 2];
            Array.Copy(_buf, frame, frame.Length);
            if (Ax25Frame.TryParse(frame, out var f)) Text?.Invoke(f.ToTnc2() + "\n");
        }

        public void Dispose() { }
    }
}
