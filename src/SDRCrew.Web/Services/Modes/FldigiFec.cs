using System;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>Convolutional encoder of the fldigi modems (rate 1/2, constraint length K, two generator polynomials): the bit goes in, a two bit symbol (bit 0 = parity of poly1, bit 1 = parity of poly2) comes out.</summary>
    public sealed class FecEncoder
    {
        private readonly int[] _output; private readonly uint _mask; private uint _shreg;
        public FecEncoder(int k, int poly1, int poly2)
        {
            var size = 1 << k; _output = new int[size]; _mask = (uint)(size - 1);
            for (var i = 0; i < size; i++) _output[i] = Parity(poly1 & i) | (Parity(poly2 & i) << 1);
        }
        public void Reset() => _shreg = 0;
        public int Encode(int bit) { _shreg = (_shreg << 1) | (bit != 0 ? 1u : 0u); return _output[_shreg & _mask]; }
        internal static int Parity(int x) { x ^= x >> 16; x ^= x >> 8; x ^= x >> 4; x ^= x >> 2; x ^= x >> 1; return x & 1; }
    }

    /// <summary>
    /// Soft-decision Viterbi decoder used by the PSK, THOR and OFDM modems of fldigi (a C# port of its filters/viterbi.cxx, GPL-3): it takes two 8-bit soft symbols per call and,
    /// every <c>chunk</c> calls, returns <c>chunk</c> decoded bits (first bit in the top position), -1 otherwise.
    /// </summary>
    public sealed class FecViterbi
    {
        private const int PathMem = 256;
        private readonly int _nstates; private readonly int[] _output; private readonly int[][] _metrics = new int[PathMem][], _history = new int[PathMem][];
        private readonly int[] _sequence = new int[PathMem]; private readonly int[][] _mettab = { new int[256], new int[256] };
        private uint _ptr; private int _traceback, _chunk = 8;

        public FecViterbi(int k, int poly1, int poly2)
        {
            _nstates = 1 << (k - 1); var outsize = 1 << k; _output = new int[outsize];
            for (var i = 0; i < PathMem; i++) { _metrics[i] = new int[_nstates]; _history[i] = new int[_nstates]; }
            _traceback = k * 12;
            for (var i = 0; i < outsize; i++) _output[i] = FecEncoder.Parity(poly1 & i) | (FecEncoder.Parity(poly2 & i) << 1);
            for (var i = 0; i < 256; i++) { _mettab[0][i] = 128 - i; _mettab[1][i] = i - 128; }
        }

        public void SetTraceback(int t) { if (t >= 0 && t < PathMem) _traceback = t; }
        public void SetChunkSize(int c) { if (c >= 1 && c <= _traceback) _chunk = c; }

        public void Reset() { for (var i = 0; i < PathMem; i++) { Array.Clear(_metrics[i]); Array.Clear(_history[i]); } _ptr = 0; }

        private int Traceback(out int metric)
        {
            var p = (_ptr + PathMem - 1) % PathMem; var best = int.MinValue; var beststate = 0;
            for (var i = 0; i < _nstates; i++) if (_metrics[p][i] > best) { best = _metrics[p][i]; beststate = i; }
            _sequence[p] = beststate;
            for (var i = 0; i < _traceback; i++) { var prev = (p + PathMem - 1) % PathMem; _sequence[prev] = _history[p][_sequence[p]]; p = prev; }
            metric = _metrics[p][_sequence[p]]; var c = 0;
            for (var i = 0; i < _chunk; i++) { c = (c << 1) | (_sequence[p] & 1); p = (p + 1) % PathMem; }
            metric = _metrics[p][_sequence[p]] - metric;
            return c;
        }

        /// <summary>One step with the two soft symbols (0 = sure zero, 255 = sure one, 128 = unknown).</summary>
        public int Decode(byte sym0, byte sym1, out int metric)
        {
            metric = 0;
            var cur = _ptr; var prevp = (cur + PathMem - 1) % PathMem;
            Span<int> met = stackalloc int[4];
            met[0] = _mettab[0][sym1] + _mettab[0][sym0]; met[1] = _mettab[0][sym1] + _mettab[1][sym0];
            met[2] = _mettab[1][sym1] + _mettab[0][sym0]; met[3] = _mettab[1][sym1] + _mettab[1][sym0];
            for (var n = 0; n < _nstates; n++)
            {
                int s0 = n, s1 = n + _nstates, p0 = s0 >> 1, p1 = s1 >> 1;
                var m0 = _metrics[prevp][p0] + met[_output[s0]]; var m1 = _metrics[prevp][p1] + met[_output[s1]];
                if (m0 > m1) { _metrics[cur][n] = m0; _history[cur][n] = p0; } else { _metrics[cur][n] = m1; _history[cur][n] = p1; }
            }
            _ptr = (_ptr + 1) % PathMem;
            if (_ptr % _chunk == 0) return Traceback(out metric);
            if (_metrics[cur][0] > int.MaxValue / 2) for (var i = 0; i < PathMem; i++) for (var j = 0; j < _nstates; j++) _metrics[i][j] -= int.MaxValue / 2;
            if (_metrics[cur][0] < int.MinValue / 2) for (var i = 0; i < PathMem; i++) for (var j = 0; j < _nstates; j++) _metrics[i][j] += int.MinValue / 2;
            return -1;
        }
    }
}
