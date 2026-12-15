using System;

namespace SDRCrew.Web.Services.Msk144
{
    /// <summary>
    /// The channel code of MSK144: 77 message bits + 13 bit CRC = 90 bits, a (128,90) LDPC code. Bit arrays are one byte per bit. Decoding is plain log-domain belief propagation
    /// (sum-product) on the check graph in <see cref="Msk144Tables"/>.
    /// </summary>
    public static class Msk144Codec
    {
        public const int N = 128, K = 90, M = 38;
        private static byte[][]? _gen;

        /// <summary>CRC-13 (polynomial 0x15D7, start 0) over the 77 message bits followed by 19 zero bits (12 bytes).</summary>
        public static int Crc13(byte[] bits77)
        {
            int rem = 0;
            for (var i = 0; i < 96; i++)
            {
                var bit = i < 77 ? bits77[i] & 1 : 0;
                var top = (rem >> 12) & 1;
                rem = ((rem << 1) | bit) & 0x1FFF;
                if (top != 0) rem ^= 0x15D7;
            }
            return rem;
        }

        private static byte[][] Gen()
        {
            if (_gen != null) return _gen;
            var g = new byte[M][];
            for (var i = 0; i < M; i++)
            {
                g[i] = new byte[K]; var s = Msk144Tables.Generator[i];
                for (var j = 0; j < 23; j++)
                {
                    var v = Convert.ToInt32(s[j].ToString(), 16); var n = j == 22 ? 2 : 4;
                    for (var b = 0; b < n; b++) if (((v >> (3 - b)) & 1) != 0) g[i][j * 4 + b] = 1;
                }
            }
            return _gen = g;
        }

        /// <summary>77 message bits -> 128 code bits (the 90 bits message+CRC, then 38 parity bits).</summary>
        public static byte[] Encode(byte[] bits77)
        {
            var msg = new byte[K]; Array.Copy(bits77, msg, 77);
            var crc = Crc13(bits77); for (var i = 0; i < 13; i++) msg[77 + i] = (byte)((crc >> (12 - i)) & 1);
            var cw = new byte[N]; Array.Copy(msg, cw, K); var g = Gen();
            for (var r = 0; r < M; r++) { var sum = 0; for (var j = 0; j < K; j++) sum += msg[j] & g[r][j]; cw[K + r] = (byte)(sum & 1); }
            return cw;
        }

        /// <summary>True if the 90 decoded bits carry a valid CRC-13 over their first 77.</summary>
        public static bool CrcOk(byte[] bits90)
        {
            var crc = Crc13(bits90); var rx = 0; for (var i = 0; i < 13; i++) rx = (rx << 1) | (bits90[77 + i] & 1);
            return crc == rx;
        }

        /// <summary>
        /// Belief propagation on the log likelihood ratios <paramref name="llr"/> (positive = bit 1). Returns the number of bits whose hard decision was changed by the decoder (-1 when no codeword
        /// with a valid CRC was found) and the 77 message bits.
        /// </summary>
        public static int Decode(float[] llr, int maxIterations, out byte[] message77)
        {
            message77 = new byte[77];
            var mn = Msk144Tables.Mn; var nm = Msk144Tables.Nm; var nrw = Msk144Tables.Nrw;
            var tov = new double[3 * N]; var toc = new double[11 * M]; var tanh = new double[11 * M]; var zn = new double[N]; var cw = new byte[N];
            for (var j = 0; j < M; j++) for (var i = 0; i < nrw[j]; i++) toc[11 * j + i] = llr[nm[11 * j + i] - 1];
            int ncnt = 0, nclast = 0;
            for (var iter = 0; iter <= maxIterations; iter++)
            {
                for (var i = 0; i < N; i++) zn[i] = llr[i] + tov[3 * i] + tov[3 * i + 1] + tov[3 * i + 2];
                for (var i = 0; i < N; i++) cw[i] = (byte)(zn[i] > 0 ? 1 : 0);
                var ncheck = 0;
                for (var i = 0; i < M; i++)
                {
                    var s = 0; for (var k = 0; k < nrw[i]; k++) s += cw[nm[11 * i + k] - 1];
                    if ((s & 1) != 0) ncheck++;
                }
                if (ncheck == 0)
                {
                    var dec = new byte[K]; Array.Copy(cw, dec, K);
                    if (CrcOk(dec))
                    {
                        Array.Copy(dec, message77, 77);
                        var bad = 0; for (var i = 0; i < N; i++) if ((cw[i] == 1 ? 1.0 : -1.0) * llr[i] < 0) bad++;
                        return bad;
                    }
                }
                if (iter > 0)
                {
                    var nd = ncheck - nclast;
                    if (nd < 0) ncnt = 0; else ncnt++;
                    if (ncnt >= 3 && iter >= 5 && ncheck > 10) return -1;
                }
                nclast = ncheck;
                // bits -> checks (what the check itself sent is taken out)
                for (var j = 0; j < M; j++)
                    for (var i = 0; i < nrw[j]; i++)
                    {
                        var ibj = nm[11 * j + i] - 1; var v = zn[ibj];
                        for (var kk = 0; kk < 3; kk++) if (mn[3 * ibj + kk] - 1 == j) v -= tov[3 * ibj + kk];
                        toc[11 * j + i] = v;
                    }
                for (var i = 0; i < M; i++) for (var k = 0; k < 11; k++) tanh[11 * i + k] = Math.Tanh(-toc[11 * i + k] / 2);
                // checks -> bits
                for (var j = 0; j < N; j++)
                    for (var i = 0; i < 3; i++)
                    {
                        var ichk = mn[3 * j + i] - 1; var p = 1.0;
                        for (var k = 0; k < nrw[ichk]; k++) if (nm[11 * ichk + k] - 1 != j) p *= tanh[11 * ichk + k];
                        p = Math.Clamp(-p, -0.9999999, 0.9999999);
                        tov[3 * j + i] = 2 * Atanh(p);
                    }
            }
            return -1;
        }

        private static double Atanh(double x) => 0.5 * Math.Log((1 + x) / (1 - x));
    }
}
