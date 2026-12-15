using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Inmarsat Aero R and T channel bursts at 1200 bit/s (MSK, h = 0.5). Each bit is decided by integrating the energy of the two tones (carrier +- bitrate/4) over exactly one
    /// bit period (orthogonal-tone detector, better than a phase discriminator at low signal to noise ratio); the bit timing is picked per block of 64 bits and the carrier is searched on
    /// a fine grid. After the unique word 0xE15AE893 (either polarity, up to 8 errors) there is no header: the data are a block interleaver (5 columns for the first 64 bits x 64 rows,
    /// then 3 columns per block, row order 27 i mod 64), the convolutional code rate 1/2 K = 7, the 15-bit scrambler and the packet: R = 19 bytes (CRC-16), T = 6-byte header (CRC-16) and
    /// signal units of 12 bytes (CRC-16). In these packets the CRC-16 is sent most significant bit first. Protocol constants from the open decoder JAERO (MIT, Copyright (c) 2015-2019
    /// Jonathan Olds); the receiver here is written independently.
    /// </summary>
    public static class AeroRtBurst
    {
        public sealed record Result(int RPackets, int TPackets, int Units, IReadOnlyList<AeroMessages.Message> Messages, IReadOnlyList<string> Lines);
        private const double Fs = 48000;
        private static byte[]? _scr;
        private static byte[] Scrambler()
        {
            if (_scr != null) return _scr;
            var o = new byte[8000]; var st = new[] { 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1 };
            for (var i = 0; i < o.Length; i++) { var fb = st[0] ^ st[14]; o[i] = (byte)fb; for (var k = 14; k > 0; k--) st[k] = st[k - 1]; st[0] = fb; }
            return _scr = o;
        }

        private static bool CrcOk(byte[] by, int off, int len)
        {
            var c = 0xFFFF;
            for (var k = 0; k < len - 2; k++) { c ^= by[off + k]; for (var q = 0; q < 8; q++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; }
            c ^= 0xFFFF; var rx = by[off + len - 2] | (by[off + len - 1] << 8); var rev = 0;
            for (var q = 0; q < 16; q++) if ((rx >> q & 1) != 0) rev |= 1 << (15 - q);
            return c == rev || c == rx;
        }

        /// <summary>Soft bits (+1 = upper tone) at 1200 bit/s from complex baseband at 48 kHz; fc = carrier (centre between the two tones).</summary>
        public static float[] Soft(float[] iq, double fc, double fb)
        {
            var n = iq.Length / 2; var L = (int)Math.Round(Fs / fb);
            var cp = new double[2 * (n + 1)]; var cn = new double[2 * (n + 1)];
            for (var t = 0; t < 2; t++)
            {
                var f = fc + (t == 0 ? 1 : -1) * fb / 4; var w = -2 * Math.PI * f / Fs; double wr = Math.Cos(w), wi = Math.Sin(w); double zr = 1, zi = 0; var c = t == 0 ? cp : cn;
                for (var i = 0; i < n; i++)
                {
                    double xr = iq[2 * i], xi = iq[2 * i + 1];
                    c[2 * (i + 1)] = c[2 * i] + xr * zr - xi * zi; c[2 * (i + 1) + 1] = c[2 * i + 1] + xr * zi + xi * zr;
                    var nr = zr * wr - zi * wi; zi = zr * wi + zi * wr; zr = nr;
                    if ((i & 4095) == 4095) { var m = Math.Sqrt(zr * zr + zi * zi); zr /= m; zi /= m; }
                }
            }
            double D(int t, out double e)
            {
                double ar = cp[2 * (t + L)] - cp[2 * t], ai = cp[2 * (t + L) + 1] - cp[2 * t + 1], br = cn[2 * (t + L)] - cn[2 * t], bi = cn[2 * (t + L) + 1] - cn[2 * t + 1];
                var ep = ar * ar + ai * ai; var en = br * br + bi * bi; e = ep + en; return ep - en;
            }
            const int Block = 64; var soft = new List<float>(n / L + 64); var m2 = n - L;
            var nb = 0; while ((nb + 1) * Block * L + L < m2) nb++;
            var E = new double[nb, L];
            for (var bl = 0; bl < nb; bl++) for (var o = 0; o < L; o++) { double e = 0; for (var k = 0; k < Block; k++) { D(bl * Block * L + o + k * L, out _); var d = D(bl * Block * L + o + k * L, out _); e += Math.Abs(d); } E[bl, o] = e; }
            double next = 0;
            for (var bl = 0; bl < nb; bl++)
            {
                var bo = 0; double be = -1;
                for (var o = 0; o < L; o++) { double e = 0; for (var q = Math.Max(0, bl - 2); q <= Math.Min(nb - 1, bl + 2); q++) e += E[q, o]; if (e > be) { be = e; bo = o; } }
                var phase = bl * Block * L + bo; var blockEnd = (bl + 1) * Block * L;
                while (next < blockEnd)
                {
                    var j = Math.Round((next - phase) / L); var pos = (int)(phase + j * L); if (pos < 0) pos = 0;
                    if (pos + L >= m2) break;
                    var d = D(pos, out var tot); soft.Add((float)(d / (tot + 1e-12))); next = pos + L;
                }
            }
            return soft.ToArray();
        }

        public static byte[] DecodeBlocks(float[] s, int nBlocks)
        {
            var d = new float[nBlocks * 64]; var kk = 0;
            for (var j = 0; j < 5; j++) for (var i = 0; i < 64; i++) d[kk++] = s[(27 * i % 64) * 5 + j];
            var proc = 5; while (kk < nBlocks * 64) { for (var j = 0; j < 3; j++) for (var i = 0; i < 64; i++) d[kk++] = s[64 * proc + (27 * i % 64) * 3 + j]; proc += 3; }
            var v = new float[d.Length]; for (var k = 0; k + 1 < d.Length; k += 2) { v[k] = d[k]; v[k + 1] = -d[k + 1]; }
            var bits = Ccsds.Conv.Decode(v); var scr = Scrambler(); var by = new byte[bits.Length / 8];
            for (var k = 0; k < by.Length; k++) { var x = 0; for (var q = 0; q < 8; q++) x |= (bits[k * 8 + q] ^ scr[k * 8 + q]) << q; by[k] = (byte)x; }
            return by;
        }

        /// <summary>Decodes complex baseband (interleaved I,Q at 48 kHz) with the carrier near fc (+- range Hz, searched in steps of step Hz).</summary>
        public static Result DecodeBaseband(float[] iq, double fb = 1200, double fc = 0, double range = 120, double step = 5)
        {
            var seen = new HashSet<string>(); var lines = new List<string>(); var msgs = new List<AeroMessages.Message>(); var am = new AeroMessages { OnMessage = msgs.Add };
            int rp = 0, tp = 0, su = 0;
            if (iq.Length / 2 < Fs * 2) return new Result(0, 0, 0, msgs, lines);
            for (var df = -range; df <= range + 1e-9; df += step)
            {
                var s = Soft(iq, fc + df, fb); var lastHit = -100000;
                for (var p = 0; p + 32 + 320 < s.Length; p++)
                {
                    if (p - lastHit < 400) continue;
                    double c = 0; for (var k = 0; k < 32; k++) c += (((AeroP.UniqueWord >> (31 - k)) & 1) != 0 ? 1 : -1) * Math.Sign(s[p + k]);
                    if (Math.Abs(c) < 24) continue; var sg = c > 0 ? 1f : -1f;
                    var after = new float[Math.Min(s.Length - p - 32, 64 * 80)]; for (var k = 0; k < after.Length; k++) after[k] = s[p + 32 + k] * sg;
                    var r = DecodeBlocks(after, 5);
                    if (r.Length >= 19 && CrcOk(r, 0, 19))
                    {
                        lastHit = p; var key = "R" + Convert.ToHexString(r, 0, 19);
                        if (seen.Add(key)) { rp++; lines.Add("R " + Convert.ToHexString(r, 0, 17)); }
                        continue;
                    }
                    var headerSeen = false;
                    for (var nb = 8; nb * 64 <= after.Length && nb <= 77; nb += 3)
                    {
                        var t = DecodeBlocks(after, nb); if (t.Length < 6 || !CrcOk(t, 0, 6)) continue;
                        if (!headerSeen) { headerSeen = true; lastHit = p; if (seen.Add("T" + Convert.ToHexString(t, 0, 6))) tp++; }
                        for (var o = 6; o + 12 <= t.Length; o += 12)
                            if (CrcOk(t, o, 12) && seen.Add("S" + Convert.ToHexString(t, o, 12))) { su++; am.Feed(t.AsSpan(o, 12).ToArray()); lines.Add("T " + Convert.ToHexString(t, 0, 6) + " SU " + Convert.ToHexString(t, o, 12)); }
                    }
                }
            }
            return new Result(rp, tp, su, msgs, lines);
        }
    }
}
