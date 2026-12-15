using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SDRCrew.Web.Services.Ftx;

namespace SDRCrew.Web.Services.Q65
{
    public sealed record Q65Decode(string Text, double FrequencyHz, double Dt, int SnrDb, double SyncSnr);

    /// <summary>
    /// Q65 (QRA code over GF(64), 65-FSK-like tones, 85 symbols of which 22 are sync) for one T/R period of 12 kHz audio. Follows the method of the WSJT-X decoder: symbol spectra with 8 time steps per
    /// symbol, a search for the 22 sync symbols over frequency and lag, then for every candidate an analytic 6 kHz signal is shifted to the candidate, the 63 data symbols are transformed at a few trial
    /// times and frequencies, turned into probabilities with the fast-fading metric (several spread bandwidths) and decoded by belief propagation. No a-priori (call sign) information is used.
    /// </summary>
    public sealed class Q65Decoder
    {
        private const int Nstep = 8;
        private static readonly int[] Isync = { 1, 9, 12, 13, 15, 22, 23, 26, 27, 33, 35, 38, 46, 50, 55, 60, 62, 66, 69, 74, 76, 85 };
        private static readonly bool[] IsSyncSym = MakeSyncMask();
        private static bool[] MakeSyncMask() { var m = new bool[86]; foreach (var k in Isync) m[k] = true; return m; }

        public int PeriodSeconds { get; }
        public int Submode { get; }
        public double MinFrequencyHz { get; set; } = 200;
        public double MaxFrequencyHz { get; set; } = 4000;
        /// <summary>1 fast, 2 normal, 3 deep (more trial times, frequencies and spread bandwidths).</summary>
        public int Depth { get; set; } = 3;
        public Action<string>? Trace { get; set; }
        /// <summary>The user's call sign: when set, a second a-priori pass looks for messages that start with it (a reply to the user), after the one for "CQ ...".</summary>
        public string? MyCall { get; set; }
        /// <summary>Allows the a-priori passes (CQ, MyCall); they are only tried where the plain decode failed.</summary>
        public bool UseAp { get; set; } = true;
        /// <summary>Sync strength (in robust standard deviations of the correlation curve) from which a peak is tried at all; from 6 on the slower fine search is used as well.</summary>
        public double MinSyncSnr { get; set; } = 3.5;

        private readonly int _nsps, _mode;
        private readonly FtxCallsignHash _hash = new();

        public Q65Decoder(int periodSeconds, int submode)
        {
            PeriodSeconds = periodSeconds; Submode = submode; _mode = 1 << submode;
            _nsps = periodSeconds switch { 15 => 1800, 30 => 3600, 60 => 7200, 120 => 16000, 300 => 41472, _ => throw new ArgumentException("period 15, 30, 60, 120 or 300 s") };
        }

        private static float Pctile(float[] x, int count, int pct)
        {
            var t = new float[count]; Array.Copy(x, t, count); Array.Sort(t);
            var j = (int)Math.Round(count * 0.01 * pct, MidpointRounding.AwayFromZero); j = Math.Clamp(j, 1, count); return t[j - 1];
        }

        public List<Q65Decode> Decode(float[] x)
        {
            var nsps = _nsps; var npts = PeriodSeconds * 12000;
            var wave = new float[npts]; Array.Copy(x, wave, Math.Min(x.Length, npts));
            var df = 12000.0 / nsps; var istep = nsps / Nstep; var iz = (int)(5000.0 / df);
            var txt = 85.0 * nsps / 12000.0; var jz = (int)((txt + 1.0) * 12000.0 / istep); if (nsps >= 6912) jz = (int)((txt + 2.0) * 12000.0 / istep);
            var dtstep = nsps / (Nstep * 12000.0);
            var lag1 = (int)(-1.0 / dtstep); var lag2 = (int)(1.0 / dtstep + 0.9999); if (nsps >= 3600) lag2 = (int)(5.5 / dtstep + 0.9999);
            var j0 = nsps >= 7200 ? (int)(1.0 / dtstep) : (int)(0.5 / dtstep);
            var nsmo = (int)(0.5 * _mode * _mode); if (nsmo < 1) nsmo = 1; if (nsmo <= 1) nsmo = 0;

            // ---- symbol spectra s1[j][i], bin i (1-based) = frequency i*df, j = time step (1-based)
            var s1 = new float[jz + 2][];
            var fft = new MixedFft(nsps / 2);
            var z = new Complex[nsps / 2]; var Z = new Complex[nsps / 2];
            var tw = new Complex[nsps / 2 + 1]; for (var m = 0; m <= nsps / 2; m++) tw[m] = Complex.FromPolarCoordinates(1, -2 * Math.PI * m / nsps);
            for (var j = 1; j <= jz; j += 2)
            {
                var i1 = (j - 1) * istep;
                for (var k = 0; k < nsps / 2; k++) { var a = i1 + 2 * k; z[k] = new Complex(a < npts ? wave[a] : 0, a + 1 < npts ? wave[a + 1] : 0); }
                fft.Forward(z, Z);
                var row = new float[iz + 2];
                var half = nsps / 2;
                for (var i = 0; i <= iz && i <= half; i++)
                {
                    var zi = Z[i % half]; var zc = Complex.Conjugate(Z[(half - i) % half]);
                    var xe = (zi + zc) * 0.5; var xo = (zi - zc) * new Complex(0, -0.5);
                    var xk = xe + tw[i] * xo; row[i] = (float)(xk.Real * xk.Real + xk.Imaginary * xk.Imaginary);
                }
                for (var p = 0; p < nsmo; p++) Smo121(row, iz);
                s1[j] = row;
                if (j >= 3) { var prev = s1[j - 2]; var mid = new float[iz + 2]; for (var i = 1; i <= iz; i++) mid[i] = 0.5f * (prev[i] + row[i]); s1[j - 1] = mid; }
            }
            for (var j = 1; j <= jz; j++) s1[j] ??= new float[iz + 2];

            // ---- sync search with the 22 sync symbols
            var ia = (int)(Math.Max(MinFrequencyHz, 100) / df); var ib = (int)(Math.Min(MaxFrequencyHz, 4900) / df);
            var s1avg = new double[iz + 2];
            for (var i = ia; i <= ib; i++) { double s = 0; for (var j = 1; j <= jz; j++) s += s1[j][i]; s1avg[i] = s; }
            var ccf2 = new float[iz + 2]; var xdt2 = new float[iz + 2];
            for (var i = ia; i <= ib; i++)
            {
                float best = 0; var lagpk = 0;
                for (var lag = lag1; lag <= lag2; lag++)
                {
                    double ccft = 0;
                    for (var kk = 0; kk < 22; kk++)
                    {
                        var k = Isync[kk]; var j = Nstep * (k - 1) + 1 + lag + j0;
                        if (j >= 1 && j <= jz) ccft += s1[j][i];
                    }
                    ccft -= 22.0 / jz * s1avg[i];
                    if (ccft > best) { best = (float)ccft; lagpk = lag; }
                }
                ccf2[i] = best; xdt2[i] = (float)(lagpk * dtstep);
            }
            var jzz = ib - ia + 1; var seg = new float[jzz]; Array.Copy(ccf2, ia, seg, 0, jzz);
            var ave = Pctile(seg, jzz, 50); var bas = Pctile(seg, jzz, 84); var rms = bas - ave;
            if (Environment.GetEnvironmentVariable("Q65_DEBUGF") is string dbg) { var fi = (int)Math.Round(double.Parse(dbg, System.Globalization.CultureInfo.InvariantCulture) / df); for (var q = fi - 3 * _mode; q <= fi + 3 * _mode; q += _mode) Trace?.Invoke($"ccf f {q * df:0.0} = {(ccf2[q] - ave) / rms:0.0} lag {xdt2[q]:0.00} rank {seg.Count(v => v > ccf2[q])}"); }
            // peaks of the correlation curve (the strongest bin within +-mode bins), strongest first
            var peaks = new List<int>();
            for (var i = ia; i <= ib; i++)
            {
                var v = ccf2[i]; if (v <= ave) continue; var isMax = true;
                for (var q = Math.Max(1, i - _mode); q <= Math.Min(iz, i + _mode) && isMax; q++) if (ccf2[q] > v || (ccf2[q] == v && q < i)) isMax = false;
                if (isMax) peaks.Add(i);
            }
            peaks.Sort((p, q) => ccf2[q].CompareTo(ccf2[p]));
            var cands = new List<(double Snr, double Xdt, double F, int Bin, int Lag)>();
            foreach (var i in peaks)
            {
                var snr = (ccf2[i] - ave) / rms; if (snr < MinSyncSnr) break;
                cands.Add((snr, xdt2[i], i * df, i, (int)Math.Round(xdt2[i] / dtstep)));
                if (cands.Count >= 20) break;
            }
            cands.Sort((a, b) => a.F.CompareTo(b.F));
            Trace?.Invoke($"Q65 {PeriodSeconds} s sub {(char)('A' + Submode)}: {cands.Count} candidati: " + string.Join(" ", cands.Select(c => $"{c.F:0.0}Hz/{c.Snr:0.0}/{c.Xdt:0.00}s")));
            if (cands.Count == 0) return new List<Q65Decode>();

            // ---- analytic signal at 6 kHz
            var c00 = Analytic6k(wave, npts);
            // every candidate is independent: they are worked on in parallel (strongest first), duplicates are dropped afterwards
            var found = new System.Collections.Concurrent.ConcurrentBag<(double Snr, string Text, double F, double Dt, int[] Dat4, double Sync)>();
            var order = cands.OrderByDescending(c => c.Snr).ToList();
            System.Threading.Tasks.Parallel.ForEach(order, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, cand =>
            {
                (string Text, double F, double Dt, double EsNoDb, int[] Dat4)? d = DirectDecode(s1, iz, jz, cand.Bin, cand.Lag, j0, df, dtstep, cand.F, cand.Xdt);
                if (d == null && cand.Snr >= 6.0) d = DecodeCandidate(c00, npts / 2, cand.F, cand.Xdt, df);
                if (d == null) return;
                found.Add((0, d.Value.Text, d.Value.F, d.Value.Dt, d.Value.Dat4, cand.Snr));
            });
            var res = new List<Q65Decode>();
            foreach (var f in found.OrderByDescending(f => f.Sync))
            {
                if (res.Any(r => r.Text == f.Text)) continue;
                var snr2 = Snr(f.Dat4, f.Dt, f.F, s1, iz, jz, df, dtstep, j0);
                res.Add(new Q65Decode(f.Text, f.F, f.Dt, (int)Math.Round(snr2), f.Sync));
                Trace?.Invoke($"  decodificato {f.Text} f {f.F:0.0} dt {f.Dt:0.00} snr {snr2:0.0}");
            }
            res.Sort((a, b) => a.FrequencyHz.CompareTo(b.FrequencyHz));
            return res;
        }

        /// <summary>Decode straight from the symbol spectra at the sync position (no fine search): robust for wide spreads, where the sync peak is weak.</summary>
        private (string Text, double F, double Dt, double EsNoDb, int[] Dat4)? DirectDecode(float[][] s1, int iz, int jz, int bin, int lag, int j0, double df, double dtstep, double f0, double xdt)
        {
            var ll = 64 * (_mode + 2); const int nn = 63;
            var i1 = bin - 64 + _mode; var i2 = i1 + ll - 1; if (i1 < 1 || i2 > iz) return null;
            var s3 = new float[ll * nn]; var j = j0 + lag - 7; var n = 0;
            for (var k = 1; k <= 85; k++)
            {
                j += 8; if (IsSyncSym[k]) continue;
                if (j >= 1 && j <= jz) Array.Copy(s1[j], i1, s3, n * ll, ll);
                n++;
            }
            Bzap(s3, ll);
            var ibwa = _mode switch { 1 => 1, 2 => 3, _ => 8 }; var ibwb = Math.Min(15, ibwa + 6); var maxiters = 40;
            if (Depth == 2) maxiters = 60; if (Depth >= 3) { ibwa = Math.Max(1, ibwa - 2); ibwb = Math.Min(15, ibwb + 2); maxiters = 100; }
            foreach (var (apm, aps) in ApPasses())
                for (var ibw = ibwa; ibw <= ibwb; ibw++)
                {
                    var b90 = Math.Pow(1.72, ibw); var b90ts = (float)(b90 / df);
                    var ix = Q65Codec.IntrinsicsFastFading(s3, Submode, b90ts, out var metric);
                    var irc = Q65Codec.Decode(ix, maxiters, out var msg13, out var ydec, apm, aps);
                    if (irc < 0 || msg13.Sum() <= 0) continue;
                    var text = UnpackText(msg13); if (text == null) continue;
                    return (text, f0, xdt, Q65Codec.EsNoDb(metric, ydec, s3), msg13);
                }
            return null;
        }

        private string? UnpackText(int[] msg13)
        {
            var bits = new byte[77]; for (var s = 0; s < 12; s++) for (var b = 0; b < 6; b++) bits[s * 6 + b] = (byte)((msg13[s] >> (5 - b)) & 1);
            var last = msg13[12] / 2; for (var b = 0; b < 5; b++) bits[72 + b] = (byte)((last >> (4 - b)) & 1);
            var payload = new byte[10]; for (var i = 0; i < 77; i++) if (bits[i] != 0) payload[i / 8] |= (byte)(0x80 >> (i % 8));
            var text = FtxMessage.Unpack(payload, _hash); return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }


        /// <summary>Known-bit masks (13 six-bit symbols each) of the a-priori passes: 0 = nothing known, 1 = "CQ ? ?", 2 = "MyCall ? ?" (message type 1, the first call and the closing bits known).</summary>
        private List<(int[] Mask, int[] Sym)> ApPasses()
        {
            var l = new List<(int[], int[])> { (new int[13], new int[13]) };
            if (!UseAp) return l;
            (int[], int[]) Build(ulong n28)
            {
                var m = new int[78]; var v = new int[78];
                for (var i = 0; i < 28; i++) { m[i] = 1; v[i] = (int)((n28 >> (27 - i)) & 1); }
                m[28] = 1; v[28] = 0;                                   // not /R
                m[74] = m[75] = m[76] = m[77] = 1; v[74] = 0; v[75] = 0; v[76] = 1; v[77] = 0;   // type 1 and the padding bit
                var mask = new int[13]; var sym = new int[13];
                for (var s = 0; s < 13; s++) for (var b = 0; b < 6; b++) { mask[s] = (mask[s] << 1) | m[s * 6 + b]; sym[s] = (sym[s] << 1) | v[s * 6 + b]; }
                return (mask, sym);
            }
            l.Add(Build(FtxMessage.Pack28Call("CQ")));
            if (!string.IsNullOrWhiteSpace(MyCall)) { try { l.Add(Build(FtxMessage.Pack28Call(MyCall.Trim().ToUpperInvariant()))); } catch { } }
            return l;
        }

        private static void Smo121(float[] x, int nz)
        {
            var x0 = x[1];
            for (var i = 2; i <= nz - 1; i++) { var x1 = x[i]; x[i] = 0.5f * x[i] + 0.25f * (x0 + x[i + 1]); x0 = x1; }
        }

        private static Complex[] Analytic6k(float[] wave, int npts)
        {
            var n2 = npts / 2; var fft1 = new MixedFft(npts); var inp = new Complex[npts]; var fac = 2.0 / npts;
            for (var i = 0; i < npts; i++) inp[i] = fac * wave[i];
            var spec = new Complex[npts]; fft1.Forward(inp, spec);
            var c = new Complex[n2]; Array.Copy(spec, c, n2);
            for (var i = n2 / 2 + 1; i < n2; i++) c[i] = 0;
            c[0] *= 0.5;
            var fft2 = new MixedFft(n2); var tmp = new Complex[n2];
            for (var i = 0; i < n2; i++) tmp[i] = Complex.Conjugate(c[i]);
            var o = new Complex[n2]; fft2.Forward(tmp, o);
            for (var i = 0; i < n2; i++) o[i] = Complex.Conjugate(o[i]);
            return o;
        }

        private (string Text, double F, double Dt, double EsNoDb, int[] Dat4)? DecodeCandidate(Complex[] c00, int npts2, double f0, double xdt0, double baudSym)
        {
            var nsps2 = _nsps / 2; var ll = 64 * (_mode + 2); const int nn = 63; var baud = 6000.0 / nsps2;
            var ibwa = _mode switch { 1 => 1, 2 => 3, _ => 8 }; var ibwb = Math.Min(15, ibwa + 6); var maxiters = 40;
            int idfmax = 1, idtmax = 1, maxdist = 4;
            if (Depth == 2) { maxiters = 60; idfmax = 3; idtmax = 3; maxdist = 5; }
            if (Depth >= 3) { ibwa = Math.Max(1, ibwa - 2); ibwb = Math.Min(15, ibwb + 2); maxiters = 100; idfmax = 5; idtmax = 5; maxdist = 5; }
            var ibw0 = (ibwa + ibwb) / 2;
            var jpk0 = (int)((xdt0 + 1.0) * 6000); if (PeriodSeconds <= 30) jpk0 = (int)((xdt0 + 0.5) * 6000); if (jpk0 < 0) jpk0 = 0;
            var c0 = new Complex[npts2]; var passes = ApPasses();
            for (var idf = 1; idf <= idfmax; idf++)
            {
                var ndf = idf / 2; if (idf % 2 == 0) ndf = -ndf;
                Twk(c00, c0, npts2, 6000.0, -(f0 + 0.5 * baud * ndf));
                for (var idt = 1; idt <= idtmax; idt++)
                {
                    var ndt = idt / 2; if (idt % 2 == 0) ndt = -ndt;
                    var jpk = jpk0 + nsps2 * ndt / 16; jpk = Math.Max(0, jpk); jpk = Math.Min(29000, jpk);
                    var s3 = Spec64(c0, npts2, nsps2, jpk, ll, nn);
                    var base40 = Pctile(s3, ll * nn, 40);
                    for (var i = 0; i < s3.Length; i++) { s3[i] /= base40; if (s3[i] > 20f) s3[i] = 20f; }
                    Bzap(s3, ll);
                    foreach (var (apm, aps) in passes)
                    for (var ibw = ibwa; ibw <= ibwb; ibw++)
                    {
                        var ndist = ndf * ndf + ndt * ndt + (ibw - ibw0) * (ibw - ibw0);
                        if (ndist > maxdist) continue;
                        var b90 = Math.Pow(1.72, ibw); if (b90 > 345.0) continue;
                        var b90ts = (float)(b90 / baud);
                        var ix = Q65Codec.IntrinsicsFastFading(s3, Submode, b90ts, out var metric);
                        var irc = Q65Codec.Decode(ix, maxiters, out var msg13, out var ydec, apm, aps);
                        if (irc < 0 || msg13.Sum() <= 0) continue;
                        var es = Q65Codec.EsNoDb(metric, ydec, s3);
                        var text = UnpackText(msg13);
                        if (text == null) continue;
                        return (text, f0 + 0.5 * baud * ndf, xdt0 + nsps2 * ndt / (16.0 * 6000.0), es - 10 * Math.Log10(2500.0 / baud), msg13);
                    }
                }
            }
            return null;
        }

        /// <summary>Mixes the complex signal down by <paramref name="f"/> Hz (the quadratic and linear terms of twkfreq are not used: no drift).</summary>
        private static void Twk(Complex[] c3, Complex[] c4, int npts, double fs, double f)
        {
            var dphi = f * (2 * Math.PI / fs); var wstep = new Complex(Math.Cos(dphi), Math.Sin(dphi)); var w = Complex.One;
            for (var i = 0; i < npts; i++) { w *= wstep; c4[i] = w * c3[i]; }
        }

        /// <summary>Energies of the 63 data symbols (<paramref name="ll"/> bins each, the sync tone at bin 64 - mode) at start <paramref name="jpk"/>; equalised for the pass-band shape.</summary>
        private float[] Spec64(Complex[] c0, int npts, int nsps, int jpk, int ll, int nn)
        {
            var s3 = new float[ll * nn]; var fft = new MixedFft(nsps); var cs = new Complex[nsps]; var o = new Complex[nsps];
            var jx = 0;
            for (var k = 1; k <= 84; k++)
            {
                if (IsSyncSym[k]) continue;
                var ja = (k - 1) * nsps + jpk; var jb = ja + nsps - 1; if (ja < 0) ja = 0; if (jb > npts - 1) jb = npts - 1;
                var nz = jb - ja; Array.Clear(cs);
                for (var q = 0; q <= nz; q++) cs[q] = c0[ja + q];
                fft.Forward(cs, o);
                for (var ii = 1; ii <= ll; ii++)
                {
                    var i = ii - 65 + _mode; if (i < 0) i += nsps;
                    s3[jx * ll + ii - 1] = (float)(o[i].Real * o[i].Real + o[i].Imaginary * o[i].Imaginary);
                }
                jx++;
            }
            var xbase0 = new float[ll]; var col = new float[nn];
            for (var i = 0; i < ll; i++) { for (var j = 0; j < nn; j++) col[j] = s3[j * ll + i]; xbase0[i] = Pctile(col, nn, 45); }
            const int nh = 25; var xbase = new float[ll];
            double a0 = 0; for (var i = 0; i < nh - 1; i++) a0 += xbase0[i]; for (var i = 0; i < nh - 1; i++) xbase[i] = (float)(a0 / (nh - 1.0));
            double a1 = 0; for (var i = ll - nh; i < ll; i++) a1 += xbase0[i]; for (var i = ll - nh; i < ll; i++) xbase[i] = (float)(a1 / (nh - 1.0));
            for (var i = nh - 1; i <= ll - nh - 1; i++) { double s = 0; for (var q = i - nh + 1; q <= i + nh - 1 + 1; q++) s += xbase0[q]; xbase[i] = (float)(s / (2 * nh + 1)); }
            for (var j = 0; j < nn; j++) for (var i = 0; i < ll; i++) s3[j * ll + i] /= xbase[i] + 0.001f;
            return s3;
        }

        /// <summary>Birdies: a bin that holds the strongest tone of more than 15 of the 63 symbols is a carrier, not signal.</summary>
        private static void Bzap(float[] s3, int ll)
        {
            var hist = new int[ll];
            for (var j = 0; j < 63; j++) { var bi = 0; for (var i = 1; i < ll; i++) if (s3[j * ll + i] > s3[j * ll + bi]) bi = i; hist[bi]++; }
            if (hist.Max() > 15) for (var i = 0; i < ll; i++) if (hist[i] > 15) for (var j = 0; j < 63; j++) s3[j * ll + i] = 1.0f;
        }

        /// <summary>SNR of a decoded signal in 2500 Hz, from the energies of all 85 symbols aligned on the decoded tones (q65_snr).</summary>
        private double Snr(int[] dat4, double dtdec, double f0dec, float[][] s1, int iz, int jz, double df, double dtstep, int j0)
        {
            var cw = Q65Codec.Encode(dat4); var itone = new int[86]; var kk = 0;
            for (var j = 1; j <= 85; j++) { if (IsSyncSym[j]) itone[j] = 0; else { itone[j] = cw[kk] + 1; kk++; } }
            var spec = new double[iz + 2]; var lagpk = (int)Math.Round(dtdec / dtstep);
            for (var k = 1; k <= 85; k++)
            {
                var j = j0 + Nstep * (k - 1) + 1 + lagpk;
                if (j < 1 || j > jz) continue;
                for (var i = 1; i <= iz; i++) { var ii = i + _mode * itone[k]; if (ii >= 1 && ii <= iz) spec[i] += s1[j][ii]; }
            }
            var i0 = (int)Math.Round(f0dec / df); var nsum = Math.Max(10 * _mode, (int)Math.Round(50.0 / df));
            var ia = Math.Max(1, i0 - 2 * nsum); var ib = Math.Min(iz, i0 + 2 * nsum);
            if (ib - ia < 3 * nsum) return -30;
            double sum1 = 0, sum2 = 0; for (var i = ia; i < ia + nsum; i++) sum1 += spec[i]; for (var i = ib - nsum + 1; i <= ib; i++) sum2 += spec[i];
            var avg = (sum1 + sum2) / (2.0 * nsum); if (avg <= 0) return -30;
            double sigArea = 0; for (var i = ia + nsum; i <= ib - nsum; i++) sigArea += spec[i] / avg - 1.0;
            return 10 * Math.Log10(Math.Max(1.0, sigArea)) - 10 * Math.Log10(2500.0 / df);
        }
    }
}
