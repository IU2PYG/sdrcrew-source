using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>Parameters of one MFSK variant (IZ8BLY MFSK): all of them use the same convolutional code (K=7, 0x6d/0x4f), a diagonal interleaver and the MFSK varicode.</summary>
    public sealed record MfskParams(string Id, string Name, int SampleRate, int SymLen, int SymBits, int Depth, int BaseTone, int NumTones, int Preamble)
    {
        public double ToneSpacing => (double)SampleRate / SymLen;
        public double Bandwidth => (NumTones - 1) * ToneSpacing;

        public static readonly MfskParams[] All =
        {
            new("mfsk4", "MFSK4", 8000, 2048, 5, 5, 256, 32, 107),
            new("mfsk8", "MFSK8", 8000, 1024, 5, 5, 128, 32, 107),
            new("mfsk11", "MFSK11", 11025, 1024, 4, 10, 93, 16, 107),
            new("mfsk16", "MFSK16", 8000, 512, 4, 10, 64, 16, 107),
            new("mfsk22", "MFSK22", 11025, 512, 4, 10, 46, 16, 107),
            new("mfsk31", "MFSK31", 8000, 256, 3, 10, 32, 8, 107),
            new("mfsk32", "MFSK32", 8000, 256, 4, 10, 32, 16, 107),
            new("mfsk64", "MFSK64", 8000, 128, 4, 10, 16, 16, 180),
            new("mfsk128", "MFSK128", 8000, 64, 4, 20, 8, 16, 214),
            new("mfsk64l", "MFSK64L", 8000, 128, 4, 400, 16, 16, 2500),
            new("mfsk128l", "MFSK128L", 8000, 64, 4, 800, 8, 16, 5000),
        };

        public static MfskParams? Find(string id) { foreach (var p in All) if (p.Id == id) return p; return null; }
    }

    /// <summary>Soft-decision Viterbi decoder of the rate 1/2, K=7 code of MFSK (a port of the fldigi decoder, GPL-3): one decoded bit per pair of 8-bit soft symbols, after a traceback of 45 steps.</summary>
    internal sealed class MfskViterbi
    {
        private const int PathMem = 256, K = 7, Poly1 = 0x6d, Poly2 = 0x4f, States = 1 << (K - 1);
        private readonly int[] _output = new int[1 << K];
        private readonly int[][] _metrics = new int[PathMem][], _history = new int[PathMem][];
        private readonly int[] _sequence = new int[PathMem];
        private readonly int[,] _mettab = new int[2, 256];
        private uint _ptr; private readonly int _traceback;

        public MfskViterbi(int traceback = 45)
        {
            _traceback = traceback;
            for (var i = 0; i < PathMem; i++) { _metrics[i] = new int[States]; _history[i] = new int[States]; }
            for (var i = 0; i < _output.Length; i++) _output[i] = Parity(Poly1 & i) | (Parity(Poly2 & i) << 1);
            for (var i = 0; i < 256; i++) { _mettab[0, i] = 128 - i; _mettab[1, i] = i - 128; }
        }

        internal static int Parity(int x) => System.Numerics.BitOperations.PopCount((uint)x) & 1;

        /// <summary>Feeds two soft symbols (0..255, 128 = unknown); returns the decoded bit and the path metric gain.</summary>
        public int Decode(byte s0, byte s1, out int metric)
        {
            var cur = (int)_ptr; var prev = (cur + PathMem - 1) % PathMem;
            var met0 = _mettab[0, s1] + _mettab[0, s0]; var met1 = _mettab[0, s1] + _mettab[1, s0];
            var met2 = _mettab[1, s1] + _mettab[0, s0]; var met3 = _mettab[1, s1] + _mettab[1, s0];
            Span<int> met = stackalloc int[4] { met0, met1, met2, met3 };
            for (var n = 0; n < States; n++)
            {
                int s0n = n, s1n = n + States, p0 = s0n >> 1, p1 = s1n >> 1;
                var m0 = _metrics[prev][p0] + met[_output[s0n]]; var m1 = _metrics[prev][p1] + met[_output[s1n]];
                if (m0 > m1) { _metrics[cur][n] = m0; _history[cur][n] = p0; } else { _metrics[cur][n] = m1; _history[cur][n] = p1; }
            }
            _ptr = (uint)((cur + 1) % PathMem);
            if (_metrics[cur][0] > (1 << 28)) for (var i = 0; i < PathMem; i++) for (var j = 0; j < States; j++) _metrics[i][j] -= 1 << 27;
            if (_metrics[cur][0] < -(1 << 28)) for (var i = 0; i < PathMem; i++) for (var j = 0; j < States; j++) _metrics[i][j] += 1 << 27;
            return Traceback(out metric);
        }

        private int Traceback(out int metric)
        {
            var p = (int)((_ptr + PathMem - 1) % PathMem); var best = int.MinValue; var beststate = 0;
            for (var i = 0; i < States; i++) if (_metrics[p][i] > best) { best = _metrics[p][i]; beststate = i; }
            _sequence[p] = beststate;
            for (var i = 0; i < _traceback; i++) { var prev = (p + PathMem - 1) % PathMem; _sequence[prev] = _history[p][_sequence[p]]; p = prev; }
            var start = _metrics[p][_sequence[p]];
            var c = _sequence[p] & 1; p = (p + 1) % PathMem;                 // chunk of one bit: the low bit of the state is the earlier input bit
            metric = _metrics[p][_sequence[p]] - start;
            return c;
        }
    }

    /// <summary>The diagonal interleaver of MFSK: a stack of <c>depth</c> square (size x size) shift tables (fldigi, GPL-3).</summary>
    internal sealed class MfskInterleaver
    {
        private readonly int _size, _depth; private readonly bool _reverse; private readonly byte[] _table;

        public MfskInterleaver(int size, int depth, bool reverse)
        {
            _size = size; _depth = depth; _reverse = reverse; _table = new byte[size * size * depth];
            if (reverse) Array.Fill(_table, (byte)128);
        }

        private int Idx(int k, int i, int j) => _size * _size * k + _size * i + j;

        public void Symbols(byte[] psyms)
        {
            for (var k = 0; k < _depth; k++)
            {
                for (var i = 0; i < _size; i++) for (var j = 0; j < _size - 1; j++) _table[Idx(k, i, j)] = _table[Idx(k, i, j + 1)];
                for (var i = 0; i < _size; i++) _table[Idx(k, i, _size - 1)] = psyms[i];
                for (var i = 0; i < _size; i++) psyms[i] = _reverse ? _table[Idx(k, i, i)] : _table[Idx(k, i, _size - i - 1)];
            }
        }

        public uint Bits(uint bits)
        {
            var syms = new byte[_size];
            for (var i = 0; i < _size; i++) syms[i] = (byte)((bits >> (_size - i - 1)) & 1);
            Symbols(syms);
            uint o = 0; for (var i = 0; i < _size; i++) o = (o << 1) | syms[i];
            return o;
        }
    }

    /// <summary>MFSK transmitter (for tests and for the self-check of the decoder): text -> audio at the modem's own sample rate.</summary>
    public static class MfskEncoder
    {
        private static int GrayDecodeNamed(int d) => d ^ (d >> 1);                       // what fldigi calls graydecode: binary to Gray
        private static int InverseGray(int d) { var b = d; for (var s = 1; s < 8; s++) b ^= d >> s; return b; }

        /// <summary>Audio of a transmission of <paramref name="text"/> (preamble, CR STX CR, the text, CR EOT CR, flush) centred on <paramref name="centreHz"/>.</summary>
        public static float[] Generate(MfskParams p, string text, double centreHz, bool reverse = false)
        {
            var samples = new List<float>(); double phase = 0; uint shreg = 0; var bitstate = 0; uint enc = 0;
            var inlv = new MfskInterleaver(p.SymBits, p.Depth, false);
            int Encode(int bit) { enc = (enc << 1) | (uint)(bit & 1); var reg = (int)(enc & 0x7F); return MfskViterbi.Parity(0x6d & reg) | (MfskViterbi.Parity(0x4f & reg) << 1); }
            void SendSymbol(int sym)
            {
                sym = InverseGray(sym & (p.NumTones - 1)); if (reverse) sym = p.NumTones - 1 - sym;
                var f = centreHz - p.Bandwidth / 2 + sym * p.ToneSpacing; var inc = 2 * Math.PI * f / p.SampleRate;
                for (var i = 0; i < p.SymLen; i++) { samples.Add((float)Math.Cos(phase)); phase -= inc; if (phase < 0) phase += 2 * Math.PI; }
            }
            void SendBit(int bit, bool send = true)
            {
                var data = Encode(bit);
                for (var i = 0; i < 2; i++)
                {
                    shreg = (shreg << 1) | (uint)((data >> i) & 1); bitstate++;
                    if (bitstate == p.SymBits) { shreg = inlv.Bits(shreg); if (send) SendSymbol((int)shreg); bitstate = 0; shreg = 0; }
                }
            }
            void SendChar(int c) { foreach (var ch in MfskVaricodeTable.Codes[c & 0xFF]) SendBit(ch - '0'); }
            for (var k = 0; k < p.Preamble; k++) SendBit(0, false);          // clearbits: runs the encoder and the interleaver without sending
            for (var i = 0; i < p.Preamble / 3; i++) SendBit(0);
            SendChar('\r'); SendChar(2); SendChar('\r');
            foreach (var c in text) SendChar(c == '\n' ? '\r' : c);
            SendChar('\r'); SendChar(4); SendChar('\r');
            SendBit(1); for (var i = 0; i < p.Preamble; i++) SendBit(0);     // flushtx
            return samples.ToArray();
        }
    }
}
