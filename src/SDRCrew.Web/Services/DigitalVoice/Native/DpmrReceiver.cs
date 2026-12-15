// SPDX-License-Identifier: GPL-3.0-or-later
// Port to C# of the dPMR mode 1 voice decoder of DSD-neo (https://github.com/arancormonk/dsd-neo), src/protocol/dpmr/ and src/fec/fec.c.
// Copyright (C) 2026 by arancormonk <180709949+arancormonk@users.noreply.github.com> (GPL-3.0-or-later)
// Copyright (C) 2010 DSD Author (ISC: dpmr_voice.c, dpmr_data.c - permission notice in THIRD_PARTY_NOTICES.md)

using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>What one dPMR voice frame says (two control channel halves of 80 ms each).</summary>
    public sealed class DpmrCall
    {
        public string Calling = "", Called = "";
        public int ColourCode = -1;
        public bool Scrambled, FromHeader;
        public override string ToString() => (Calling.Length > 0 ? Calling : "?") + " -> " + (Called.Length > 0 ? Called : "?") + (ColourCode >= 0 ? $" (CC {ColourCode})" : "") + (Scrambled ? " SCRAMBLED" : "");
    }

    /// <summary>
    /// dPMR (ETSI TS 102 658) voice receiver: 4FSK at 2400 baud. Feed it the symbol levels of a <see cref="FourFskDemodulator"/> running at 2400 baud.
    /// A frame is FS2 (12 symbols), then twice: control channel half (36), voice (4 x 36), with the colour code (12) between the two.
    /// Nothing is believed or played before the CRC-7 of the control channel has proven the transmission: both halves of a frame at once, or one half in two frames running.
    /// Scrambled voice is reported and not played.
    /// </summary>
    public sealed class DpmrReceiver
    {
        private const int Slip = 4, SyncLength = 12, BodyLength = 372, FrameLength = SyncLength + BodyLength;
        private static readonly int[] Sync = { 1, 1, 3, 3, 3, 3, 1, 3, 1, 3, 3, 1 };              // "113333131331": 1 = +3, 3 = -3
        private static readonly int[] SyncInverted = { 3, 3, 1, 1, 1, 1, 3, 1, 3, 1, 1, 3 };

        private readonly List<float> _lv = new();
        private readonly AmbePlus2Decoder _ambe = new();
        private int _pol = -1;                       // -1 searching, 0 normal, 1 inverted
        private int _weakStreak, _noEvidence, _colour = -1, _scrambled, _mode;     // _scrambled: 0 unknown, 1 clear, 2 scrambled; _mode: checked communication mode + 1
        private bool _confirmed;
        private string _calling = "", _called = "";

        public event Action<DpmrCall>? CallReceived;
        /// <summary>The end frame of a transmission.</summary>
        public event Action? CallEnded;
        public event Action<short[]>? VoiceReceived;

        /// <summary>Frames of a confirmed transmission that carried at least one checked control channel half.</summary>
        public long Frames { get; private set; }

        public void Process(IReadOnlyList<float> levels)
        {
            for (var i = 0; i < levels.Count; i++) { _lv.Add(levels[i]); HeaderAndEnd(levels[i]); }
            while (true)
            {
                if (_pol < 0)
                {
                    var found = false;
                    // the 12 symbol sync word also turns up by chance inside voice data (in either polarity): a second one a frame later is required
                    var s = 0;
                    for (; s + FrameLength + SyncLength + 1 <= _lv.Count && !found; s++)
                        for (var p = 0; p < 2 && !found; p++)
                            if (SyncErrors(s, p) <= 1 && (SyncErrors(s + FrameLength, p) <= 1 || SyncErrors(s + FrameLength - 1, p) <= 1 || SyncErrors(s + FrameLength + 1, p) <= 1)) { _pol = p; found = true; }
                    _lv.RemoveRange(0, found ? s - 1 : s);
                    if (!found) return;
                }
                if (_lv.Count < FrameLength + SyncLength + Slip) return;
                if (!DecodeFrame())
                {
                    if (++_noEvidence > 3) { Lose(); _lv.RemoveRange(0, SyncLength); continue; }
                }
                else _noEvidence = 0;
                // the next frame starts right behind this one; symbol slips (timing loop still settling) are followed
                var next = FrameLength;
                for (var d = 1; d <= Slip && SyncErrors(next, _pol) > 1; d++)
                    foreach (var at in new[] { FrameLength - d, FrameLength + d }) if (SyncErrors(at, _pol) <= 1) { next = at; break; }
                _lv.RemoveRange(0, next);
            }
        }

        // ----- header frame (FS1, MI0, channel code, MI1) and end frame (FS3, END, END): read on their own, outside the voice frame tracking (ETSI TS 102 658 11.5, 11.6) -----
        private static readonly int[] Fs1 = { 1, 1, 1, 3, 3, 3, 3, 3, 1, 1, 3, 3, 1, 3, 1, 1, 3, 1, 1, 1, 1, 3, 1, 3 };
        private static readonly int[] Fs3 = { 1, 3, 3, 1, 3, 1, 3, 3, 3, 3, 1, 1 };
        private const int HeaderSymbols = 24 + 132, EndSymbols = 12 + 36;
        private readonly float[] _past = new float[HeaderSymbols]; private long _seen;

        private float Past(int back) => _past[(int)((_seen - 1 - back) % HeaderSymbols)];                  // back 0 = the newest symbol
        private int PastDibit(int back, int pol) => FourFskDemodulator.Dibit(pol == 1 ? -Past(back) : Past(back));

        private byte[] PastBits(int first, int symbols, int pol)                                             // first = symbols back from the newest
        {
            var b = new byte[2 * symbols];
            for (var i = 0; i < symbols; i++) { var d = PastDibit(first - i, pol); b[2 * i] = (byte)(d >> 1); b[2 * i + 1] = (byte)(d & 1); }
            return b;
        }

        private bool WordAt(int[] word, int back, int pol, int allowed)
        {
            var errors = 0;
            for (var j = 0; j < word.Length && errors <= allowed; j++) if (PastDibit(back - j, pol) != word[j]) errors++;
            return errors <= allowed;
        }

        private void HeaderAndEnd(float level)
        {
            _past[(int)(_seen % HeaderSymbols)] = level; _seen++;
            for (var pol = 0; pol < 2; pol++)
            {
                if (_seen >= HeaderSymbols && WordAt(Fs1, HeaderSymbols - 1, pol, 1))
                {
                    var info = DecodeMi(PastBits(131, 60, pol)) ?? DecodeMi(PastBits(59, 60, pol));
                    if (info != null) Header(info, ColourCode(PastBits(71, 12, pol)));
                }
                if (_confirmed && _seen >= EndSymbols && WordAt(Fs3, EndSymbols - 1, pol, 0) && (DecodeEnd(PastBits(35, 18, pol), 0) || DecodeEnd(PastBits(17, 18, pol), 0) || DecodeEnd(PastBits(17, 18, pol), 36)))
                {
                    CallEnded?.Invoke();
                    _confirmed = false; _weakStreak = 0; _calling = _called = "";
                }
            }
        }

        private void Header(byte[] info, int colour)
        {
            var type = Value(info, 0, 4); var mode = Value(info, 52, 3);
            if (type == 0xD || (type is 0 or 5 or 6 && mode == 7)) return;                                     // reserved values: not a message
            if (type != 0) return;                                                                            // only a "communications start" opens a call
            _called = AirInterfaceId(Value(info, 4, 24)); _calling = AirInterfaceId(Value(info, 28, 24));
            _confirmed = true; _weakStreak = 0; _mode = mode + 1; _scrambled = Value(info, 55, 2) == 3 ? 2 : 1;
            if (colour >= 0) _colour = colour;
            CallReceived?.Invoke(new DpmrCall { Calling = _calling, Called = _called, ColourCode = _colour, Scrambled = _scrambled == 2, FromHeader = true });
        }

        // 72 information bits + CRC-8 (x^8 + x^2 + x + 1), ten Hamming(12,8) words, 12 x 10 interleave, scrambler
        private static byte[]? DecodeMi(byte[] air)
        {
            var clear = Descramble(air);
            var coded = new byte[120];
            for (var r = 0; r < 12; r++) for (var c = 0; c < 10; c++) coded[c * 12 + r] = clear[r * 10 + c];
            var data = new byte[80];
            for (var w = 0; w < 10; w++) if (!Hamming128(coded, 12 * w, data, 8 * w)) return null;
            return Crc(data, 72, 0x07, 8) == Value(data, 72, 8) ? data : null;
        }

        // 17 information bits + CRC-7, three Hamming(12,8) words; the second copy may continue the scrambler of the first
        private static bool DecodeEnd(byte[] air, int keyOffset)
        {
            var padded = new byte[keyOffset + 36]; Array.Copy(air, 0, padded, keyOffset, 36);
            var clear = Descramble(padded);
            var coded = new byte[36]; Array.Copy(clear, keyOffset, coded, 0, 36);
            var data = new byte[24];
            for (var w = 0; w < 3; w++) if (!Hamming128(coded, 12 * w, data, 8 * w)) return false;
            return Crc(data, 17, 0x09, 7) == Value(data, 17, 7);
        }

        private static int Crc(byte[] bits, int count, int poly, int width)
        {
            var mask = (1 << width) - 1; var reg = 0;
            for (var i = 0; i < count; i++) reg = (((reg >> (width - 1)) ^ bits[i]) & 1) != 0 ? ((reg << 1) ^ poly) & mask : (reg << 1) & mask;
            return reg;
        }

        // one Hamming(12,8) word into 8 bits; false when the errors are more than the code can repair
        private static bool Hamming128(byte[] word, int at, byte[] output, int to)
        {
            var syndrome = 0;
            for (var row = 0; row < 4; row++) { var s = 0; for (var c = 0; c < 12; c++) s ^= word[at + c] & (HammingH[row][c] - '0'); syndrome = (syndrome << 1) | s; }
            Array.Copy(word, at, output, to, 8);
            if (syndrome == 0) return true;
            for (var c = 0; c < 12; c++)
            {
                var column = 0; for (var row = 0; row < 4; row++) column = (column << 1) | (HammingH[row][c] - '0');
                if (column != syndrome) continue;
                if (c < 8) output[to + c] ^= 1;
                return true;
            }
            return false;
        }

        private void Lose() { _pol = -1; _confirmed = false; _weakStreak = 0; _noEvidence = 0; _scrambled = 0; _mode = 0; _colour = -1; _calling = _called = ""; }

        private int SyncErrors(int at, int pol)
        {
            if (at + SyncLength > _lv.Count) return 99;
            var s = pol == 0 ? Sync : SyncInverted; var e = 0;
            for (var j = 0; j < SyncLength; j++) if (FourFskDemodulator.Dibit(_lv[at + j]) != s[j]) e++;
            return e;
        }

        private int Dibit(int i) => FourFskDemodulator.Dibit(_pol == 1 ? -_lv[i] : _lv[i]);

        private byte[] Bits(int firstSymbol, int symbols)
        {
            var b = new byte[2 * symbols];
            for (var i = 0; i < symbols; i++) { var d = Dibit(firstSymbol + i); b[2 * i] = (byte)(d >> 1); b[2 * i + 1] = (byte)(d & 1); }
            return b;
        }

        private sealed class Half { public bool CrcOk, Clean; public int Number, Mode, Version, SlowData, Id; }

        // returns true when a control channel half passed its CRC
        private bool DecodeFrame()
        {
            const int cch0 = SyncLength, voice0 = cch0 + 36, cc = voice0 + 144, cch1 = cc + 12, voice1 = cch1 + 36;
            var h = new[] { DecodeCch(Bits(cch0, 36)), DecodeCch(Bits(cch1, 36)) };
            var passing = (h[0].CrcOk ? 1 : 0) + (h[1].CrcOk ? 1 : 0);
            var colour = ColourCode(Bits(cc, 12));
            if (colour >= 0 && _colour >= 0 && colour != _colour && passing > 0) { _confirmed = false; _weakStreak = 0; _calling = _called = ""; _scrambled = 0; _mode = 0; }   // another system
            if (passing == 2) { _confirmed = true; _weakStreak = 0; }
            else if (passing == 1) { if (++_weakStreak >= 2) _confirmed = true; }
            else _weakStreak = 0;
            if (passing > 0 && colour >= 0) _colour = colour;

            foreach (var half in h)
            {
                if (!half.CrcOk) continue;
                _scrambled = half.Version == 3 ? 2 : 1;
                _mode = half.Mode + 1;
            }
            // an identity is two checked halves numbered 0 and 1 (called station) or 2 and 3 (calling station)
            if (h[0].CrcOk && h[1].CrcOk && h[0].Clean && h[1].Clean && h[1].Number == h[0].Number + 1 && (h[0].Number is 0 or 2))
            {
                var id = AirInterfaceId((h[0].Id << 12) | h[1].Id);
                if (h[0].Number == 0) _called = id; else _calling = id;
            }
            if (!_confirmed) return passing > 0;
            if (passing > 0) Frames++;
            CallReceived?.Invoke(new DpmrCall { Calling = _calling, Called = _called, ColourCode = _colour, Scrambled = _scrambled == 2 });
            if (_scrambled == 1 && _mode > 0)
            {
                var mode = _mode - 1;
                for (var half = 0; half < 2; half++)
                {
                    if (mode is not (0 or 1 or 5)) break;                                                    // 2, 3, 4 carry data
                    if (mode == 5 && !(h[half].CrcOk && ((h[half].SlowData >> 11) & 3) == 0)) continue;     // voice and attached data: only a half checked as speech
                    var at = half == 0 ? voice0 : voice1;
                    for (var f = 0; f < 4; f++) VoiceReceived?.Invoke(_ambe.Decode(Bits(at + 36 * f, 36)));
                }
            }
            return passing > 0;
        }

        // ----- control channel: scrambler X^9 + X^5 + 1, 6 x 12 interleaver, Hamming(12,8), CRC-7 -----
        private static readonly string[] HammingH = { "101011001000", "110101100100", "111010110010", "010110010001" };

        private static Half DecodeCch(byte[] air)
        {
            var clear = Descramble(air);
            var data = new byte[72];                                            // 12 rows of 6 written, read by columns: six words of 12
            var k = 0;
            for (var j = 0; j < 6; j++) for (var i = 0; i < 12; i++) data[k++] = clear[i * 6 + j];
            var bits = new byte[48]; var clean = true;
            for (var w = 0; w < 6; w++)
            {
                var syndrome = 0;
                for (var row = 0; row < 4; row++) { var s = 0; for (var c = 0; c < 12; c++) s ^= data[12 * w + c] & (HammingH[row][c] - '0'); syndrome = (syndrome << 1) | s; }
                if (syndrome != 0)
                    for (var c = 0; c < 12; c++)
                    {
                        var column = 0; for (var row = 0; row < 4; row++) column = (column << 1) | (HammingH[row][c] - '0');
                        if (column == syndrome) { data[12 * w + c] ^= 1; syndrome = 0; break; }
                    }
                if (syndrome != 0) clean = false;                               // more errors than the code can repair
                Array.Copy(data, 12 * w, bits, 8 * w, 8);
            }
            return new Half
            {
                CrcOk = Crc7(bits, 41) == Value(bits, 41, 7), Clean = clean, Number = Value(bits, 0, 2), Id = Value(bits, 2, 12), Mode = Value(bits, 14, 3), Version = Value(bits, 17, 2), SlowData = Value(bits, 23, 18),
            };
        }

        /// <summary>The dPMR scrambler (ETSI TS 102 658 7.4), register preset to all ones; it is its own inverse.</summary>
        public static byte[] Descramble(byte[] input)
        {
            var reg = 0x1FF; var o = new byte[input.Length];
            for (var i = 0; i < input.Length; i++)
            {
                o[i] = (byte)((input[i] ^ reg) & 1);
                var feedback = ((reg >> 4) ^ reg) & 1;
                reg = (reg >> 1) | (feedback << 8);
            }
            return o;
        }

        public static int Crc7(byte[] bits, int count)
        {
            var reg = 0;
            for (var i = 0; i < count; i++) reg = (((reg >> 6) & 1) ^ bits[i]) != 0 ? ((reg << 1) ^ 0x09) & 0x7F : (reg << 1) & 0x7F;
            return reg;
        }

        private static int Value(byte[] bits, int at, int count) { var v = 0; for (var i = 0; i < count; i++) v = (v << 1) | bits[at + i]; return v; }

        // the 64 channel codes: every second bit is one
        private static readonly int[] ColourCodes =
        {
            0x575F77, 0x577577, 0x57DD75, 0x57F775, 0x55577D, 0x557D7D, 0x55D57F, 0x55FF7F, 0x5F555F, 0x5F7F5F, 0x5FD75D, 0x5FFD5D, 0x5D5D55, 0x5D7755, 0x5DDF57, 0x5DF557,
            0x775DD7, 0x7777D7, 0x77DFD5, 0x77F5D5, 0x7555DD, 0x757FDD, 0x75D7DF, 0x75FDDF, 0x7F57FF, 0x7F7DFF, 0x7FD5FD, 0x7FFFFD, 0x7D5FF5, 0x7D75F5, 0x7DDDF7, 0x7DF7F7,
            0xD755F7, 0xD77FF7, 0xD7D7F5, 0xD7FDF5, 0xD55DFD, 0xD577FD, 0xD5DFFF, 0xD5F5FF, 0xDF5FDF, 0xDF75DF, 0xDFDDDD, 0xDFF7DD, 0xDD57D5, 0xDD7DD5, 0xDDD5D7, 0xDDFFD7,
            0xF75757, 0xF77D57, 0xF7D555, 0xF7FF55, 0xF55F5D, 0xF5755D, 0xF5DD5F, 0xF5F75F, 0xFF5D7F, 0xFF777F, 0xFFDF7D, 0xFFF57D, 0xFD5575, 0xFD7F75, 0xFDD777, 0xFDFD77,
        };

        private static int ColourCode(byte[] bits) => Array.IndexOf(ColourCodes, Value(bits, 0, 24) | 0x555555);

        /// <summary>The dialled string (7 digits, base 10 then base 11 with '*') of an air interface identifier (TS 102 658 A.1.2.1.1.6).</summary>
        public static string AirInterfaceId(int id)
        {
            const int allPrefix0 = 0xF8339C, allCall = 0xF833A6, dialledMax = 0xDF6767;
            if (id >= allPrefix0 && id <= allCall) return id == allCall ? "*******" : (char)('0' + (id - allPrefix0)) + "******";
            if (id > dialledMax) return "#" + id.ToString("X6");
            var place = new[] { 1464100, 146410, 14641, 1331, 121, 11, 1 };
            var text = new char[7];
            for (var i = 0; i < 7; i++) { var digit = id / place[i]; id %= place[i]; text[i] = digit == 10 ? '*' : (char)('0' + digit); }
            return new string(text);
        }
    }
}
