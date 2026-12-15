using System;
using System.Collections.Generic;
using System.Linq;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Turns the soft half-symbol stream of <see cref="LrptDemod"/> into CCSDS transfer frames: finds the pairing, rotation and branch order of
    /// the symbols (the carrier loop leaves a fourfold ambiguity, the rails a twofold one), Viterbi-decodes, finds the 0x1ACFFC1D marker,
    /// removes the pseudo-random sequence and corrects the Reed-Solomon code. Frames come out as 892 data bytes (the 6-byte header and what follows).
    /// </summary>
    public sealed class LrptFrameSync
    {
        public bool Differential = true;
        private static void Diff(byte[] b) { for (var i = b.Length - 1; i > 0; i--) b[i] ^= b[i - 1]; }
        private const int FramePairs = 8192;              // one frame is 8192 bits = 8192 symbol pairs after the rate 1/2 code
        private const int RunIn = 64;                     // pairs kept in front of a frame so the Viterbi decoder has settled at the marker
        private const int FramesPerWindow = 2;
        private readonly Ccsds.ReedSolomon _rs = new();
        private readonly List<float> _buf = new();        // soft values, two per pair
        private int _transform = -1;                      // 0..7 once locked
        private bool _invert, _dualBasis = true, _basisKnown;
        private int _misses;
        public int FramesGood, FramesBad, Resyncs, TotalFrames;
        public int Transform => _transform;
        public bool DualBasis => _dualBasis;
        public Action<byte[]>? OnFrame;
        public Action<string>? Log;

        private static float[] Map(IReadOnlyList<float> raw, int start, int pairs, int transform)
        {
            var o = new float[pairs * 2];
            for (var k = 0; k < pairs; k++)
            {
                var i = start + 2 * k;
                float a = raw[i], b = raw[i + 1], x, y;
                switch (transform)
                {
                    case 0: x = a; y = b; break;
                    case 1: x = -b; y = a; break;
                    case 2: x = -a; y = -b; break;
                    case 3: x = b; y = -a; break;
                    case 4: x = b; y = a; break;
                    case 5: x = -a; y = b; break;
                    case 6: x = -b; y = -a; break;
                    default: x = a; y = -b; break;
                }
                o[2 * k] = x; o[2 * k + 1] = y;
            }
            return o;
        }
        private static int AsmHits(byte[] bits, int from, int to, out int bestPos, out bool inverted)
        {
            var hits = 0; bestPos = -1; inverted = false; var bestDist = 99;
            for (var p = from; p + 32 <= to; p++)
            {
                uint w = 0; for (var k = 0; k < 32; k++) w = (w << 1) | bits[p + k];
                var d = Ccsds.AsmDistance(w); var di = 32 - d; var dd = Math.Min(d, di);
                if (dd <= 3) { hits++; if (dd < bestDist) { bestDist = dd; bestPos = p; inverted = di < d; } }
            }
            return hits;
        }

        public int Slips;
        private byte[] Decode(int pairs, int t)
        {
            var bits = Ccsds.Conv.Decode(Map(_buf, 0, pairs, t)); if (Differential) Diff(bits); else if (_invert) for (var i = 0; i < bits.Length; i++) bits[i] ^= 1;
            return bits;
        }
        private bool MarkerOk(byte[] bits, int p)
        {
            uint w = 0; for (var k = 0; k < 32; k++) w = (w << 1) | bits[p + k];
            var d = Ccsds.AsmDistance(w); return d <= 6 || d >= 26;
        }

        public void Push(List<float> rails)
        {
            _buf.AddRange(rails); rails.Clear();
            while (true)
            {
                if (_transform < 0) { if (!Acquire()) break; }
                else if (!Track()) break;
            }
        }

        private bool Acquire()
        {
            const int win = FramePairs * 3 + 200;
            if (_buf.Count < win * 2 + 4) return false;
            int bestT = -1, bestHits = 0, bestPos = 0, bestOff = 0; var bestInv = false;
            for (var off = 0; off < 2; off++)
                for (var t = 0; t < 8; t++)
                {
                    var bits = Ccsds.Conv.Decode(Map(_buf, off, win - 1, t)); if (Differential) Diff(bits); 
                    var h = AsmHits(bits, RunIn, bits.Length - 40, out var pos, out var inv);
                    if (h > bestHits) { bestHits = h; bestT = t; bestPos = pos; bestInv = inv; bestOff = off; }
                }
            if (bestHits >= 2)
            {
                _transform = bestT; _invert = bestInv; _misses = 0; Resyncs++;
                Log?.Invoke($"agganciato: offset {bestOff}, trasformazione {bestT}, marcatori {bestHits}, invertito {bestInv}");
                _buf.RemoveRange(0, bestOff + 2 * (bestPos - RunIn));     // the frame now starts at pair RunIn
                return true;
            }
            _buf.RemoveRange(0, FramePairs * 2);                          // slide one frame and look again
            return true;
        }

        private bool Track()
        {
            var pairs = FramesPerWindow * FramePairs + RunIn + 100;
            if (_buf.Count < pairs * 2 + 4) return false;
            var bits = Decode(pairs, _transform);
            if (!MarkerOk(bits, RunIn))
            {
                // a 90 degree slip of the carrier loop only changes the rotation: try the neighbours before giving up
                for (var k = 1; k < 4; k++)
                {
                    var t2 = (_transform & 4) | (((_transform & 3) + k) & 3);
                    var b2 = Decode(pairs, t2);
                    if (MarkerOk(b2, RunIn)) { _transform = t2; bits = b2; Slips++; Log?.Invoke($"salto di fase: trasformazione {t2}"); break; }
                }
            }
            for (var f = 0; f < FramesPerWindow; f++)
            {
                var p = RunIn + f * FramePairs;
                uint w = 0; for (var k = 0; k < 32; k++) w = (w << 1) | bits[p + k];
                TotalFrames++;
                if (Ccsds.AsmDistance(w) > 6)
                {
                    FramesBad++; _misses++;
                    if (_misses >= 3)
                    {
                        Log?.Invoke("marcatore perso: riaggancio");
                        _transform = -1; _buf.RemoveRange(0, (f + 1) * FramePairs * 2); return true;
                    }
                    continue;
                }
                var body = new byte[1020];
                for (var i = 0; i < 1020; i++) { byte x = 0; for (var k = 0; k < 8; k++) x = (byte)((x << 1) | bits[p + 32 + i * 8 + k]); body[i] = x; }
                Ccsds.Randomize(body);
                var copy = (byte[])body.Clone();
                var good = _rs.DecodeInterleaved(body, 4, _dualBasis, out _);
                if (!_basisKnown && good < 4)
                {
                    var alt = (byte[])copy.Clone(); var g2 = _rs.DecodeInterleaved(alt, 4, !_dualBasis, out _);
                    if (g2 > good) { _dualBasis = !_dualBasis; body = alt; good = g2; }
                }
                if (good == 4)
                {
                    if (!_basisKnown) { _basisKnown = true; Log?.Invoke($"base RS: {(_dualBasis ? "duale" : "convenzionale")}"); }
                    FramesGood++; _misses = 0; var outp = new byte[892]; Array.Copy(body, outp, 892); OnFrame?.Invoke(outp);
                }
                else { FramesBad++; _misses++; }
            }
            _buf.RemoveRange(0, FramesPerWindow * FramePairs * 2);
            return true;
        }
    }
}
