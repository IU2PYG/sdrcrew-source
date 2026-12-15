using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SDRCrew.Web.Services.Ftx;

namespace SDRCrew.Web.Services.Msk144
{
    public sealed record Msk144Decode(string Text, double FrequencyHz, double TimeSeconds, int SnrDb, int FramesAveraged);

    /// <summary>
    /// MSK144 (meteor scatter, 2000 baud MSK, 72 ms frames of 144 bits = 8 sync + 48 data + 8 sync + 80 data) from 12 kHz audio. Works as the published description of the mode does: the audio is cut into
    /// 0.6 s blocks every 0.3 s, turned into an analytic signal, and (1) a short ping detector looks for the two tones of the squared signal at twice the MSK tone spacing and tries the frames around every
    /// peak, alone and averaged over 2 and 3 frames, then (2) the block is searched for the sync words with averages over 4 to 7 frames. Every candidate frame is matched-filtered, the sync words are
    /// compared, and the soft bits go to the LDPC(128,90) decoder; the CRC-13 decides.
    /// </summary>
    public sealed class Msk144Decoder
    {
        private const int Nspm = 864, Nz = 7168, Nfft1 = 8192, SampleRate = 12000;
        private static readonly double[] Pp = MakePp();
        private static readonly Complex[] Cb = MakeCb();
        private static readonly double[] CbR = Cb.Select(z => z.Real).ToArray(), CbI = Cb.Select(z => z.Imaginary).ToArray();
        private static readonly double[] S8 = { -1, 1, 1, 1, -1, -1, 1, -1 };
        private static readonly int[][] AvPatterns =
        {
            new[] { 1, 1, 1, 1, 0, 0, 0, 0 }, new[] { 0, 0, 1, 1, 1, 1, 0, 0 }, new[] { 1, 1, 1, 1, 1, 0, 0, 0 }, new[] { 1, 1, 1, 1, 1, 1, 1, 0 },
        };
        private static readonly double[] Xmc = { 2.0, 4.5, 2.5, 3.5 };
        private static readonly int[][] SpdPatterns =
        {
            new[] { 0, 1, 0 }, new[] { 1, 0, 0 }, new[] { 0, 0, 1 }, new[] { 1, 1, 0 }, new[] { 0, 1, 1 }, new[] { 1, 1, 1 },
        };

        public double CenterHz { get; set; } = 1500;
        public int ToleranceHz { get; set; } = 100;
        /// <summary>1 = short ping decoder only, 2 = plus 4 and 5 frame averages, 3 = plus 7 frame averages too.</summary>
        public int Depth { get; set; } = 3;
        public Action<string>? Trace { get; set; }

        private readonly FtxCallsignHash _hash = new();
        private readonly MixedFft _fft8192 = new(Nfft1), _fft864 = new(Nspm);
        private readonly double[] _h = MakeFilter();
        private double _pnoise = -1;
        private string _lastText = ""; private int _lastSnr = -99;

        private static double[] MakePp() { var p = new double[12]; for (var i = 0; i < 12; i++) p[i] = Math.Sin(i * Math.PI / 12); return p; }

        private static Complex[] MakeCb()
        {
            var q = new double[42]; var ii = new double[42];
            for (var i = 0; i < 6; i++) q[i] = Pp[6 + i] * -1;                       // s8(1) = -1
            for (var i = 0; i < 12; i++) { q[6 + i] = Pp[i] * 1; q[18 + i] = Pp[i] * -1; q[30 + i] = Pp[i] * 1; }
            for (var i = 0; i < 12; i++) { ii[i] = Pp[i] * 1; ii[12 + i] = Pp[i] * 1; ii[24 + i] = Pp[i] * -1; }
            for (var i = 0; i < 6; i++) ii[36 + i] = Pp[i] * -1;
            var c = new Complex[42]; for (var i = 0; i < 42; i++) c[i] = new Complex(ii[i], q[i]); return c;
        }

        private static double[] MakeFilter()
        {
            var nh = Nfft1 / 2; var h = new double[nh + 1]; var df = (double)SampleRate / Nfft1; const double t = 1.0 / 2000, beta = 0.1;
            for (var i = 0; i <= nh; i++)
            {
                var f = Math.Abs(i * df - 1500); h[i] = 1;
                if (f > (1 - beta) / (2 * t) && f <= (1 + beta) / (2 * t)) h[i] *= 0.5 * (1 + Math.Cos(Math.PI * t / beta * (f - (1 - beta) / (2 * t))));
                else if (f > (1 + beta) / (2 * t)) h[i] = 0;
            }
            return h;
        }

        /// <summary>Decodes a whole receive period (12 kHz mono, normally 15 s).</summary>
        public List<Msk144Decode> Decode(float[] x)
        {
            var res = new List<Msk144Decode>(); _pnoise = -1; _lastText = ""; _lastSnr = -99;
            for (var pos = 0; pos + Nz <= x.Length; pos += Nz / 2)
            {
                var d = new float[Nz]; Array.Copy(x, pos, d, 0, Nz);
                var r = Block(d, (pos + 1) / (double)SampleRate);
                if (r != null) res.Add(r);
            }
            return res;
        }

        private Complex[] Analytic(double[] d)
        {
            var c = new Complex[Nfft1]; var fac = 2.0 / Nfft1;
            for (var i = 0; i < Nz; i++) c[i] = fac * d[i];
            var f = new Complex[Nfft1]; _fft8192.Forward(c, f);
            var nh = Nfft1 / 2;
            for (var i = 0; i <= nh; i++) f[i] *= _h[i];
            f[0] *= 0.5; for (var i = nh + 1; i < Nfft1; i++) f[i] = 0;
            for (var i = 0; i < Nfft1; i++) f[i] = Complex.Conjugate(f[i]);
            var o = new Complex[Nfft1]; _fft8192.Forward(f, o);
            for (var i = 0; i < Nfft1; i++) o[i] = Complex.Conjugate(o[i]);
            return o;
        }

        private Msk144Decode? Block(float[] id2, double tsec)
        {
            var d = new double[Nz]; double s2 = 0; for (var i = 0; i < Nz; i++) { d[i] = id2[i] * 32768.0; s2 += d[i] * d[i]; }
            var rms = Math.Sqrt(s2 / Nz); if (rms < 1.0) return null;
            for (var i = 0; i < Nz; i++) d[i] /= rms;
            var cdat = Analytic(d);
            var pow = new double[8]; double pmax = -99;
            for (var i = 0; i < 8; i++) { double p = 0; for (var k = i * Nspm; k < (i + 1) * Nspm; k++) p += cdat[k].Real * cdat[k].Real + cdat[k].Imaginary * cdat[k].Imaginary; pow[i] = p * rms * rms; pmax = Math.Max(pmax, pow[i]); }
            var pavg = 0.0; for (var i = 0; i < 8; i++) pavg += pow[i]; pavg /= 8;

            string? msg = null; double fest = CenterHz, tdec = 0; int navg = 0;
            var big = new Complex[8 * Nspm]; Array.Copy(cdat, big, big.Length);
            msg = ShortPing(big, out fest, out tdec, out navg);
            if (msg != null) tdec += tsec;
            else
            {
                var npat = Depth <= 1 ? 0 : Depth == 2 ? 2 : 4;
                for (var iavg = 0; iavg < npat && msg == null; iavg++)
                {
                    var mask = AvPatterns[iavg]; navg = 0; foreach (var m in mask) navg += m;
                    var deltaf = 10.0 / navg; var npk = new int[2]; var c = new Complex[Nspm];
                    if (!Sync(big, 8, ToleranceHz, deltaf, mask, 2, CenterHz, out fest, npk, out _, c, 1.3)) continue;
                    for (var ipk = 0; ipk < 2 && msg == null; ipk++)
                        for (var isl = 0; isl < 3 && msg == null; isl++)
                        {
                            var ic0 = npk[ipk]; if (isl == 1) ic0 = Math.Max(1, ic0 - 1); if (isl == 2) ic0 = Math.Min(Nspm, ic0 + 1);
                            var ct = Shift(c, ic0 - 1);
                            msg = DecodeFrame(ct);
                            if (msg != null) tdec = tsec + Xmc[iavg] * Nspm / (double)SampleRate;
                        }
                }
            }
            if (msg == null)
            {
                if (_pnoise < 0) _pnoise = pavg; else if (pavg > _pnoise) _pnoise = 0.9 * _pnoise + 0.1 * pavg; else _pnoise = pavg;
                return null;
            }
            var snr0 = _pnoise > 0 ? 10 * Math.Log10(Math.Max(1e-9, pmax / _pnoise - 1)) : 0;
            var nsnr = (int)Math.Round(snr0); nsnr = Math.Clamp(nsnr, -8, 24);
            if (msg == _lastText && nsnr <= _lastSnr) return null;
            _lastText = msg; _lastSnr = nsnr;
            return new Msk144Decode(msg, fest, tdec, nsnr, navg);
        }

        private static Complex[] Shift(Complex[] c, int s) { var o = new Complex[Nspm]; for (var i = 0; i < Nspm; i++) o[i] = c[(i + s) % Nspm]; return o; }

        // ----------------------------------------------------------------- short ping decoder
        private string? ShortPing(Complex[] cbig, out double fret, out double tret, out int navgOut)
        {
            fret = CenterHz; tret = 0; navgOut = 0;
            var n = cbig.Length; const int maxCand = 5; var ntol = ToleranceHz; double fc = CenterHz;
            var df = (double)SampleRate / Nspm;
            var nstep = (n - Nspm) / 216;
            var detmet = new double[nstep + 1]; var detmet2 = new double[nstep + 1]; var detfer = new double[nstep + 1];
            for (var i = 0; i < detfer.Length; i++) detfer[i] = -999.99;
            double nfhi = 2 * (fc + 500), nflo = 2 * (fc - 500);
            int ihlo = (int)Math.Round((nfhi - 2 * ntol) / df), ihhi = (int)Math.Round((nfhi + 2 * ntol) / df);
            int illo = (int)Math.Round((nflo - 2 * ntol) / df), ilhi = (int)Math.Round((nflo + 2 * ntol) / df);
            int i2000 = (int)Math.Round(nflo / df), i4000 = (int)Math.Round(nfhi / df);
            var rcw = new double[12]; for (var i = 0; i < 12; i++) rcw[i] = (1 - Math.Cos(i * Math.PI / 12)) / 2;
            var ctmp = new Complex[Nspm]; var spec = new Complex[Nspm]; var tone = new double[Nspm];
            for (var istp = 1; istp <= nstep; istp++)
            {
                var ns = 216 * (istp - 1);
                if (ns + Nspm > n) break;
                for (var i = 0; i < Nspm; i++) ctmp[i] = cbig[ns + i] * cbig[ns + i];
                for (var i = 0; i < 12; i++) { ctmp[i] *= rcw[i]; ctmp[Nspm - 12 + i] *= rcw[11 - i]; }
                _fft864.Forward(ctmp, spec);
                for (var i = 0; i < Nspm; i++) tone[i] = spec[i].Real * spec[i].Real + spec[i].Imaginary * spec[i].Imaginary;
                int ihpk = ArgMax(tone, ihlo, ihhi); double ah = tone[ihpk], sumh = 0; for (var i = ihlo; i <= ihhi; i++) sumh += tone[i];
                var deltah = -((spec[ihpk - 1] - spec[ihpk + 1]) / (2 * spec[ihpk] - spec[ihpk - 1] - spec[ihpk + 1])).Real;
                var ahavp = (sumh - ah) / (ihhi - ihlo + 1); var trath = ah / (ahavp + 0.01);
                int ilpk = ArgMax(tone, illo, ilhi); double al = tone[ilpk], suml = 0; for (var i = illo; i <= ilhi; i++) suml += tone[i];
                var deltal = -((spec[ilpk - 1] - spec[ilpk + 1]) / (2 * spec[ilpk] - spec[ilpk - 1] - spec[ilpk + 1])).Real;
                var alavp = (suml - al) / (ilhi - illo + 1); var tratl = al / (alavp + 0.01);
                var ferrh = (ihpk + deltah - i4000) * df / 2.0; var ferrl = (ilpk + deltal - i2000) * df / 2.0;
                var ferr = ah >= al ? ferrh : ferrl;
                detmet[istp] = Math.Max(ah, al); detmet2[istp] = Math.Max(trath, tratl); detfer[istp] = ferr;
            }
            if (nstep < 4) return null;
            var sorted = new double[nstep]; Array.Copy(detmet, 1, sorted, 0, nstep); Array.Sort(sorted);
            var xmed = sorted[Math.Max(0, nstep / 4 - 1)]; if (xmed <= 0) return null;
            for (var i = 1; i <= nstep; i++) detmet[i] /= xmed;
            var nstart = new int[maxCand]; var ferrs = new double[maxCand]; var ndet = 0;
            for (var ip = 0; ip < maxCand; ip++)
            {
                var il = ArgMax(detmet, 1, nstep);
                if (detmet[il] < 3.0) break;
                if (Math.Abs(detfer[il]) <= ntol) { nstart[ndet] = 1 + (il - 1) * 216 + 1; ferrs[ndet] = detfer[il]; ndet++; }
                detmet[il] = 0;
            }
            if (ndet < 3)
                for (var ip = 0; ip < maxCand - ndet; ip++)
                {
                    var il = ArgMax(detmet2, 1, nstep);
                    if (detmet2[il] < 12.0) break;
                    if (Math.Abs(detfer[il]) <= ntol) { nstart[ndet] = 1 + (il - 1) * 216 + 1; ferrs[ndet] = detfer[il]; ndet++; }
                    detmet2[il] = 0;
                }
            for (var icand = 0; icand < ndet; icand++)
            {
                var ib = Math.Max(1, nstart[icand] - Nspm); var ie = ib - 1 + 3 * Nspm;
                if (ie > n) { ie = n; ib = ie - 3 * Nspm + 1; }
                var cdat = new Complex[3 * Nspm]; Array.Copy(cbig, ib - 1, cdat, 0, 3 * Nspm);
                var fo = fc + ferrs[icand];
                for (var iav = 0; iav < SpdPatterns.Length; iav++)
                {
                    var mask = SpdPatterns[iav]; var npk = new int[2]; var c = new Complex[Nspm];
                    if (!Sync(cdat, 3, 8, 2.0, mask, 2, fo, out var fest, npk, out _, c, 1.3)) continue;
                    for (var ipk = 0; ipk < 2; ipk++)
                        for (var isl = 0; isl < 3; isl++)
                        {
                            var ic0 = npk[ipk]; if (isl == 1) ic0 = Math.Max(1, ic0 - 1); if (isl == 2) ic0 = Math.Min(Nspm, ic0 + 1);
                            var ct = Shift(c, ic0 - 1);
                            var m = DecodeFrame(ct);
                            if (m != null) { tret = (nstart[icand] + Nspm / 2) / (double)SampleRate; fret = fest; navgOut = mask[0] + mask[1] + mask[2]; return m; }
                        }
                }
            }
            return null;
        }

        private static int ArgMax(double[] a, int lo, int hi) { var best = lo; for (var i = lo + 1; i <= hi; i++) if (a[i] > a[best]) best = i; return best; }

        // ----------------------------------------------------------------- sync search
        /// <summary>
        /// Searches the carrier frequency (steps of <paramref name="delf"/> within +-<paramref name="ntol"/>) that gives the strongest sync words after coherent averaging of the frames chosen by
        /// <paramref name="mask"/>; returns the averaged frame <paramref name="c"/> and the positions (1-based) of the strongest peaks of the sync correlation.
        /// </summary>
        private bool Sync(Complex[] cdat, int nframes, int ntol, double delf, int[] mask, int npeaks, double fc, out double fest, int[] npk, out double xmax, Complex[] c, double minX)
        {
            var navg = 0; foreach (var m in mask) navg += m;
            var fac = 1.0 / (48.0 * Math.Sqrt(navg)); var nf = (int)Math.Round(ntol / delf);
            var n = nframes * Nspm; var xs = new double[2 * nf + 1];
            // every trial frequency is independent: the correlation of the averaged frame with the sync words is worked out in parallel, then the best one is rebuilt
            System.Threading.Tasks.Parallel.For(0, xs.Length, ifr0 => xs[ifr0] = Correlate(cdat, nframes, mask, fc + (ifr0 - nf) * delf, null, null) * fac);
            xmax = 0; double bestf = 0; var bestI = -1;
            for (var i = 0; i < xs.Length; i++) if (xs[i] > xmax) { xmax = xs[i]; bestI = i; bestf = (i - nf) * delf; }
            var best = new double[Nspm];
            if (bestI >= 0) Correlate(cdat, nframes, mask, fc + bestf, c, best);
            fest = fc + bestf;
            for (var ipk = 0; ipk < npeaks; ipk++)
            {
                var a = ArgMax(best, 0, Nspm - 1); npk[ipk] = a + 1;
                for (var i = Math.Max(0, a + 1 - 7); i <= Math.Min(Nspm - 1, a + 1 + 7); i++) best[i] = 0;
            }
            return xmax >= minX;
        }

        /// <summary>Mixes the frames down by <paramref name="f"/>, adds the ones selected by the mask and returns the peak of the correlation with the two sync words (optionally the averaged frame and the whole correlation).</summary>
        private static double Correlate(Complex[] cdat, int nframes, int[] mask, double f, Complex[]? cOut, double[]? xccOut)
        {
            var dphi = 2 * Math.PI * -f / SampleRate; var wstep = new Complex(Math.Cos(dphi), Math.Sin(dphi)); var w = Complex.One;
            var cav = new Complex[Nspm]; var ar = new double[Nspm + 42]; var ai = new double[Nspm + 42];
            for (var fr = 0; fr < nframes; fr++)
            {
                if (mask[fr] == 1) for (var i = 0; i < Nspm; i++) { w *= wstep; cav[i] += w * cdat[fr * Nspm + i]; }
                else w *= Complex.FromPolarCoordinates(1, dphi * Nspm);
            }
            for (var k = 0; k < Nspm + 42; k++) { var s = cav[k % Nspm] + cav[(k + 336) % Nspm]; ar[k] = s.Real; ai[k] = s.Imaginary; }
            double mx = 0;
            for (var ish = 0; ish < Nspm; ish++)
            {
                double sr = 0, si = 0;
                for (var i = 0; i < 42; i++) { var xr = ar[ish + i]; var xi = ai[ish + i]; sr += xr * CbR[i] + xi * CbI[i]; si += xr * CbI[i] - xi * CbR[i]; }
                var m = Math.Sqrt(sr * sr + si * si); if (xccOut != null) xccOut[ish] = m; if (m > mx) mx = m;
            }
            if (cOut != null) Array.Copy(cav, cOut, Nspm);
            return mx;
        }

        // ----------------------------------------------------------------- one frame
        private string? DecodeFrame(Complex[] c0)
        {
            var c = (Complex[])c0.Clone();
            Complex cca = Complex.Zero, ccb = Complex.Zero;
            for (var i = 0; i < 42; i++) { cca += c[i] * Complex.Conjugate(Cb[i]); ccb += c[336 + i] * Complex.Conjugate(Cb[i]); }
            var sum = cca + ccb; var phase0 = Math.Atan2(sum.Imaginary, sum.Real);
            var rotc = Complex.FromPolarCoordinates(1, -phase0);
            for (var i = 0; i < Nspm; i++) c[i] *= rotc;
            var sb = new double[144];
            double a = 0, b = 0;
            for (var i = 0; i < 6; i++) { a += c[i].Imaginary * Pp[6 + i]; b += c[Nspm - 6 + i].Imaginary * Pp[i]; }
            sb[0] = a + b;
            double r = 0; for (var i = 0; i < 12; i++) r += c[i].Real * Pp[i]; sb[1] = r;
            for (var i = 2; i <= 72; i++)
            {
                double q = 0, re = 0; var s1 = (i - 1) * 12 - 6; var s2 = (i - 1) * 12 + 6 - 6;
                for (var k = 0; k < 12; k++) { q += c[s1 + k].Imaginary * Pp[k]; re += c[s2 + k].Real * Pp[k]; }
                sb[2 * i - 2] = q; sb[2 * i - 1] = re;
            }
            double sync1 = 0, sync2 = 0;
            for (var i = 0; i < 8; i++) { sync1 += (sb[i] >= 0 ? 1 : -1) * S8[i]; sync2 += (sb[56 + i] >= 0 ? 1 : -1) * S8[i]; }
            var nbad = (8 - sync1) / 2 + (8 - sync2) / 2;
            if (nbad > 4) return null;
            double sav = 0, s2av = 0; for (var i = 0; i < 144; i++) { sav += sb[i]; s2av += sb[i] * sb[i]; }
            sav /= 144; s2av /= 144; var ssig = Math.Sqrt(Math.Max(1e-12, s2av - sav * sav));
            var llr = new float[128]; const double sigma = 0.60;
            for (var i = 0; i < 48; i++) llr[i] = (float)(2.0 * (sb[8 + i] / ssig) / (sigma * sigma));
            for (var i = 0; i < 80; i++) llr[48 + i] = (float)(2.0 * (sb[64 + i] / ssig) / (sigma * sigma));
            var nh = Msk144Codec.Decode(llr, 10, out var bits77);
            if (nh < 0 || nh >= 18) return null;
            var payload = new byte[10];
            for (var i = 0; i < 77; i++) if (bits77[i] != 0) payload[i / 8] |= (byte)(0x80 >> (i % 8));
            var n3 = (bits77[71] << 2) | (bits77[72] << 1) | bits77[73]; var i3 = (bits77[74] << 2) | (bits77[75] << 1) | bits77[76];
            if ((i3 == 0 && (n3 == 1 || n3 == 3 || n3 == 4 || n3 > 5)) || i3 == 3 || i3 > 5) return null;
            var text = FtxMessage.Unpack(payload, _hash);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
    }
}
