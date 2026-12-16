using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>A decoded P25 trunking signalling block (TSBK) with the fields of the messages we understand.</summary>
    public sealed class P25Tsbk
    {
        public int Opcode, Mfid; public bool Last; public byte[] Bytes = Array.Empty<byte>(); public int Nac;
        public string Name = "";
        // IDEN_UP: channel identifier table entry
        public int Iden; public double BaseHz, SpacingHz, TxOffsetHz;
        // network / site
        public int Wacn = -1, SystemId = -1, RfssId = -1, SiteId = -1, Lra = -1, Channel = -1, ServiceClass = -1;
        // call grants
        public int Group = -1, Source = -1, Target = -1, ServiceOptions = -1, Channel2 = -1, Group2 = -1;
        public override string ToString() => Name + (Wacn >= 0 ? $" WACN {Wacn:X5} sys {SystemId:X3}" : "") + (RfssId >= 0 ? $" rfss {RfssId} site {SiteId}" : "") + (Channel >= 0 ? $" ch {Channel:X4}" : "")
            + (Group >= 0 ? $" TG {Group}" : "") + (Source >= 0 ? $" src {Source}" : "") + (Target >= 0 ? $" dst {Target}" : "");
    }

    /// <summary>The header word that opens a voice transmission: message indicator, manufacturer, algorithm and key id (0x80 = in clear) and the talkgroup. Receive only: encryption is reported, never decrypted.</summary>
    public sealed class P25Header
    {
        public int Nac, Mfid, AlgId, KeyId, Talkgroup, Errors; public byte[] MessageIndicator = new byte[9];
        public bool Encrypted => AlgId != 0x80 && AlgId != 0;
        public override string ToString() => $"talkgroup {Talkgroup}, " + (Encrypted ? $"encrypted (algorithm {AlgId:X2}, key {KeyId:X4})" : "in clear") + (Mfid > 1 ? $", manufacturer {Mfid:X2}" : "");
    }

    public sealed class P25Frame { public int Nac, Duid; public int NidErrors; public string DuidName = ""; }

    /// <summary>Link control word of an LDU1 (who is talking to whom). Receive only: encryption is reported, never decrypted.</summary>
    public sealed class P25LinkControl
    {
        public int Lco, Mfid, ServiceOptions, Group = -1, Source = -1, Destination = -1; public string Text = ""; public bool Emergency, Encrypted, Private; public int RsErrors; public int Nac;
        public override string ToString() => (Private ? $"individual call {Source} -> {Destination}" : $"group call TG {Group} from {Source}") + (Emergency ? " EMERGENCY" : "") + (Encrypted ? " ENCRYPTED" : "");
    }

    /// <summary>Encryption sync word of an LDU2: algorithm and key id (0x80 = clear). The message indicator is not kept.</summary>
    public sealed class P25EncryptionSync { public int AlgorithmId, KeyId; public int Nac; public bool Encrypted => AlgorithmId != 0x80 && AlgorithmId != 0; }

    /// <summary>20 ms of decoded speech from one of the nine IMBE frames of an LDU.</summary>
    public sealed class P25Voice { public short[] Pcm = Array.Empty<short>(); public int Nac, Ldu, Index, Errors; }

    /// <summary>
    /// P25 phase 1 receiver: frame sync (48 bit word 0x5575F5FF77FF, either polarity), NID (NAC + DUID with BCH check), removal of status symbols, and the control channel blocks
    /// (TSDU: up to three trellis-coded TSBKs with CRC). Feed it the symbol levels of <see cref="FourFskDemodulator"/> (4800 baud).
    /// </summary>
    public sealed class P25Receiver
    {
        private readonly List<float> _lv = new();
        public event Action<P25Frame>? FrameReceived;
        public event Action<P25Tsbk>? TsbkReceived;
        public event Action<P25Voice>? VoiceReceived;
        public event Action<P25LinkControl>? LinkControlReceived;
        public event Action<P25Header>? HeaderReceived;
        public event Action<P25EncryptionSync>? EncryptionSyncReceived;
        private readonly ImbeDecoder _imbe = new();
        public long Frames { get; private set; }
        public int Nac { get; private set; } = -1;

        private static readonly byte[] Sync = BuildSync();
        private static byte[] BuildSync() { const ulong w = 0x5575F5FF77FFUL; var d = new byte[24]; for (var i = 0; i < 24; i++) d[i] = (byte)((w >> (46 - 2 * i)) & 3); return d; }

        public static string DuidName(int d) => d switch { 0 => "HDU", 3 => "TDU", 5 => "LDU1", 7 => "TSDU", 0xA => "LDU2", 0xC => "PDU", 0xF => "TDULC", _ => "DUID " + d };

        public void Process(IReadOnlyList<float> levels)
        {
            for (var i = 0; i < levels.Count; i++) _lv.Add(levels[i]);
            const int need = 870;                                    // a whole LDU: 1728 bits = 864 dibits (sync included) + margin
            var s = 0;
            while (s + need <= _lv.Count)
            {
                var pol = SyncMatch(s);
                if (pol < 0) { s++; continue; }
                var used = TryFrame(s, pol);
                s += used > 0 ? used : 1;
            }
            if (s > 0) _lv.RemoveRange(0, Math.Min(s, _lv.Count));
        }

        private int Dibit(int at, int pol) => FourFskDemodulator.Dibit(pol == 1 ? -_lv[at] : _lv[at]);
        private int SyncMatch(int at)
        {
            for (var pol = 0; pol < 2; pol++) { var e = 0; for (var j = 0; j < 24 && e <= 3; j++) if (Dibit(at + j, pol) != Sync[j]) e++; if (e <= 3) return pol; }
            return -1;
        }

        private int TryFrame(int s, int pol)
        {
            // dibits after the sync word, status symbol (one dibit every 36, counted from the frame start) removed
            var body = new List<byte>(400);
            for (var i = 24; s + i < _lv.Count && body.Count < 400; i++) { if (i % 36 == 35) continue; body.Add((byte)Dibit(s + i, pol)); }
            if (body.Count < 32) return 0;
            var nid = new byte[64]; for (var i = 0; i < 32; i++) { nid[2 * i] = (byte)(body[i] >> 1); nid[2 * i + 1] = (byte)(body[i] & 1); }
            if (!P25Fec.DecodeNid(nid, 11, out var nac, out var duid, out var errs)) return 0;
            Nac = nac; Frames++;
            FrameReceived?.Invoke(new P25Frame { Nac = nac, Duid = duid, NidErrors = errs, DuidName = DuidName(duid) });
            var used = 24 + 32 + 1;
            if (duid is 5 or 0xA && s + 864 <= _lv.Count)
            {
                var full = new byte[864]; for (var i = 0; i < 864; i++) full[i] = (byte)Dibit(s + i, pol);
                DecodeLdu(full, nac, duid == 5 ? 1 : 2); used = 864 - 8;
            }
            if (duid == 0 && body.Count >= 32 + 324 && DecodeHeader(body, 32, nac)) used = 24 + 32 + 324 + 324 / 36;
            if (duid == 7)
            {
                for (var blk = 0; blk < 3; blk++)
                {
                    var at = 32 + 98 * blk; if (at + 98 > body.Count) break;
                    var bits = new byte[196]; for (var i = 0; i < 98; i++) { bits[2 * i] = (byte)(body[at + i] >> 1); bits[2 * i + 1] = (byte)(body[at + i] & 1); }
                    var by = P25Fec.TrellisDecode(bits, false, out _);
                    if (by == null || !P25Fec.BlockCrcOk(by)) break;
                    used = 24 + at + 98 + (at + 98) / 35;
                    var t = ParseTsbk(by); t.Nac = nac; TsbkReceived?.Invoke(t);
                    if (t.Last) break;
                }
            }
            return used;
        }

        /// <summary>The header word (HDU): 20 data and 16 parity hex words, each protected by a shortened Golay code, the whole by a Reed-Solomon (36,20,17).</summary>
        private bool DecodeHeader(List<byte> body, int at, int nac)
        {
            var hex = new int[36]; var fixedBits = 0; var bits = new byte[18];
            for (var w = 0; w < 36; w++)
            {
                for (var d = 0; d < 9; d++) { var v = body[at + 9 * w + d]; bits[2 * d] = (byte)(v >> 1); bits[2 * d + 1] = (byte)(v & 1); }
                // the first 6 received bits are the data of the word, the next 12 its parity; DSD-neo keeps the first received bit as bit 0 of the word
                var h = P25Golay.DecodeHex6(bits, out var e); if (h < 0) return false;
                fixedBits += e; var rev = 0; for (var j = 0; j < 6; j++) rev |= ((h >> j) & 1) << (5 - j); hex[w] = rev;
            }
            var rs = P25Rs.Decode(hex, 16); if (rs < 0) return false;
            var all = new byte[15]; for (var i = 0; i < 120; i++) { var hv = (hex[i / 6] >> (5 - i % 6)) & 1; all[i >> 3] |= (byte)(hv << (7 - (i & 7))); }
            var hdr = new P25Header { Nac = nac, Errors = fixedBits + rs };
            Array.Copy(all, 0, hdr.MessageIndicator, 0, 9); hdr.Mfid = all[9]; hdr.AlgId = all[10]; hdr.KeyId = (all[11] << 8) | all[12]; hdr.Talkgroup = (all[13] << 8) | all[14];
            HeaderReceived?.Invoke(hdr); return true;
        }

        private void DecodeLdu(byte[] dibits, int nac, int ldu)
        {
            var bit = new byte[1728]; for (var i = 0; i < 864; i++) { bit[2 * i] = (byte)(dibits[i] >> 1); bit[2 * i + 1] = (byte)(dibits[i] & 1); }
            var hex = new int[24]; var hamOk = true; var seg = 0;
            foreach (var (a, b2) in new[] { (410, 452), (600, 640), (788, 830), (978, 1020), (1168, 1208), (1356, 1398) })
            {
                var lsb = new List<int>(); for (var q = a; q < b2; q++) if (((q / 2) % 36) != 35) lsb.Add(bit[q]);
                for (var w = 0; w < 4; w++) { var cwd = lsb.GetRange(10 * w, 10).ToArray(); if (!Hamming1063(cwd)) hamOk = false; var v = 0; for (var i = 0; i < 6; i++) v = (v << 1) | cwd[i]; hex[seg++] = v; }
            }
            if (ldu == 1)
            {
                var cwi = (int[])hex.Clone(); var e = P25Rs.Decode(cwi, 12);
                if (e >= 0)
                {
                    var by = new byte[9]; for (var i = 0; i < 72; i++) { var hv = (cwi[i / 6] >> (5 - i % 6)) & 1; by[i >> 3] |= (byte)(hv << (7 - (i & 7))); }
                    var lc = new P25LinkControl { Lco = by[0] & 0x3F, Mfid = by[1], ServiceOptions = by[2], Nac = nac, RsErrors = e };
                    if (lc.Lco == 0x00) { lc.Emergency = (by[2] & 0x80) != 0; lc.Encrypted = (by[2] & 0x40) != 0; lc.Group = (by[4] << 8) | by[5]; lc.Source = (by[6] << 16) | (by[7] << 8) | by[8]; }
                    else if (lc.Lco == 0x03) { lc.Private = true; lc.Emergency = (by[2] & 0x80) != 0; lc.Encrypted = (by[2] & 0x40) != 0; lc.Destination = (by[3] << 16) | (by[4] << 8) | by[5]; lc.Source = (by[6] << 16) | (by[7] << 8) | by[8]; }
                    lc.Text = P25LinkControlText.Describe(by);
                    LinkControlReceived?.Invoke(lc);
                }
            }
            else
            {
                var cwi = (int[])hex.Clone(); var e = P25Rs.Decode(cwi, 8);
                if (e >= 0)
                {
                    var by = new byte[12]; for (var i = 0; i < 96; i++) { var hv = (cwi[i / 6] >> (5 - i % 6)) & 1; by[i >> 3] |= (byte)(hv << (7 - (i & 7))); }
                    EncryptionSyncReceived?.Invoke(new P25EncryptionSync { AlgorithmId = by[9], KeyId = (by[10] << 8) | by[11], Nac = nac });
                }
            }
            for (var f = 0; f < 9; f++)
            {
                var pos = P25VoiceMap.Positions(f); var cw = new byte[144]; for (var j = 0; j < 144; j++) cw[j] = bit[pos[j]];
                var pcm = _imbe.Decode(cw);
                VoiceReceived?.Invoke(new P25Voice { Pcm = pcm, Nac = nac, Ldu = ldu, Index = f, Errors = _imbe.LastErrors });
            }
        }

        /// <summary>Hamming (10,6,3): data d0..d5, parity d6 = d0^d1^d2^d5, d7 = d0^d1^d3^d5, d8 = d0^d2^d3^d4, d9 = d1^d2^d3^d4. Corrects one error in place; false when the syndrome is not a single-error one.</summary>
        private static bool Hamming1063(int[] d)
        {
            var s = (d[0] ^ d[1] ^ d[2] ^ d[5] ^ d[6]) | ((d[0] ^ d[1] ^ d[3] ^ d[5] ^ d[7]) << 1) | ((d[0] ^ d[2] ^ d[3] ^ d[4] ^ d[8]) << 2) | ((d[1] ^ d[2] ^ d[3] ^ d[4] ^ d[9]) << 3);
            if (s == 0) return true;
            var which = s switch { 0x07 => 0, 0x0B => 1, 0x0D => 2, 0x0E => 3, 0x0C => 4, 0x03 => 5, 0x01 => 6, 0x02 => 7, 0x04 => 8, 0x08 => 9, _ => -1 };
            if (which < 0) return false; d[which] ^= 1; return true;
        }

        private static int U(byte[] b, int at, int len) { var v = 0; for (var i = 0; i < len; i++) v = (v << 1) | ((b[(at + i) >> 3] >> (7 - ((at + i) & 7))) & 1); return v; }

        public static P25Tsbk ParseTsbk(byte[] b)
        {
            var t = new P25Tsbk { Bytes = b, Last = (b[0] & 0x80) != 0, Opcode = b[0] & 0x3F, Mfid = b[1] };
            if (t.Mfid != 0 && t.Mfid != 1) { t.Name = $"MFID 0x{t.Mfid:X2} opcode 0x{t.Opcode:X2}"; return t; }
            switch (t.Opcode)
            {
                case 0x00: t.Name = "GRP_V_CH_GRANT"; t.ServiceOptions = b[2]; t.Channel = U(b, 24, 16); t.Group = U(b, 40, 16); t.Source = U(b, 56, 24); break;
                case 0x02: t.Name = "GRP_V_CH_GRANT_UPDT"; t.Channel = U(b, 16, 16); t.Group = U(b, 32, 16); t.Channel2 = U(b, 48, 16); t.Group2 = U(b, 64, 16); break;
                case 0x04: t.Name = "UU_V_CH_GRANT"; t.Channel = U(b, 16, 16); t.Target = U(b, 32, 24); t.Source = U(b, 56, 24); break;
                case 0x39: t.Name = "SCCB"; t.RfssId = b[2]; t.SiteId = b[3]; t.Channel = U(b, 32, 16); t.ServiceClass = b[6]; break;
                case 0x3A: t.Name = "RFSS_STS_BCST"; t.Lra = b[2]; t.SystemId = U(b, 28, 12); t.RfssId = b[5]; t.SiteId = b[6]; t.Channel = U(b, 56, 16); t.ServiceClass = b[9]; break;
                case 0x3B: t.Name = "NET_STS_BCST"; t.Lra = b[2]; t.Wacn = U(b, 24, 20); t.SystemId = U(b, 44, 12); t.Channel = U(b, 56, 16); t.ServiceClass = b[9]; break;
                case 0x3C: t.Name = "ADJ_STS_BCST"; t.Lra = b[2]; t.SystemId = U(b, 28, 12); t.RfssId = b[5]; t.SiteId = b[6]; t.Channel = U(b, 56, 16); t.ServiceClass = b[9]; break;
                case 0x33: case 0x34:                                                   // IDEN_UP_TDMA / IDEN_UP_VU: id 4, bandwidth/type 4, tx offset 14 (sign + 13), spacing 10, base 32
                    {
                        t.Name = t.Opcode == 0x33 ? "IDEN_UP_TDMA" : "IDEN_UP_VU"; t.Iden = U(b, 16, 4); var off = U(b, 24, 14);
                        t.SpacingHz = U(b, 38, 10) * 125.0; t.BaseHz = U(b, 48, 32) * 5.0;
                        t.TxOffsetHz = ((off & 0x2000) != 0 ? 1 : -1) * (off & 0x1FFF) * t.SpacingHz; break;
                    }
                case 0x3D: t.Name = "IDEN_UP"; t.Iden = U(b, 16, 4); t.SpacingHz = U(b, 38, 10) * 125.0; t.BaseHz = U(b, 48, 32) * 5.0; break;
                default: t.Name = $"TSBK 0x{t.Opcode:X2}"; break;
            }
            return t;
        }
    }
}
