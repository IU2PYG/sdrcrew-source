using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using TAOSW.DSC_Decoder.Core;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// GMDSS Digital Selective Calling (ITU-R M.493, 100 baud FSK, 170 Hz shift) on the MF/HF distress and calling channels
    /// (2187.5, 4207.5, 6312, 8414.5, 12577, 16804.5 kHz...). The two tones are found automatically, a clock is recovered from the bit
    /// edges and the bits go to the DSC message decoder of the TAOSW project (MIT licence), in both polarities.
    /// </summary>
    public sealed class DscDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private readonly bool _vhf;
        private readonly double _baud;
        private readonly double _bitSamples;

        private readonly FskFrontEnd _fsk;
        private readonly GMDSSDecoder[] _decoders = { new GMDSSDecoder(), new GMDSSDecoder() };
        private double _clock;
        private bool _lastSign;
        private double _lastSoft;
        private string _lastInfo = "";
        private string _lastMessage = "";
        private DateTime _lastMessageAt;

        public event Action<string>? Text;
        public event Action<string>? Info;
        /// <summary>Diagnostic: every recovered bit (before the message decoder), for tests.</summary>
        public event Action<int>? BitTap;

        /// <summary>
        /// <paramref name="vhf"/>: the VHF channel 70 (156.525 MHz) version, 1200 baud with 1300 and 2100 Hz tones on a 1700 Hz subcarrier
        /// (ITU-R M.493 section 1.3.2); the call has the same format and time diversity as on HF, so the same message decoder is used.
        /// </summary>
        public DscDecoder(bool vhf = false)
        {
            _vhf = vhf;
            _baud = vhf ? 1200 : 100;
            _bitSamples = Fs / _baud;
            _fsk = vhf ? new FskFrontEnd(_baud, new double[] { 800 }, 0.5, 450) : new FskFrontEnd(_baud, new double[] { 170, 85, 200 });
            if (vhf) _fsk.LockTo(1300, 2100);
            _fsk.LockChanged += l =>
            {
                // the message decoder only looks at a call once a long run of bits has followed it: when the carrier goes away the
                // channel is idle, so let it see idle bits (all marks) for a while
                if (!l) Flush();
                SetInfo(l ? string.Format(CultureInfo.InvariantCulture, (_vhf ? "DSC VHF · " : "DSC · ") + "{0:0} Hz ({1:0}/{2:0})", _fsk.FHigh - _fsk.FLow, _fsk.FLow, _fsk.FHigh) : Loc.T("Nessun segnale DSC", "No DSC signal"));
            };
            for (var i = 0; i < 2; i++) _decoders[i].OnMessageDecoded += OnMessage;
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private void Flush()
        {
            // one bit at a time: the message decoder tests ten bit positions of its buffer per call, so a bigger chunk would skip positions
            var one = new[] { 1 };
            for (var i = 0; i < 1600; i++) { _decoders[0].AddBits(one); _decoders[1].AddBits(one); }
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm) => _fsk.Feed(pcm, Soft);

        private bool _present;
        private double _floor = -1;
        private int _weak;

        // VHF: the tones are always "locked", so tell a call from the noise by the level of the two tone filters against a slow noise floor
        private bool Gate()
        {
            var level = _fsk.MagLow + _fsk.MagHigh;
            if (_floor < 0) _floor = level;
            if (!_present) _floor += 0.0005 * (level - _floor);          // the noise floor is learned while no call is there
            var on = level > 4 * _floor && level > 200;
            var stay = level > 2 * _floor;                                // inside a call the level dips between the two tones
            var now = _present ? (stay || ++_weak < 240) : on;           // ...and a call ends only after 30 ms of weak signal
            if (stay) _weak = 0;
            if (now != _present)
            {
                _present = now; _weak = 0;
                if (!now) Flush();
                SetInfo(now ? "DSC VHF · 1300/2100 Hz" : Loc.T("Nessun segnale DSC", "No DSC signal"));
            }
            return now;
        }

        private void Soft(double d)
        {
            if (_vhf && !Gate()) return;
            var sign = d > 0;
            if (sign != _lastSign)
            {
                var frac = _lastSoft / (_lastSoft - d + 1e-12);
                var t = _clock - (1 - frac);
                var err = t < _bitSamples / 2 ? t : t - _bitSamples;
                _clock -= 0.12 * err;
            }
            _lastSign = sign; _lastSoft = d;
            var before = _clock;
            _clock += 1;
            if (_clock >= _bitSamples) _clock -= _bitSamples;
            if (before < _bitSamples / 2 && _clock >= _bitSamples / 2 || before > _clock && _clock >= _bitSamples / 2)
            {
                BitTap?.Invoke(sign ? 1 : 0);
                _decoders[0].AddBits(new[] { sign ? 1 : 0 });
                _decoders[1].AddBits(new[] { sign ? 0 : 1 });
            }
        }

        private void OnMessage(DSCMessage m)
        {
            var raw = Describe(m);
            // the same call is repeated several times in a row: show it once
            if (raw == _lastMessage && DateTime.Now - _lastMessageAt < TimeSpan.FromSeconds(20)) return;
            _lastMessage = raw; _lastMessageAt = DateTime.Now;
            DscCall? call = null;
            try { call = DscInfo.From(m); call.IsVhf = _vhf; } catch { /* the translation is a bonus */ }
            Text?.Invoke((call != null ? Readable(call) : raw) + "\n");
            if (call != null) DscLog.Publish(call);
        }

        /// <summary>Plain-language line of a call (the raw fields stay in the saved text through <see cref="Describe"/>).</summary>
        public static string Readable(DscCall c)
        {
            var sb = new StringBuilder("DSC · ").Append(c.FormatText);
            if (c.CategoryText.Length > 0 && !c.IsDistress) sb.Append(" · ").Append(c.CategoryText);
            if (c.NatureText.Length > 0) sb.Append(" · ").Append(c.NatureText);
            if (c.From.Length > 0) sb.Append(Loc.T(" · da ", " · from ")).Append(c.From).Append(Who(c.FromKind, c.FromCountry));
            if (c.To.Length > 0 && !c.IsDistress) sb.Append(Loc.T(" · a ", " · to ")).Append(c.To).Append(Who(c.ToKind, c.ToCountry));
            if (c.CommandText.Length > 0) sb.Append(" · ").Append(c.CommandText);
            if (c.PositionText.Length > 0) sb.Append(" · ").Append(c.PositionText);
            if (c.PositionTime.Length > 0) sb.Append(" (").Append(c.PositionTime).Append(')');
            if (c.Frequency.Length > 0) sb.Append(" · ").Append(c.Frequency);
            if (!c.Valid) sb.Append(" · ").Append(Loc.T("controllo ECC fallito: dati incerti", "ECC check failed: data uncertain"));
            return sb.ToString();
        }

        private static string Who(string kind, string country) =>
            kind.Length == 0 && country.Length == 0 ? "" : " (" + string.Join(", ", new[] { kind, country }.Where(s => s.Length > 0)) + ")";

        private static string Describe(DSCMessage m)
        {
            var sb = new StringBuilder();
            sb.Append("DSC ").Append(m.Format).Append(" · ").Append(m.Category);
            if (!string.IsNullOrEmpty(m.To)) sb.Append(" · ").Append(Loc.T("a ", "to ")).Append(m.To);
            if (!string.IsNullOrEmpty(m.From)) sb.Append(Loc.T(" · da ", " · from ")).Append(m.From);
            sb.Append(" · ").Append(m.TC1);
            if (m.TC2.ToString() != "NOINF") sb.Append('/').Append(m.TC2);
            if (m.Nature.HasValue) sb.Append(" · ").Append(m.NatureDescription ?? m.Nature.ToString());
            if (!string.IsNullOrEmpty(m.Position)) sb.Append(" · ").Append(m.Position);
            if (!string.IsNullOrEmpty(m.Frequency)) sb.Append(" · ").Append(m.Frequency);
            sb.Append(" · ").Append(m.EOS);
            return sb.ToString();
        }

        public void Dispose() { }
    }
}
