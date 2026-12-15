using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// EDACS control channel and ProVoice voice frames, both 9600 baud two level FSK. Ported from dsd-neo (src/protocol/edacs, src/protocol/provoice; ISC / GPL-3.0-or-later,
    /// EDACS message layouts from EDACS-FM by lwvmobile and ledacs by SP5WWP). The BCH(40,28) check is our own computation. Feed it the symbol levels of a 9600 baud
    /// <see cref="GmskDemodulator"/> (either polarity).
    /// </summary>
    public sealed class EdacsReceiver
    {
        /// <summary>A control channel message, in words.</summary>
        public event Action<string>? MessageReceived;
        /// <summary>160 samples of 8 kHz audio of a ProVoice call.</summary>
        public event Action<short[]>? VoiceReceived;
        /// <summary>Control channel frames that passed their check.</summary>
        public long Frames { get; private set; }
        /// <summary>ProVoice frames that followed the previous one at the right distance.</summary>
        public long VoiceFrames { get; private set; }
        /// <summary>True once the messages showed the system uses extended addressing.</summary>
        public bool Extended { get; private set; }

        private const string ControlSync = "313131313131313131313111333133133131313131313131";
        private static readonly string[] VoiceSyncs = { "13131333111311311133113311331133", "31131311331331111133131311311133" };
        private const int ControlSymbols = 240, VoiceSymbols = 736, VoiceFrameSymbols = 768;

        private ulong _register; private long _n;
        private int _controlLeft, _voiceLeft; private bool _controlInvert, _voiceInvert, _voiceRunning;
        private long _voiceSyncAt = -1;
        private readonly byte[] _control = new byte[ControlSymbols], _voice = new byte[VoiceSymbols];
        private readonly ImbeDecoder _imbe = new();
        private readonly Dictionary<string, long> _shown = new();
        private int _extendedHints;

        private static ulong Word(string pattern) { ulong w = 0; foreach (var c in pattern) w = (w << 1) | (c == '1' ? 1u : 0u); return w; }
        private static readonly ulong ControlWord = Word(ControlSync);
        private static readonly ulong[] VoiceWords = { Word(VoiceSyncs[0]), Word(VoiceSyncs[1]) };

        public void Process(IReadOnlyList<float> levels)
        {
            for (var i = 0; i < levels.Count; i++) Symbol(levels[i] > 0 ? 1 : 0);
        }

        private void Symbol(int positive)
        {
            _register = (_register << 1) | (uint)positive; _n++;
            if (_controlLeft > 0)
            {
                _control[ControlSymbols - _controlLeft] = (byte)(_controlInvert ? positive ^ 1 : positive);
                if (--_controlLeft == 0) Control();
            }
            if (_voiceLeft > 0)
            {
                _voice[VoiceSymbols - _voiceLeft] = (byte)(_voiceInvert ? positive : positive ^ 1);
                if (--_voiceLeft == 0 && _voiceRunning) Voice();
            }

            if (_controlLeft == 0 && _n >= 48)
            {
                var difference = System.Numerics.BitOperations.PopCount((_register ^ ControlWord) & 0xFFFFFFFFFFFFUL);
                if (difference <= 2 || difference >= 46) { _controlLeft = ControlSymbols; _controlInvert = difference >= 46; }
            }
            if (_voiceLeft == 0 && _n >= 32)
            {
                foreach (var word in VoiceWords)
                {
                    var difference = System.Numerics.BitOperations.PopCount((uint)(_register ^ word));
                    if (difference is > 0 and < 32) continue;                              // the sync word must be exact: nothing inside the frame can be checked
                    _voiceRunning = _voiceSyncAt >= 0 && Math.Abs(_n - _voiceSyncAt - VoiceFrameSymbols) <= 1;   // one sync alone is no call
                    _voiceSyncAt = _n; _voiceLeft = VoiceSymbols; _voiceInvert = difference == 32;
                    break;
                }
            }
        }

        // ----- control channel: two messages, each sent three times, the middle copy inverted -----
        private void Control()
        {
            if (!Message(0, out var first) || !Message(120, out var second)) return;
            Frames++;
            Describe(first, second);
        }

        private bool Message(int at, out int message)
        {
            ulong a = Bits(at), b = ~Bits(at + 40) & 0xFFFFFFFFFFUL, c = Bits(at + 80);
            var voted = (a & b) | (a & c) | (b & c);
            message = (int)(voted >> 12);
            return Encode(message) == voted;
        }

        private ulong Bits(int at) { ulong v = 0; for (var i = 0; i < 40; i++) v = (v << 1) | _control[at + i]; return v; }

        /// <summary>28 information bits followed by the 12 parity bits of the shortened BCH(63,51), g(x) = x^12+x^10+x^8+x^5+x^4+x^3+1.</summary>
        internal static ulong Encode(int message)
        {
            var remainder = (ulong)(uint)message << 12;
            for (var bit = 39; bit >= 12; bit--) if (((remainder >> bit) & 1) != 0) remainder ^= 0x1539UL << (bit - 12);
            return ((ulong)(uint)message << 12) | remainder;
        }

        private void Describe(int m1, int m2)
        {
            int mt1 = (m1 >> 23) & 0x1F, mt2 = (m1 >> 19) & 0xF;
            int mtA = (m1 >> 25) & 7, mtB = (m1 >> 22) & 7, mtD = (m1 >> 17) & 0x1F;
            if (mtA == 4 && !Extended && ++_extendedHints >= 2) Extended = true;          // standard systems never send message type A = 4
            var text = Extended ? ExtendedText(m1, m2, mt1, mt2) : StandardText(m1, m2, mtA, mtB, mtD);
            if (text == null) return;
            if (_shown.TryGetValue(text, out var last) && _n - last < 9600 * 30) return;  // the channel repeats itself all the time
            if (_shown.Count > 500) _shown.Clear();
            _shown[text] = _n;
            MessageReceived?.Invoke(text);
        }

        private static string? StandardText(int m1, int m2, int mtA, int mtB, int mtD)
        {
            var group = m1 & 0x7FF; var lid = m1 & 0x3FFF;
            switch (mtA)
            {
                case <= 3:
                    return $"{((mtA & 1) != 0 ? "digital" : "analog")} group call {group} from {((m1 & 0x1FC0000) >> 11) | ((m2 & 0xFE0000) >> 17)} on channel {(m1 >> 12) & 0x1F}{((mtA & 2) != 0 ? " (emergency)" : "")}";
                case 5:
                    return $"data call {((m1 & 0x4000) != 0 ? "unit " + lid : "group " + group)} on channel {(m1 >> 15) & 0x1F}";
                case 6:
                    return $"login: unit {lid} on group {(m1 >> 14) & 0x7FF}";
                case 7: break;
                default: return null;
            }
            switch (mtB)
            {
                case 0: return $"status {(m1 >> 14) & 0xFF} from unit {lid}";
                case 3:
                    {
                        var individual = (m1 & 0x4000) != 0; var type = (m1 >> 20) & 3;
                        var digital = type is 1 or 3 ? "digital" : "analog";
                        var emergency = !individual && (m1 & 0x2000) != 0 ? " (emergency)" : "";
                        return individual ? $"{digital} private call to {lid} from {m2 & 0x3FFF} on channel {(m1 >> 15) & 0x1F}" : $"{digital} group call {group} on channel {(m1 >> 15) & 0x1F}{emergency}";
                    }
                case 7: break;
                default: return null;
            }
            return mtD switch
            {
                0x01 => ((m1 >> 4) & 0x1F) == 0 ? null : $"adjacent site {(m1 >> 4) & 0x1F}, control channel {(m1 >> 12) & 0x1F}",
                >= 0x08 and <= 0x0B => $"site {m1 & 0x1F}, control channel {(m1 >> 12) & 0x1F}{((m1 & 0x40) != 0 ? " (failsoft)" : "")}",
                _ => null
            };
        }

        private static string? ExtendedText(int m1, int m2, int mt1, int mt2)
        {
            int lcn = (m1 >> 17) & 0x1F, group = m1 & 0xFFFF, source = m2 & 0xFFFFF;
            switch (mt1)
            {
                case 0x01: return $"TDMA group call {group} from {source} on channel {lcn}";
                case 0x02: return $"data group call {group} from {source} on channel {lcn}";
                case 0x03 or 0x06: return $"{(mt1 == 3 ? "digital" : "analog")} group call {group} from {source} on channel {lcn}{((m2 & 0x100000) != 0 ? " (emergency)" : "")}";
                case 0x10: return $"{((m1 & 0x200000) != 0 ? "digital" : "analog")} private call to {m1 & 0xFFFFF} from {source} on channel {(m2 >> 20) & 0x1F}";
                case 0x12: return $"channel {(m2 >> 20) & 0x1F} assigned to {source}";
                case 0x16: return $"system all call from {source} on channel {lcn}";
                case 0x19: return $"login: unit {source} on group {group}";
                case 0x1F: break;
                default: return null;
            }
            return mt2 switch
            {
                0x1 => (m1 & 0xFF) == 0 ? null : $"adjacent site {m1 & 0xFF}, control channel {(m1 >> 12) & 0x1F}",
                0x8 => $"system {m1 & 0xFFFF:X4}, control channel {m2 & 0x1F}",
                0xA => $"site {((m1 & 0x7000) >> 7) | (m1 & 0x1F)}, area {(m1 >> 5) & 0x7F}",
                _ => null
            };
        }

        // ----- ProVoice: 144 header bits, two IMBE frames, 2 + 16 bits, two IMBE frames, 2 bits -----
        private static readonly int[] InterleaveRow = {
            0, 1, 2, 3, 4, 6, 0, 1, 2, 3, 4, 6, 0, 1, 2, 3, 4, 6, 0, 1, 2, 3, 5, 6, 0, 1, 2, 3, 5, 6, 0, 1, 2, 3, 5, 6,
            0, 1, 3, 4, 5, 6, 1, 2, 3, 4, 5, 6, 0, 1, 2, 3, 4, 6, 0, 1, 2, 3, 4, 6, 0, 1, 2, 3, 4, 6, 0, 1, 2, 3, 5, 6,
            0, 1, 2, 3, 5, 6, 0, 1, 2, 3, 5, 6, 1, 2, 3, 4, 5, 6, 1, 2, 3, 4, 5, 0, 1, 2, 3, 4, 6, 0, 1, 2, 3, 4, 6, 0,
            1, 2, 3, 5, 6, 0, 1, 2, 3, 5, 6, 0, 1, 2, 3, 5, 6, 0, 1, 2, 4, 5, 6, 1, 2, 3, 4, 5, 6, 1, 2, 3, 4, 6
        };
        private static readonly int[] InterleaveColumn = {
            18, 18, 17, 16, 7, 21, 15, 15, 14, 13, 4, 18, 12, 12, 11, 10, 1, 15, 9, 9, 8, 7, 13, 12, 6, 6, 5, 4, 10, 9, 3, 3, 2, 1, 7, 6,
            0, 0, 22, 13, 4, 3, 21, 20, 19, 10, 1, 0, 17, 17, 16, 15, 6, 20, 14, 14, 13, 12, 3, 17, 11, 11, 10, 9, 0, 14, 8, 8, 7, 6, 12, 11,
            5, 5, 4, 3, 9, 8, 2, 2, 1, 0, 6, 5, 23, 22, 21, 12, 3, 2, 20, 19, 18, 9, 0, 16, 16, 15, 14, 5, 19, 13, 13, 12, 11, 2, 16, 10,
            10, 9, 8, 14, 13, 7, 7, 6, 5, 11, 10, 4, 4, 3, 2, 8, 7, 1, 1, 0, 14, 5, 4, 22, 21, 20, 11, 2, 1, 19, 18, 17, 8, 22
        };

        private void Voice()
        {
            VoiceFrames++;
            Pair(144);
            Pair(144 + 286 + 18);
        }

        private void Pair(int at)
        {
            var one = Matrix(); var two = Matrix();
            var p = 0;                                                                   // position in the interleave schedule, shared by both frames
            void Load(byte[][] frame, int count) { for (var i = 0; i < count; i++, p++) frame[InterleaveRow[p]][InterleaveColumn[p]] = _voice[at++]; }
            void Both(int count) { Load(one, count); p -= count; Load(two, count); }
            for (var i = 0; i < 11; i++) Both(6);
            Load(one, 6); p -= 6; Load(two, 4); at += 2; Load(two, 2);
            for (var i = 0; i < 3; i++) Both(6);
            Both(5);
            for (var i = 0; i < 7; i++) Both(6);
            Both(5);
            VoiceReceived?.Invoke(_imbe.Decode7100(one));
            VoiceReceived?.Invoke(_imbe.Decode7100(two));
        }

        private static byte[][] Matrix()
        {
            var m = new byte[7][]; for (var i = 0; i < 7; i++) m[i] = new byte[24]; return m;
        }
    }
}
