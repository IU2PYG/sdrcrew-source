using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>A decoded NXDN Layer-3 message (call set-up, release, ...).</summary>
    public sealed class NxdnMessage
    {
        public int Type;                 // 6-bit message type
        public string Name = "";
        public int Ran;
        public bool Superframe;          // true: assembled from the 4 SACCH fragments, false: FACCH1/UDCH
        public byte[] Bytes = Array.Empty<byte>();
        public int Source = -1, Destination = -1; public bool Group; public int CallType = -1; public string Detail = "";
        public override string ToString() => Name + (Source >= 0 ? $" {Source} -> {(Group ? "TG " : "")}{Destination}" : "") + (Detail.Length > 0 ? ": " + Detail : "") + $" (RAN {Ran})";
    }

    /// <summary>20 ms of decoded speech (AMBE+2 half rate, 72-bit frames, four per voice frame).</summary>
    public sealed class NxdnVoice { public short[] Pcm = Array.Empty<short>(); public int Index, Errors, Ran; }

    /// <summary>One decoded frame: LICH and which channels passed their CRC.</summary>
    public sealed class NxdnFrame { public int Lich, Rfct, Fct, Option, Direction; public bool LichParityOk, SacchOk, Facch1A, Facch1B, Udch; public bool Voice => Option == 3 && Rfct != 0; }

    /// <summary>
    /// NXDN receiver (4800 or 2400 baud, 384-bit frames): frame sync on the 20-bit word 0xCDF59 in either polarity, descrambling, LICH, SACCH (4-fragment superframe), FACCH1, UDCH,
    /// and the Layer-3 messages. Feed it the symbol levels of <see cref="FourFskDemodulator"/>.
    /// </summary>
    public sealed class NxdnReceiver
    {
        private int _pol;                                                        // 0 normal, 1 inverted levels
        private readonly List<float> _lv = new();
        private int _frameStart = -1, _misses;
        private readonly int[] _sfPart = new int[4]; private readonly int[] _sfFrag = new int[4]; private int _sfMask;

        public event Action<NxdnFrame>? FrameReceived;
        public event Action<NxdnMessage>? MessageReceived;
        public event Action<NxdnVoice>? VoiceReceived;
        private readonly AmbePlus2Decoder _ambe = new();
        /// <summary>Frames proven real: a channel passed its CRC, or (control channel, whose blocks are not decoded here) two frames in a row had a clean sync word and the same LICH. A sync word that fits by chance (in noise, or inside a DMR or System Fusion signal) gives none.</summary>
        public long Frames { get; private set; }
        private bool _proven;                                                    // this lock has had a frame that passed a CRC
        private int _cleanLich = -1, _unproven;                                                   // consecutive frames with no CRC passing
        public bool Locked => _frameStart >= 0;
        public bool Inverted => _pol == 1;

        private static readonly byte[] FswDibits = BuildFsw();
        private static byte[] BuildFsw() { const int w = 0xCDF59; var d = new byte[10]; for (var i = 0; i < 10; i++) d[i] = (byte)((w >> (18 - 2 * i)) & 3); return d; }

        /// <summary>Symbol levels in, frames and messages out.</summary>
        public void Process(IReadOnlyList<float> levels)
        {
            for (var i = 0; i < levels.Count; i++) _lv.Add(levels[i]);
            while (true)
            {
                if (_frameStart < 0)
                {
                    // search: look for the sync word in both polarities, accept when two sync words 192 symbols apart agree
                    var found = false;
                    for (var s = 0; s + 192 + 10 <= _lv.Count && !found; s++)
                        for (var pol = 0; pol < 2 && !found; pol++)
                            if (SyncErrors(s, pol) <= 1 && SyncErrors(s + 192, pol) <= 2) { _pol = pol; _frameStart = 0; Trim(s); found = true; _proven = false; _unproven = 0; _cleanLich = -1; }
                    if (!found) { if (_lv.Count > 192 + 10) _lv.RemoveRange(0, _lv.Count - (192 + 10)); return; }
                }
                if (_lv.Count < 192 + 10) return;
                var sw = SyncErrors(0, _pol);
                DecodeFrame(sw <= 1);
                if (sw > 3) { if (++_misses > 3) { _frameStart = -1; _misses = 0; } } else _misses = 0;
                _lv.RemoveRange(0, Math.Min(192, _lv.Count));
            }
        }

        private void Trim(int n) { if (n > 0) _lv.RemoveRange(0, n); }
        private int Dibit(float level, int pol) => FourFskDemodulator.Dibit(pol == 1 ? -level : level);
        private int SyncErrors(int at, int pol)
        {
            if (at + 10 > _lv.Count) return 99;
            var e = 0; for (var j = 0; j < 10; j++) if (Dibit(_lv[at + j], pol) != FswDibits[j]) e++;
            return e;
        }

        private void DecodeFrame(bool cleanSync)
        {
            if (_lv.Count < 192) return;
            var b = new byte[384];
            for (var i = 0; i < 192; i++) { var d = Dibit(_lv[i], _pol); b[2 * i] = (byte)(d >> 1); b[2 * i + 1] = (byte)(d & 1); }
            NxdnFec.Descramble(b);
            var lich = NxdnFec.Lich(b, out var pok);
            var fr = new NxdnFrame { Lich = lich, LichParityOk = pok, Rfct = lich >> 6, Fct = (lich >> 4) & 3, Option = (lich >> 2) & 3, Direction = (lich >> 1) & 1 };
            var ran = -1;
            var sa = NxdnFec.DecodeSacch(b);
            if (sa != null) { fr.SacchOk = true; ran = sa.Ran; AddSacchFragment(sa); }
            var udch = NxdnFec.DecodeUdch(b, out var uran);
            if (udch != null) { fr.Udch = true; Emit(udch, uran, false); }
            else
            {
                // FACCH1 can only be present when the option field allows it (0 both, 1 slot A, 2 slot B)
                if (fr.Option is 0 or 1) { var m = NxdnFec.DecodeFacch1(b, 0); if (m != null) { fr.Facch1A = true; Emit(m, ran, false); } }
                if (fr.Option is 0 or 2) { var m = NxdnFec.DecodeFacch1(b, 1); if (m != null) { fr.Facch1B = true; Emit(m, ran, false); } }
            }
            var steady = cleanSync && pok && _cleanLich == lich;
            _cleanLich = cleanSync && pok ? lich : -1;
            if (fr.SacchOk || fr.Udch || fr.Facch1A || fr.Facch1B || steady) { Frames++; _proven = true; _unproven = 0; }
            else if (++_unproven > 12) _proven = false;
            // voice: LICH option 3 = voice in both halves (4 frames), 1 = FACCH1 in the first half and voice in the second, 2 = the reverse; never on the control channel or in a data frame
            if (_proven && fr.Rfct != 0 && fr.Fct != 1 && udch == null)
            {
                int first = fr.Option switch { 3 => 0, 2 => 0, 1 => 2, _ => 4 }, last = fr.Option switch { 3 => 4, 2 => 2, 1 => 4, _ => 4 };
                for (var q = first; q < last; q++)
                {
                    var bits = new byte[72]; Array.Copy(b, 96 + 72 * q, bits, 0, 72);
                    var pcm = _ambe.Decode(bits);
                    VoiceReceived?.Invoke(new NxdnVoice { Pcm = pcm, Index = q, Errors = _ambe.LastErrors, Ran = ran });
                }
            }
            FrameReceived?.Invoke(fr);
        }

        private void AddSacchFragment(NxdnFec.Sacch sa)
        {
            // structure: 3 = 1/4 ... 0 = 4/4 ; the message is the 4 fragments of 18 bits in order
            var part = 3 - sa.Structure;
            if (part == 0) { _sfMask = 0; }
            if (part > 0 && (_sfMask & (1 << (part - 1))) == 0) { _sfMask = 0; return; }
            _sfFrag[part] = sa.Fragment; _sfMask |= 1 << part;
            if (_sfMask == 0xF)
            {
                var bits = new byte[72]; for (var p = 0; p < 4; p++) for (var i = 0; i < 18; i++) bits[18 * p + i] = (byte)((_sfFrag[p] >> (17 - i)) & 1);
                _sfMask = 0; Emit(NxdnFec.ToBytes(bits, 0, 72), sa.Ran, true);
            }
        }

        private void Emit(byte[] bytes, int ran, bool superframe)
        {
            var type = bytes[0] & 0x3F;
            var m = new NxdnMessage { Type = type, Name = TypeName(type), Ran = ran, Superframe = superframe, Bytes = bytes };
            if (type is 0x01 or 0x04 or 0x05 or 0x09 or 0x0B or 0x0C or 0x0D or 0x0E or 0x38 or 0x3B)    // voice/data call family: call type, source and destination unit ids
            {
                m.CallType = (bytes[2] >> 5) & 7; m.Group = (m.CallType & 4) == 0;
                m.Source = (bytes[3] << 8) | bytes[4]; m.Destination = (bytes[5] << 8) | bytes[6];
            }
            m.Detail = NxdnControlText.Describe(type, bytes);
            MessageReceived?.Invoke(m);
        }

        public static string TypeName(int t) => t switch
        {
            0x00 => "CALL_RESP", 0x01 => "VCALL", 0x02 => "VCALL_REC_REQ", 0x03 => "VCALL_IV", 0x04 => "VCALL_ASSGN", 0x05 => "VCALL_ASSGN_DUP", 0x06 => "CALL_CONN_RESP",
            0x07 => "TX_REL_EX", 0x08 => "TX_REL", 0x09 => "DCALL_HDR", 0x0A => "DCALL_REC_REQ", 0x0B => "DCALL_DATA", 0x0C => "DCALL_ACK", 0x0D => "DCALL_ASSGN_DUP",
            0x0E => "DCALL_ASSGN", 0x0F => "HEAD_DLY", 0x10 => "IDLE", 0x11 => "DISC", 0x17 => "DST_ID_INFO", 0x18 => "SITE_INFO", 0x19 => "SRV_INFO", 0x1A => "CCH_INFO",
            0x1B => "ADJ_SITE_INFO", 0x1C => "FAIL_STAT_INFO", 0x20 => "REG_RESP", 0x22 => "REG_C_RESP", 0x23 => "REG_COMM", 0x24 => "GRP_REG_RESP", 0x28 => "AUTH_INQ_REQ",
            0x29 => "AUTH_INQ_RESP", 0x30 => "STAT_INQ_REQ", 0x31 => "STAT_INQ_RESP", 0x32 => "STAT_REQ", 0x33 => "STAT_RESP", 0x38 => "SDCALL_REQ_HDR", 0x39 => "SDCALL_REQ_DATA",
            0x3A => "SDCALL_IV", 0x3B => "SDCALL_RESP", 0x3F => "PROP_FORM", _ => "type 0x" + t.ToString("X2"),
        };
    }
}
