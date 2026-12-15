using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>The group (or called unit) and the calling unit of an X2-TDMA transmission.</summary>
    public sealed record X2Call(bool Private, int Target, int Source, bool Encrypted)
    {
        public override string ToString() => Encrypted ? "encrypted call" : $"{Source} -> {(Private ? "unit" : "TG")} {Target}";
    }

    /// <summary>
    /// X2-TDMA voice (two slots, bursts laid out like DMR, AMBE+2): superframes of six bursts, the synchronisation word in the first and the link control spread over the next four.
    /// Ported from dsd-neo (src/protocol/x2tdma, GPL-3.0-or-later). Nothing in it has error protection: a call is reported when two superframes say the same, and voice plays from the
    /// second superframe in step. Feed it the symbol levels of a 4800 baud <see cref="FourFskDemodulator"/> (normal polarity).
    /// </summary>
    public sealed class X2TdmaReceiver
    {
        public event Action<X2Call>? CallReceived;
        /// <summary>160 samples of 8 kHz audio.</summary>
        public event Action<short[]>? VoiceReceived;
        /// <summary>Superframes that followed an earlier one at the right distance.</summary>
        public long Frames { get; private set; }

        private const int Superframe = 6 * 288, Ring = 4096;
        private static readonly int[][] VoiceSyncs = { Dibits("113131333331313331113311"), Dibits("131331111333333311111131") };
        private static readonly int[] Table1 = { 8,0, 9,11, 10,22, 11,32, 12,42, 13,52, 14,62, 16,1, 17,12, 18,23, 19,33, 20,43, 21,53, 22,63, 24,2, 25,13, 26,24, 27,34, 28,44, 29,54, 30,64, 32,3, 33,14, 34,25, 35,35, 36,45, 37,55, 38,65 };
        private static readonly int[] Table2 = { 8,4, 9,15, 10,26, 11,36, 12,46, 13,56, 14,66, 16,5, 17,16, 18,27, 19,37, 20,47, 21,57, 22,67, 24,6, 25,17, 26,28, 27,38, 28,48, 29,58, 30,68, 32,7, 33,18, 34,29, 35,39, 36,49, 37,59, 38,69 };
        // the fourth signalling burst carries only the last bits of the link control: (bit of the sync field, bit of the 72 bit link control)
        private static readonly int[] Table4 = { 8,8, 9,19, 10,30, 11,40, 12,50, 13,60, 14,70, 16,9, 17,20, 18,31, 19,41, 20,51, 21,61, 22,71, 24,10, 25,21 };

        private sealed class Chain { public long Start; public int Next; public bool Proven; public readonly byte[] Link = new byte[72]; public bool Encrypted; }
        private readonly float[] _levels = new float[Ring]; private long _n;
        private readonly List<Chain> _chains = new();
        private readonly List<long> _starts = new();
        private readonly bool[] _clear = new bool[2];
        private string _lastLink = ""; private X2Call? _reported;
        private Chain? _speaking; private long _spoke;
        private readonly AmbePlus2Decoder _ambe = new();

        // the sync words use only the two outer levels: '1' is +3, '3' is -3
        private static int[] Dibits(string s) { var d = new int[s.Length]; for (var i = 0; i < s.Length; i++) d[i] = s[i] == '1' ? 1 : -1; return d; }

        public void Process(IReadOnlyList<float> levels)
        {
            for (var i = 0; i < levels.Count; i++)
            {
                _levels[(int)(_n % Ring)] = levels[i]; _n++;
                if (_n >= 78) Search();
                for (var c = _chains.Count - 1; c >= 0; c--)
                    if (_n >= _chains[c].Start + 288L * _chains[c].Next + 78 && Burst(_chains[c])) _chains.RemoveAt(c);
            }
        }

        private float At(long i) => _levels[(int)(i % Ring)];
        private int Dibit(long i) => FourFskDemodulator.Dibit(At(i));

        private void Search()
        {
            var at = _n - 24;
            // only the normal polarity: upside down, every voice sync word is a data sync word, so the two cannot be told apart
            foreach (var word in VoiceSyncs)
            {
                var errors = 0;
                for (var j = 0; j < 24 && errors <= 1; j++) if ((At(at + j) > 0 ? 1 : -1) != word[j]) errors++;
                if (errors > 1) continue;
                if (at < 54) return;
                var proven = _starts.Exists(start => Math.Abs(at - start - Superframe * Math.Round((at - start) / (double)Superframe)) <= 3 && at - start > Superframe / 2 && at - start < 4 * Superframe);
                _starts.Add(at); if (_starts.Count > 8) _starts.RemoveAt(0);
                _chains.Add(new Chain { Start = at, Proven = proven });
                if (proven) Frames++;
                return;
            }
        }

        // one burst: AMBE (36 dibits), first half of the second AMBE (18), sync or signalling (24), second half (18), third AMBE (36). True when the superframe is over.
        private bool Burst(Chain chain)
        {
            var at = chain.Start + 288L * chain.Next;
            var n = chain.Next++;
            var slot = (int)((chain.Start % 288) / 144);
            if (at - 54 < 0 || at - 54 < _n - Ring) return true;
            var field = Bits(at, 24);
            if (n >= 1 && n <= 4)
            {
                if (n == 1) chain.Encrypted = field[3] != 0 || field[4] != 0;
                var table = n == 1 ? Table1 : n == 2 ? Table2 : n == 4 ? Table4 : null;
                if (table != null) for (var i = 0; i < table.Length; i += 2) chain.Link[table[i + 1]] = field[table[i]];
                if (n == 1) _clear[slot] = !chain.Encrypted;
                if (n == 4) Link(chain);
            }
            if (chain.Proven && _clear[slot]) Speak(chain, at);
            return chain.Next >= 6;
        }

        private byte[] Bits(long from, int dibits)
        {
            var b = new byte[2 * dibits];
            for (var i = 0; i < dibits; i++) { var d = Dibit(from + i); b[2 * i] = (byte)(d >> 1); b[2 * i + 1] = (byte)(d & 1); }
            return b;
        }

        private void Speak(Chain chain, long at)
        {
            // one voice at a time: the other slot waits until this one has been silent for two superframes
            var same = _speaking != null && Math.Abs(chain.Start - _speaking.Start - Superframe * Math.Round((chain.Start - _speaking.Start) / (double)Superframe)) <= 20;
            if (!same && _speaking != null && at - _spoke < 2 * Superframe) return;
            _speaking = chain; _spoke = at;
            var before = Bits(at - 54, 54); var after = Bits(at + 24, 54);
            var middle = new byte[72];
            Array.Copy(before, 72, middle, 0, 36); Array.Copy(after, 0, middle, 36, 36);
            VoiceReceived?.Invoke(_ambe.Decode(before.AsSpan(0, 72)));
            VoiceReceived?.Invoke(_ambe.Decode(middle));
            VoiceReceived?.Invoke(_ambe.Decode(after.AsSpan(36, 72)));
        }

        private void Link(Chain chain)
        {
            int Value(int from, int count) { var v = 0; for (var i = from; i < from + count; i++) v = (v << 1) | chain.Link[i]; return v; }
            var format = Value(0, 8); var maker = Value(8, 8);
            X2Call call;
            if (chain.Encrypted) call = new X2Call(false, 0, 0, true);
            else if (maker == 0 && format == 0x00) call = new X2Call(false, Value(16 + 16, 16), Value(16 + 32, 24), false);
            else if (maker == 0 && format == 0x03) call = new X2Call(true, Value(16 + 8, 24), Value(16 + 32, 24), false);
            else return;
            var key = call + " " + format;
            var twice = key == _lastLink; _lastLink = key;
            if (!twice || call == _reported || (!call.Encrypted && call.Source == 0)) return;
            _reported = call; CallReceived?.Invoke(call);
        }
    }
}
