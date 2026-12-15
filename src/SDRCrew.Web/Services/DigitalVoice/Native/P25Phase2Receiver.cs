// SPDX-License-Identifier: GPL-3.0-or-later
// Port to C# of the P25 phase 2 decoder of DSD-neo (https://github.com/arancormonk/dsd-neo), src/protocol/p25/phase2/ and src/fec/ez.cpp.
// Copyright (C) 2025-2026 by arancormonk <180709949+arancormonk@users.noreply.github.com> (GPL-3.0-or-later; parts ISC, from OP25 and DSD)

using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>What a P25 phase 2 voice channel says about one of its two logical channels.</summary>
    public sealed class P25P2Call
    {
        public int Channel, Group = -1, Source = -1; public bool Private, Encrypted;
        public override string ToString() => $"VCH {Channel + 1}: " + (Private ? $"individual call {Source} -> {Group}" : $"group call TG {Group} from {Source}") + (Encrypted ? " ENCRYPTED" : "");
    }

    /// <summary>
    /// P25 phase 2 (TIA-102.BBAB/BBAC/BBAD) outbound TDMA voice channel: H-DQPSK at 6000 baud, two voice channels. Feed it the symbol levels of a <see cref="FourFskDemodulator"/>
    /// running at 6000 baud. The stream is cut into windows of four 180-symbol timeslots behind a sync word; the I-ISCH words between them place the window in the 12 timeslot
    /// superframe. Voice and most signalling are scrambled with a sequence made from WACN, System ID and NAC: these come from the control channel
    /// (<see cref="SetNetwork"/>), from the network status sent in clear on this channel, or are worked out from a scrambled signalling burst received without errors.
    /// Voice is played only when the channel says it is not encrypted.
    /// </summary>
    public sealed class P25Phase2Receiver
    {
        private const int SyncLength = 20, WindowDibits = 700, WindowBits = 2 * WindowDibits, Step = 720, SuperframeBits = 4320;
        private static readonly int[] Sync = { 1, 1, 1, 3, 1, 1, 3, 1, 1, 1, 1, 3, 3, 3, 1, 3, 3, 3, 3, 3 };
        private const ulong SIsch = 0x575D57F7FFUL;
        private static readonly int[] DuidBits = { 0, 1, 74, 75, 244, 245, 318, 319 };

        private readonly List<float> _lv = new();
        private readonly AmbePlus2Decoder[] _ambe = { new(), new() };
        private int _pol = -1, _empty, _offset = -1;              // _offset: superframe timeslot of the window's first timeslot
        private ulong _seed; private bool _seedKnown;
        private readonly byte[] _scramble = new byte[2 * SuperframeBits];
        private readonly Channel[] _ch = { new(), new() };
        private readonly byte[] _bit = new byte[WindowBits]; private readonly float[] _rel = new float[WindowDibits];

        private sealed class Channel { public int Algid = -1, Group = -1, Source = -1, FourV; public bool Private; public readonly int[] EssB = new int[96]; }

        public event Action<P25P2Call>? CallReceived;
        public event Action<int, short[]>? VoiceReceived;
        public event Action<int, int, int>? NetworkReceived;      // WACN, System ID, NAC

        /// <summary>Windows in which a signalling burst or an encryption sync passed its checks.</summary>
        public long Frames { get; private set; }
        public bool HasScramblingCode => _seedKnown;

        /// <summary>WACN (20 bit), System ID (12 bit) and NAC (12 bit) of the system this channel belongs to.</summary>
        public void SetNetwork(int wacn, int systemId, int nac)
        {
            if (wacn <= 0 || wacn >= 0xFFFFF || systemId <= 0 || systemId >= 0xFFF || nac <= 0 || nac >= 0xFFF) return;
            SetSeed(((ulong)wacn << 24) | ((ulong)systemId << 12) | (uint)nac);
        }

        private void SetSeed(ulong seed)
        {
            if (_seedKnown && seed == _seed) return;
            _seed = seed; _seedKnown = true;
            Sequence(seed, _scramble, SuperframeBits); Array.Copy(_scramble, 0, _scramble, SuperframeBits, SuperframeBits);
        }

        /// <summary>The frame scrambler (BBAC figure 7.1): x^44 + x^34 + x^20 + x^15 + x^9 + x^4 + 1.</summary>
        public static void Sequence(ulong seed, byte[] bits, int count)
        {
            for (var i = 0; i < count; i++)
            {
                bits[i] = (byte)((seed >> 43) & 1);
                var bit = ((seed >> 33) ^ (seed >> 19) ^ (seed >> 14) ^ (seed >> 8) ^ (seed >> 3) ^ (seed >> 43)) & 1;
                seed = (seed << 1) | bit;
            }
        }

        public void Process(IReadOnlyList<float> levels)
        {
            for (var i = 0; i < levels.Count; i++) _lv.Add(levels[i]);
            while (true)
            {
                if (_pol < 0)
                {
                    var s = 0; var found = false;
                    for (; s + SyncLength + Step <= _lv.Count && !found; s++)
                        for (var p = 0; p < 2 && !found; p++)
                            if (SyncErrors(s, p) <= 1) { _pol = p; found = true; }
                    _lv.RemoveRange(0, found ? s - 1 : s);
                    if (!found) return;
                    _offset = -1; _empty = 0;
                }
                // sync (20), then 700 dibits; the next window's sync sits 720 dibits after this one
                if (_lv.Count < Step + SyncLength + 2) return;
                if (Window()) { _empty = 0; Frames++; }
                else if (++_empty > 5) { _pol = -1; _lv.RemoveRange(0, SyncLength); Forget(); continue; }
                var next = Step;
                if (SyncErrors(Step, _pol) > 2) foreach (var at in new[] { Step - 1, Step + 1 }) if (SyncErrors(at, _pol) <= 2) { next = at; break; }
                _lv.RemoveRange(0, next);
                if (_offset >= 0) _offset = (_offset + 4) % 12;
            }
        }

        private void Forget() { _offset = -1; foreach (var c in _ch) { c.Algid = -1; c.Group = c.Source = -1; c.FourV = 0; } }

        private int SyncErrors(int at, int pol)
        {
            if (at + SyncLength > _lv.Count) return 99;
            var e = 0;
            for (var j = 0; j < SyncLength && e <= 3; j++) if (FourFskDemodulator.Dibit(pol == 1 ? -_lv[at + j] : _lv[at + j]) != Sync[j]) e++;
            return e;
        }

        private bool Window()
        {
            for (var i = 0; i < WindowDibits; i++)
            {
                var v = _pol == 1 ? -_lv[SyncLength + i] : _lv[SyncLength + i];
                var d = FourFskDemodulator.Dibit(v); _bit[2 * i] = (byte)(d >> 1); _bit[2 * i + 1] = (byte)(d & 1);
                _rel[i] = Math.Min(Math.Abs(v), Math.Abs(Math.Abs(v) - 2));
            }

            // the I-ISCH words behind timeslots 0..2 say where in the superframe this window starts
            for (var fc = 0; fc < 3; fc++)
            {
                ulong word = 0; for (var i = 0; i < 40; i++) word = (word << 1) | _bit[320 + 360 * fc + i];
                var decoded = Isch(word);
                if (decoded < 0 || ((decoded >> 5) & 3) != 1) continue;
                var loc = (decoded >> 3) & 3; if (loc > 2) continue;
                _offset = ((loc == 0 ? 12 : loc == 1 ? 4 : 8) - fc) % 12;
            }

            var good = false;
            var duid = new int[4];
            for (var ts = 0; ts < 4; ts++)
            {
                var w = 0; foreach (var b in DuidBits) w = (w << 1) | _bit[360 * ts + b];
                duid[ts] = P25Phase2Tables.Duid[w];
            }
            if (!_seedKnown && _offset >= 0)
                for (var ts = 0; ts < 4 && !_seedKnown; ts++)
                    if (duid[ts] is 3 or 9 && RecoverSeed(ts, duid[ts] == 9)) good = true;

            for (var ts = 0; ts < 4; ts++)
            {
                var slot = _offset >= 0 ? (_offset + ts) % 12 : -1;
                var vch = slot >= 0 ? slot & 1 : -1;
                switch (duid[ts])
                {
                    case 0: case 6: if (vch >= 0 && _seedKnown) good |= Voice(ts, vch, duid[ts] == 0); break;
                    case 3: case 4: case 9: if (vch >= 0 && _seedKnown) good |= Signalling(ts, vch, duid[ts], true); break;
                    case 12: case 13: case 15: good |= Signalling(ts, Math.Max(vch, 0), duid[ts], false); break;
                }
            }
            return good;
        }

        private static int Isch(ulong word)
        {
            if (word == SIsch) return -2;
            var best = -2; var bits = 8;
            for (var i = 0; i < P25Phase2Tables.IschWords.Length; i++)
            {
                var d = System.Numerics.BitOperations.PopCount(word ^ P25Phase2Tables.IschWords[i]);
                if (d < bits) { bits = d; best = i; }
            }
            return System.Numerics.BitOperations.PopCount(word ^ SIsch) < bits ? -2 : best;
        }

        // timeslot bit i (0..319) with the scrambling removed
        private byte Clear(int ts, int i) => (byte)(_bit[360 * ts + i] ^ _scramble[360 * ((_offset + ts) % 12) + 20 + i]);

        // ----- voice -----
        private bool Voice(int ts, int vch, bool four)
        {
            var c = _ch[vch]; var good = false;
            if (four)
            {
                if (c.FourV == 0) Array.Clear(c.EssB);
                for (var i = 0; i < 24; i++) c.EssB[24 * c.FourV + i] = Clear(ts, 148 + i);
                c.FourV = (c.FourV + 1) % 4;
            }
            else
            {
                // encryption sync: 16 symbols gathered from the four 4V bursts, 28 parity symbols in this 2V burst, RS(44,16,29)
                var cw = new int[44];
                for (var i = 0; i < 96; i++) cw[i / 6] = (cw[i / 6] << 1) | c.EssB[i];
                for (var i = 0; i < 168; i++) { var at = i < 96 ? 148 + i : 246 + (i - 96); cw[16 + i / 6] = (cw[16 + i / 6] << 1) | Clear(ts, at); }
                if (P25Rs.Decode(cw, 28) >= 0) { c.Algid = (cw[0] << 2) | (cw[1] >> 4); good = true; }
                c.FourV = 0;
            }
            if (c.Algid != 0x80) return good;                  // unknown or encrypted: nothing is played
            var frames = four ? 4 : 2;
            var offsets = new[] { 2, 76, 172, 246 };
            for (var f = 0; f < frames; f++)
            {
                var fr = new byte[4, 24]; var next = new int[4];
                for (var x = 0; x < 72; x++)
                {
                    var row = P25Phase2Tables.Subset[x];
                    fr[row, P25Phase2Tables.Schedule[row][next[row]++]] = Clear(ts, offsets[f] + x);
                }
                VoiceReceived?.Invoke(vch, _ambe[vch].DecodeMatrix(fr));
            }
            return good;
        }

        // ----- signalling bursts (FACCH, SACCH, LCCH) -----
        private static readonly (int First, int Count)[] FacchRuns = { (2, 72), (76, 62), (180, 22), (202, 42), (246, 72) };
        private static readonly (int First, int Count)[] SacchRuns = { (2, 72), (76, 108), (184, 60), (246, 72) };

        // bit positions of a burst: the message symbols first, then the parity symbols that are sent
        private static int[] Positions((int First, int Count)[] runs) { var p = new List<int>(); foreach (var (a, n) in runs) for (var i = 0; i < n; i++) p.Add(a + i); return p.ToArray(); }
        private static readonly int[] FacchPos = Positions(FacchRuns), SacchPos = Positions(SacchRuns);

        private bool Signalling(int ts, int vch, int duid, bool scrambled)
        {
            var facch = duid is 9 or 15; var lcch = duid is 4 or 13;
            var pos = facch ? FacchPos : SacchPos;
            var k = facch ? 26 : 30; var sent = facch ? 19 : 22; var full = k + 28;
            var cw = new int[full]; var rel = new float[k + sent];
            for (var s = 0; s < k + sent; s++)
            {
                rel[s] = 9;
                for (var b = 0; b < 6; b++)
                {
                    var at = pos[6 * s + b];
                    cw[s] = (cw[s] << 1) | (scrambled ? Clear(ts, at) : _bit[360 * ts + at]);
                    rel[s] = Math.Min(rel[s], _rel[(360 * ts + at) / 2]);
                }
            }
            var erasures = new List<int>(); for (var s = k + sent; s < full; s++) erasures.Add(s);    // the punctured parity symbols
            var order = new int[k + sent]; for (var s = 0; s < order.Length; s++) order[s] = s;
            Array.Sort((float[])rel.Clone(), order);

            // retry ladder: one more unreliable symbol erased at a time, until the check sum agrees
            var soft = facch ? 4 : 6;
            for (var extra = 0; extra <= soft; extra++)
            {
                if (extra > 0) erasures.Add(order[extra - 1]);
                var word = (int[])cw.Clone();
                if (P25Rs.Decode(word, 28, erasures) < 0) continue;
                var bits = new byte[6 * k]; for (var i = 0; i < bits.Length; i++) bits[i] = (byte)((word[i / 6] >> (5 - i % 6)) & 1);
                if (!(lcch ? Crc16Ok(bits, 164) : Crc12Ok(bits, bits.Length - 12))) continue;
                Message(bits, lcch, facch ? vch : duid == 3 || duid == 12 ? vch ^ 1 : vch);     // a SACCH speaks for the other voice channel
                return true;
            }
            return false;
        }

        /// <summary>CRC-12 of the FACCH and SACCH messages (x^12 + x^11 + x^7 + x^4 + x^2 + x + 1, inverted), sent after them.</summary>
        public static int Crc12(byte[] bits, int count)
        {
            var reg = 0;
            for (var i = 0; i < count + 12; i++) { reg = (reg << 1) | (i < count ? bits[i] : 0); if ((reg & 0x1000) != 0) reg ^= 0x1897; }
            return reg ^ 0xFFF;
        }
        private static bool Crc12Ok(byte[] bits, int count) => Value(bits, count, 12) == Crc12(bits, count);

        /// <summary>CRC-CCITT of the LCCH messages (inverted).</summary>
        public static int Crc16(byte[] bits, int count)
        {
            var reg = 0;
            for (var i = 0; i < count; i++) reg = (((reg >> 15) ^ bits[i]) & 1) != 0 ? ((reg << 1) ^ 0x1021) & 0xFFFF : (reg << 1) & 0xFFFF;
            return reg ^ 0xFFFF;
        }
        private static bool Crc16Ok(byte[] bits, int count) => Value(bits, count, 16) == Crc16(bits, count);

        private static int Value(byte[] bits, int at, int count) { var v = 0; for (var i = 0; i < count; i++) v = (v << 1) | bits[at + i]; return v; }

        // ----- MAC -----
        private void Message(byte[] bits, bool lcch, int vch)
        {
            var mac = new int[26];
            for (var i = 0; i < bits.Length / 8 && i < 23; i++) mac[i] = Value(bits, 8 * i, 8);
            var opcode = mac[0] >> 5;
            var c = _ch[vch & 1];
            if (opcode == 1 && !lcch)                          // MAC_PTT: a transmission starts
            {
                c.Algid = mac[10]; c.Source = (mac[13] << 16) | (mac[14] << 8) | mac[15]; c.Group = (mac[16] << 8) | mac[17]; c.Private = c.Group == 0; c.FourV = 0;
                Report(vch);
            }
            else if (opcode == 2 && !lcch) { c.Algid = -1; c.Group = c.Source = -1; c.FourV = 0; }     // MAC_END_PTT
            else if (opcode is 0 or 3 or 4 or 6)
            {
                var end = (bits.Length - (lcch ? 16 : 12)) / 8;
                for (var at = 1; at < end;)
                {
                    var op = mac[at]; var mfid = op is >= 0x80 and <= 0xBF || op is 0x08 or 0x10 ? mac[at + 1] : 0;
                    var length = Length(mfid, op, mac[at + 2]);
                    if (length == 0 || at + length > end) break;
                    if (op is 0x01 or 0x21) { Voice(c, vch, mac[at + 1], (mac[at + 2] << 8) | mac[at + 3], (mac[at + 4] << 16) | (mac[at + 5] << 8) | mac[at + 6], false); }
                    else if (op is 0x02 or 0x22) { Voice(c, vch, mac[at + 1], (mac[at + 2] << 16) | (mac[at + 3] << 8) | mac[at + 4], (mac[at + 5] << 16) | (mac[at + 6] << 8) | mac[at + 7], true); }
                    else if (op is 0x7B or 0xFB)               // network status broadcast
                    {
                        var wacn = (mac[at + 2] << 12) | (mac[at + 3] << 4) | (mac[at + 4] >> 4);
                        var system = ((mac[at + 4] & 0xF) << 8) | mac[at + 5];
                        var n = at + (op == 0x7B ? 9 : 11); var nac = ((mac[n] & 0xF) << 8) | mac[n + 1];
                        SetNetwork(wacn, system, nac); NetworkReceived?.Invoke(wacn, system, nac);
                    }
                    at += length;
                }
            }
        }

        private void Voice(Channel c, int vch, int service, int group, int source, bool priv)
        {
            c.Group = group; c.Source = source; c.Private = priv;
            if ((service & 0x40) == 0 && c.Algid < 0) c.Algid = 0x80; else if ((service & 0x40) != 0 && c.Algid is -1 or 0x80) c.Algid = 0;
            Report(vch);
        }

        private void Report(int vch)
        {
            var c = _ch[vch & 1];
            CallReceived?.Invoke(new P25P2Call { Channel = vch & 1, Group = c.Group, Source = c.Source, Private = c.Private, Encrypted = c.Algid >= 0 && c.Algid != 0x80 });
        }

        // whole message length in octets; manufacturer messages mostly carry it in the third octet
        private static int Length(int mfid, int opcode, int third)
        {
            var coded = third & 0x3F;
            if (opcode is 0x08 or 0x10 && (mfid & 0x3F) > 0) return mfid & 0x3F;      // the second octet here is not a manufacturer
            if (mfid == 0x90 && opcode is 0x81 or 0x82 or 0x85 or 0x87 or 0x89 or 0x8B or 0x8F or 0x91 or 0x95 or 0xA0 && coded >= 3) return coded;
            var vendor = mfid switch { 0x90 => P25Phase2Tables.Motorola, 0xA4 => P25Phase2Tables.Harris, 0xD8 => P25Phase2Tables.Tait, _ => null };
            if (vendor != null)
            {
                foreach (var (o, l) in vendor) if (o == opcode) return l;
                if (opcode is >= 0x80 and <= 0xBF) return 0;
            }
            foreach (var (o, l) in P25Phase2Tables.Standard) if (o == opcode) return l;
            return 0;
        }

        // ----- the scrambling code from a scrambled burst -----
        // The sequence is linear in the 44 bit code, and the received word minus the sequence must satisfy the parity equations of the Reed-Solomon code:
        // 114 (FACCH) or 132 (SACCH) linear equations in 44 unknowns. Only a burst without bit errors gives a solution; its CRC-12 then confirms it.
        private bool RecoverSeed(int ts, bool facch)
        {
            var pos = facch ? FacchPos : SacchPos;
            var k = facch ? 26 : 30; var sent = facch ? 19 : 22;
            var start = 360 * ((_offset + ts) % 12) + 20;

            ulong[] Syndrome(Func<int, int> bit)
            {
                var info = new int[k]; for (var s = 0; s < k; s++) for (var b = 0; b < 6; b++) info[s] = (info[s] << 1) | bit(pos[6 * s + b]);
                var parity = P25Rs.Parity(info, 28);
                var syn = new ulong[3];
                for (var i = 0; i < 6 * sent; i++) if ((((parity[i / 6] >> (5 - i % 6)) & 1) ^ bit(pos[6 * k + i])) != 0) syn[i >> 6] |= 1UL << (i & 63);
                return syn;
            }

            var seq = new byte[SuperframeBits];
            var columns = new ulong[45][];
            for (var u = 0; u < 44; u++) { Sequence(1UL << u, seq, SuperframeBits); columns[u] = Syndrome(at => seq[(start + at) % SuperframeBits]); }
            columns[44] = Syndrome(at => _bit[360 * ts + at]);

            // one row per equation: the 44 coefficients and the right hand side in bit 44
            var rows = new ulong[6 * sent];
            for (var i = 0; i < rows.Length; i++) for (var u = 0; u <= 44; u++) rows[i] |= ((columns[u][i >> 6] >> (i & 63)) & 1) << u;
            var rank = 0;
            for (var u = 0; u < 44; u++)
            {
                var p = rank; while (p < rows.Length && ((rows[p] >> u) & 1) == 0) p++;
                if (p == rows.Length) return false;
                (rows[rank], rows[p]) = (rows[p], rows[rank]);
                for (var i = 0; i < rows.Length; i++) if (i != rank && ((rows[i] >> u) & 1) != 0) rows[i] ^= rows[rank];
                rank++;
            }
            for (var i = rank; i < rows.Length; i++) if (rows[i] != 0) return false;        // bit errors: no code fits
            ulong seed = 0; for (var u = 0; u < 44; u++) seed |= ((rows[u] >> 44) & 1) << u;
            if (seed == 0) return false;

            Sequence(seed, seq, SuperframeBits);
            var bits = new byte[6 * k]; for (var i = 0; i < bits.Length; i++) bits[i] = (byte)(_bit[360 * ts + pos[i]] ^ seq[(start + pos[i]) % SuperframeBits]);
            if (!Crc12Ok(bits, bits.Length - 12)) return false;
            SetSeed(seed);
            NetworkReceived?.Invoke((int)(seed >> 24), (int)((seed >> 12) & 0xFFF), (int)(seed & 0xFFF));
            return true;
        }
    }
}
