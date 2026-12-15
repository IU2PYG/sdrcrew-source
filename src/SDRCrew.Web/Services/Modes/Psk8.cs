using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// The 8PSK and OFDM modes of fldigi (psk.cxx, GPL-3): differential 8-phase (or, for OFDM 500F, 4-phase) keying at 16 kHz with 13 to 256 samples per symbol, MFSK varicode, and either no
    /// error correction or a rate 1/2 convolutional code (K=7, 11, 13, 15 or 16) with a 2 x 2 x depth interleaver, punctured to 2/3 in the fast modes. The OFDM modes send the same on
    /// several carriers spaced two baud rates apart, one symbol each in turn.
    /// </summary>
    internal sealed record Psk8Params(string Id, string Name, int Modem, int SymLen, bool Fec, int K, int Poly1, int Poly2, int Depth, bool Puncture, int Flush, int DcdBits,
        int Carriers = 1, bool Xpsk = false, double Separation = 2.0)
    {
        public const int Rate = 16000;
        /// <summary>fldigi tunes OFDM 2000(F) to 1325 Hz and the other modes listen where the user clicks (1500 Hz here; OFDM 500F/750F are set to 1500). OFDM 3500 (2250 Hz, carriers up to 3750 Hz) is not offered: it needs more than the 8 kHz audio of the receiver and fldigi itself does not read its own transmitter.</summary>
        public int Center => Id is "ofdm2000f" or "ofdm2000" ? 1325 : 1500;
        public double Baud => (double)Rate / SymLen;
        public double Bandwidth => Baud * (1 + Separation * (Carriers - 1)) * 1.2;
        /// <summary>The Viterbi traceback fldigi sets for each code (psk.cxx): longer for the punctured ones.</summary>
        public int Traceback => K switch { 13 => K * (Puncture ? 16 : 10), 15 => K * 10, 11 => K * 14, _ => K * 12 };

        private static readonly int K13a = Convert.ToInt32("016461", 8), K13b = Convert.ToInt32("012767", 8);
        private static readonly int K16a = Convert.ToInt32("0152711", 8), K16b = Convert.ToInt32("0126723", 8);
        private static readonly int K15a = Convert.ToInt32("044735", 8), K15b = Convert.ToInt32("063057", 8);
        private static readonly int K11a = Convert.ToInt32("03073", 8), K11b = Convert.ToInt32("02365", 8);

        public static readonly Psk8Params[] All =
        {
            new("8psk125",   "8PSK125",   77, 128, false, 0, 0, 0, 0, false, 0, 128),
            new("8psk125fl", "8PSK125FL", 78, 128, true, 13, K13a, K13b, 384, false, 55, 128),
            new("8psk125f",  "8PSK125F",  79, 128, true, 16, K16a, K16b, 384, false, 55, 128),
            new("8psk250",   "8PSK250",   80, 64, false, 0, 0, 0, 0, false, 0, 256),
            new("8psk250fl", "8PSK250FL", 81, 64, true, 13, K13a, K13b, 512, false, 65, 256),
            new("8psk250f",  "8PSK250F",  82, 64, true, 16, K16a, K16b, 512, false, 65, 256),
            new("8psk500",   "8PSK500",   83, 32, false, 0, 0, 0, 0, false, 0, 512),
            new("8psk500f",  "8PSK500F",  84, 32, true, 13, K13a, K13b, 640, true, 80, 512),
            new("8psk1000",  "8PSK1000",  85, 16, false, 0, 0, 0, 0, false, 0, 1024),
            new("8psk1000f", "8PSK1000F", 86, 16, true, 7, 0x6d, 0x4f, 512, true, 120, 1024),
            new("8psk1200f", "8PSK1200F", 87, 13, true, 7, 0x6d, 0x4f, 512, true, 175, 2048),
            // OFDM
            new("ofdm500f",  "OFDM 500F",  88, 256, true, 15, K15a, K15b, 2000, false, 200, 192, Carriers: 4, Xpsk: true),
            new("ofdm750f",  "OFDM 750F",  89, 128, true, 13, K13a, K13b, 3600, false, 360, 384, Carriers: 3),
            new("ofdm2000f", "OFDM 2000F", 90, 128, true, 11, K11a, K11b, 4800, true, 480, 1536, Carriers: 8),
            new("ofdm2000",  "OFDM 2000",  91, 64, false, 0, 0, 0, 0, false, 0, 1536, Carriers: 4),
        };

        public static Psk8Params? Find(string id) => All.FirstOrDefault(m => m.Id == id);

        /// <summary>fldigi's Gray-mapped 8PSK constellation (graymapped_8psk_pos): the phase step for each three-bit symbol.</summary>
        public static readonly (double Re, double Im)[] GrayPos =
        {
            (1.0, 0.0), (0.7071, 0.7071), (-0.7071, 0.7071), (0.0, 1.0), (0.7071, -0.7071), (0.0, -1.0), (-1.0, 0.0), (-0.7071, -0.7071),
        };

        /// <summary>fldigi's soft bits for each of the eight received phase positions, with their a-priori probabilities applied (graymapped_8psk_softbits); read from index 2 down to 0.</summary>
        public static readonly byte[][] GraySoft =
        {
            new byte[] { 25, 0, 25 }, new byte[] { 0, 25, 230 }, new byte[] { 0, 230, 230 }, new byte[] { 25, 255, 25 },
            new byte[] { 230, 255, 25 }, new byte[] { 255, 230, 230 }, new byte[] { 255, 25, 230 }, new byte[] { 230, 0, 25 },
        };

        /// <summary>The 4PSK ("xPSK") Gray-mapped constellation of OFDM 500F (graymapped_xpsk_pos) and its soft bits (graymapped_xpsk_softbits), read from index 1 down to 0.</summary>
        public static readonly (double Re, double Im)[] XpskPos = { (0.7071, 0.7071), (-0.7071, 0.7071), (0.7071, -0.7071), (-0.7071, -0.7071) };
        public static readonly byte[][] XpskSoft = { new byte[] { 0, 0 }, new byte[] { 0, 255 }, new byte[] { 255, 255 }, new byte[] { 255, 0 } };
    }

    /// <summary>The transmitter of the 8PSK and OFDM modes as fldigi builds it, to test the receivers (and to check them against fldigi's own decoder).</summary>
    internal static class Psk8Tx
    {
        /// <summary>16 kHz audio (16 bit, mono) of <paramref name="text"/> in the given mode, centred on <paramref name="carrierHz"/>. <paramref name="idleChars"/>: NUL characters sent before the
        /// text by the OFDM FEC modes (fldigi sends 5; a receiver that needs a second to find the signal needs more).</summary>
        public static short[] Generate(Psk8Params p, string text, double carrierHz, int tailChars = -1, int idleChars = 5, double? pilotDb = null, int leadSymbols = 0) => Generate(p, text, carrierHz, out _, tailChars, idleChars, pilotDb, leadSymbols);

        /// <summary>The same, also returning the symbol sequence that was sent (value and whether it uses the plain constellation).</summary>
        public static short[] Generate(Psk8Params p, string text, double carrierHz, out List<(int Sym, bool Plain)> sent, int tailChars = -1, int idleChars = 5, double? pilotDb = null, int leadSymbols = 0)
        {
            var syms = new List<(int Sym, bool Plain)>();   // Plain: the unmapped 16-position constellation (non-FEC data, preamble, postamble); otherwise the Gray-mapped one
            var enc = p.Fec ? new FecEncoder(p.K, p.Poly1, p.Poly2) : null; var inl = p.Fec ? new FecInterleave(2, p.Depth, true) : null;
            int bitcount = 0; uint xs = 0;      // the FEC packer (tx_xpsk) and the plain packer (tx_bit) each keep their own state in fldigi; here only one is ever in use per mode

            void Bit(int bit)
            {
                if (!p.Fec)
                {
                    xs |= (uint)bit << bitcount++;
                    if (bitcount == 3) { syms.Add(((int)xs, true)); xs = 0; bitcount = 0; }
                    return;
                }
                if (p.Xpsk) { syms.Add(((int)(inl!.Bits((uint)enc!.Encode(bit)) & 3), false)); return; }       // two bits per symbol, one symbol for every bit in
                if (p.Puncture && (bitcount & 1) != 0) bitcount = 0;
                var fec = inl!.Bits((uint)enc!.Encode(bit));
                if (p.Puncture)
                {
                    if (bitcount == 0) { xs = fec; bitcount = 2; return; }
                    if (bitcount == 2) { xs |= (fec & 1) << 2; syms.Add(((int)(xs & 7), false)); xs = 0; bitcount = 0; return; }
                }
                else
                {
                    if (bitcount == 0) { xs = fec; bitcount = 2; return; }
                    if (bitcount == 1) { xs |= (fec & 1) << 1; xs |= (fec & 2) << 1; syms.Add(((int)xs, false)); xs = 0; bitcount = 0; return; }
                    if (bitcount == 2) { xs |= (fec & 1) << 2; syms.Add(((int)xs, false)); xs = 0; xs |= (fec & 2) >> 1; bitcount = 1; return; }
                }
            }
            void Char(int c) { foreach (var ch in MfskVaricodeTable.Codes[c]) Bit(ch - '0'); }

            for (var i = 0; i < leadSymbols; i++) syms.Add((0, true));      // test aid: shifts the alignment of everything after it
            // preamble (tx_process)
            var pre = p.DcdBits;
            if (p.Carriers > 1 && p.Fec) { for (var i = 0; i < idleChars; i++) Char(0); Char(10); }      // OFDM FEC: no preamble, a header of NULs and a line feed (the frequency is set by the RSID)
            else
            {
                if (!p.Fec) { for (var i = 0; i < pre; i++) syms.Add((0, true)); }
                else
                {
                    for (var i = 0; i < pre / 2; i++) syms.Add((0, true));
                    for (var i = 0; i < pre; i += 2) { Bit(0); Bit(0); }
                }
                Char(0);
            }
            foreach (var ch in text) Char((byte)ch);
            // postamble (tx_flush)
            if (p.Fec) for (var i = 0; i < (tailChars >= 0 ? tailChars : p.Flush); i++) Char(0);
            else
            {
                for (var i = 0; i < 3; i++) Char(0);
                for (var i = 0; i <= 96; i++) syms.Add((4, true));
            }
            var cars = p.Carriers;
            while (syms.Count % cars != 0) syms.Add(p.Fec ? (0, false) : (4, true));      // the last round of carriers is completed

            sent = syms;
            var n = p.SymLen; var shape = new double[n]; for (var i = 0; i < n; i++) shape[i] = 0.5 * Math.Cos(i * Math.PI / n) + 0.5;
            var periods = syms.Count / cars; var o = new double[periods * n];
            var pr = new double[cars]; var pi = new double[cars]; var acc = new double[cars]; var delta = new double[cars];
            for (var c = 0; c < cars; c++) { pr[c] = 1; delta[c] = 2 * Math.PI * (carrierHz + (2 * c - (cars - 1)) * p.Separation * p.Baud / 2) / Psk8Params.Rate; }
            var k = 0; double peak = 0;
            for (var t = 0; t < periods; t++)
            {
                var cr = new double[cars]; var ci = new double[cars];
                for (var c = 0; c < cars; c++)
                {
                    var (sym, plain) = syms[t * cars + c];
                    double sr, si;
                    if (plain) { var ang = Math.PI + ((sym * 2) & 15) * (Math.PI / 8); sr = Math.Cos(ang); si = Math.Sin(ang); }
                    else if (p.Xpsk) { (sr, si) = Psk8Params.XpskPos[sym & 3]; }
                    else { (sr, si) = Psk8Params.GrayPos[sym & 7]; }
                    cr[c] = pr[c] * sr - pi[c] * si; ci[c] = pr[c] * si + pi[c] * sr;     // previous symbol times the step
                }
                var block0 = k;
                for (var i = 0; i < n; i++)
                {
                    var a = shape[i]; var b = 1 - a; double v = 0;
                    for (var c = 0; c < cars; c++)
                    {
                        var iv = a * pr[c] + b * cr[c]; var qv = a * pi[c] + b * ci[c];
                        v += iv * Math.Cos(acc[c]) + qv * Math.Sin(acc[c]);
                        acc[c] += delta[c]; if (acc[c] > 2 * Math.PI) acc[c] -= 2 * Math.PI;
                    }
                    o[k++] = v; peak = Math.Max(peak, Math.Abs(v));
                }
                if (cars > 1)       // fldigi (psk::tx_carriers) scales every symbol period to its own peak
                {
                    double m = 0; for (var i = block0; i < k; i++) m = Math.Max(m, Math.Abs(o[i]));
                    if (m > 0) for (var i = block0; i < k; i++) o[i] /= m;
                    peak = 1;
                }
                for (var c = 0; c < cars; c++) { pr[c] = cr[c]; pi[c] = ci[c]; }
            }
            // the "vestigial" pilot fldigi can add (psk::tx_carriers): a tone one baud rate below the lowest carrier, which its OFDM receiver uses for its AFC
            if (pilotDb is { } pdb)
            {
                var amp = Math.Pow(10, pdb / 20.0) * peak; var dvp = 2 * Math.PI * (carrierHz - (cars - 1) * p.Separation * p.Baud / 2 - p.Baud) / Psk8Params.Rate; double vph = 0;
                for (var i = 0; i < o.Length; i++) { o[i] += amp * Math.Cos(vph); vph += dvp; if (vph > 2 * Math.PI) vph -= 2 * Math.PI; }
                peak *= 1 + Math.Pow(10, pdb / 20.0);
            }
            var scale = cars == 1 ? 0.7 * 32767 : 0.7 * 32767 / Math.Max(peak, 1e-9);
            var r = new short[o.Length]; for (var i = 0; i < r.Length; i++) r[i] = (short)(o[i] * scale);
            return r;
        }
    }
}
