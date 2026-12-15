using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>
    /// Inverse MDCT, windowing and overlap-add of one USAC channel (frequency domain core only).
    /// Window sequences as in the standard: 0 ONLY_LONG, 1 LONG_START, 2 EIGHT_SHORT, 3 LONG_STOP, 4 STOP_START (a start window that follows a short/start window).
    /// Window shapes: 0 sine, 1 KBD (alpha 4 for the long window, 6 for the short one). Frame length 1024 or 768 (the short window is 1/8 of it).
    /// TODO(LPD): the transitions from and to LPD frames (FAC, ACELP/TCX overlap) are not handled here.
    /// </summary>
    internal sealed class UsacFilterbank
    {
        public const int OnlyLong = 0, LongStart = 1, EightShort = 2, LongStop = 3, StopStart = 4;

        private readonly int _n, _ns; private readonly Imdct _long, _short;
        private readonly float[] _overlap, _buf, _winOut;
        private int _prevShape;
        private static readonly Dictionary<(int, int), float[]> Cache = new();

        public UsacFilterbank(int frameLength)
        {
            _n = frameLength; _ns = frameLength / 8; _long = new Imdct(_n); _short = new Imdct(_ns);
            _overlap = new float[_n]; _buf = new float[2 * _n]; _winOut = new float[2 * _n]; RawOverlap = new float[_n];
        }

        public void Reset() { Array.Clear(_overlap); _prevShape = 0; }
        /// <summary>Window shape of the previous frame (what the next <see cref="Process"/> call uses for the left half).</summary>
        public int PrevShape => _prevShape;

        // rising half of a window with m points
        private static float[] Rise(int m, int shape)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue((m, shape), out var w)) return w;
                w = new float[m];
                if (shape == 0) for (var i = 0; i < m; i++) w[i] = (float)Math.Sin(Math.PI * (i + 0.5) / (2 * m));
                else
                {
                    var alpha = m >= 480 ? 4.0 : 6.0; var k = new double[m + 1]; double sum = 0;
                    for (var i = 0; i <= m; i++) { var r = 2.0 * i / m - 1; k[i] = Bessel0(Math.PI * alpha * Math.Sqrt(1 - r * r)); sum += k[i]; }
                    double acc = 0; for (var i = 0; i < m; i++) { acc += k[i]; w[i] = (float)Math.Sqrt(acc / sum); }
                }
                Cache[(m, shape)] = w; return w;
            }
        }

        private static double Bessel0(double x) { double s = 1, t = 1; for (var k = 1; k < 60; k++) { t *= (x / (2 * k)) * (x / (2 * k)); s += t; if (t < 1e-14 * s) break; } return s; }

        /// <summary>
        /// coefs: N coefficients (for the 8 short windows: 8 blocks of N/8 in window order). Writes N output samples into <paramref name="output"/>
        /// (the overlap of the previous frame plus the first half of this one), keeps the second half for the next call.
        /// </summary>
        /// <summary>The unwindowed second half of the last long-window IMDCT (what an LPD frame that follows takes over); not valid after short windows.</summary>
        public readonly float[] RawOverlap;
        public bool RawOverlapValid { get; private set; }

        /// <param name="lpdOverlap">after an LPD frame: its pending signal (n samples, same scale as the output); the left half is then built from it and the IMDCT (sequences 3 and 4 only)</param>
        /// <param name="fac">forward aliasing cancellation signal (2 * lfac samples) when the LPD frame ended with ACELP, else null</param>
        public void Process(int sequence, int shape, float[] coefs, float[] output, int outOff = 0, float[]? lpdOverlap = null, float[]? fac = null, int lfac = 0)
        {
            Array.Clear(_buf, 0, _buf.Length);
            var n = _n; var ns = _ns; var prev = _prevShape;
            if (sequence != EightShort)
            {
                var cb = new float[n]; Array.Copy(coefs, cb, n); _long.Process(cb, _winOut);
                Array.Copy(_winOut, n, RawOverlap, 0, n); RawOverlapValid = true;
                var leftShort = sequence == LongStop || sequence == StopStart;
                var rightShort = sequence == LongStart || sequence == StopStart;
                var lw = Rise(n, prev); var rw = Rise(n, shape);
                var z = (n - ns) / 2;
                var lws = leftShort ? Rise(ns, prev) : null; var rws = rightShort ? Rise(ns, shape) : null;
                for (var i = 0; i < n; i++)
                {
                    var wl = leftShort ? (i < z ? 0f : i < z + ns ? lws![i - z] : 1f) : lw[i];
                    var wr = rightShort ? (i < z ? 1f : i < z + ns ? rws![ns - 1 - (i - z)] : 0f) : rw[n - 1 - i];
                    _buf[i] = _winOut[i] * wl; _buf[n + i] = _winOut[n + i] * wr;
                }
            }
            else
            {
                var sb = new float[ns]; var so = new float[2 * ns]; var soLast = new float[2 * ns]; var start = (n - ns) / 2;
                var prevOv = _overlap; var zeroLeft = 0;
                if (lpdOverlap != null)
                {
                    // after an LPD frame (libxaac keeps the LPD signal raw and applies the slope of the first short window itself)
                    prevOv = new float[n]; var fall = Rise(ns, 0);
                    if (fac == null)
                    {
                        for (var i = 0; i < n; i++) prevOv[i] = i < start ? lpdOverlap[i] : i < start + ns ? lpdOverlap[i] * fall[ns - 1 - (i - start)] : 0f;
                    }
                    else { for (var i = 0; i < start + lfac; i++) prevOv[i] = lpdOverlap[i]; zeroLeft = lfac; }
                    prev = 0;
                }
                for (var w = 0; w < 8; w++)
                {
                    Array.Copy(coefs, w * ns, sb, 0, ns); _short.Process(sb, so);
                    var lw = Rise(ns, w == 0 ? prev : shape); var rw = Rise(ns, shape);
                    for (var i = 0; i < ns; i++)
                    {
                        _buf[start + w * ns + i] += (w == 0 && i < zeroLeft ? 0f : so[i] * lw[i]);
                        _buf[start + w * ns + ns + i] += so[ns + i] * rw[ns - 1 - i];
                    }
                    if (w == 7) Array.Copy(so, soLast, 2 * ns);
                }
                // unwindowed second half for a following LPD frame: the last short window keeps its right half without slope
                Array.Copy(_buf, n, RawOverlap, 0, n); RawOverlapValid = true;
                var rwLast = Rise(ns, shape);
                for (var i = 0; i < ns; i++) RawOverlap[start + 8 * ns - n + i] += soLast[ns + i] * (1f - rwLast[ns - 1 - i]);
                if (lpdOverlap != null)
                {
                    for (var i = 0; i < n; i++) output[outOff + i] = prevOv[i] + _buf[i];
                    if (fac != null) for (var i = 0; i < 2 * lfac; i++) output[outOff + start + lfac + i] += fac[i];
                    for (var i = 0; i < n; i++) _overlap[i] = _buf[n + i];
                    _prevShape = shape; return;
                }
            }
            if (lpdOverlap != null)
            {
                // left half after an LPD frame: the window slope is 2 * lfac long (sine), the previous signal comes straight from the LPD decoder
                if (sequence == OnlyLong)
                {
                    // libxaac treats the signal handed over by the LPD decoder like the overlap of a long frame: long sine slope
                    var lwl = Rise(n, 0);
                    for (var i = 0; i < n; i++) output[outOff + i] = lpdOverlap[i] * lwl[n - 1 - i] + _winOut[i] * lwl[i];
                }
                else if (sequence != LongStop && sequence != StopStart) throw new NotSupportedException("window sequence " + sequence + " after an LPD frame");
                var nt = 2 * lfac; var z = (n - nt) / 2; var rise = Rise(nt, 0);
                if (sequence == OnlyLong) { }
                else if (fac == null)
                {
                    for (var i = 0; i < n; i++)
                    {
                        var wl = i < z ? 0f : i < z + nt ? rise[i - z] : 1f; var wr = i < z ? 1f : i < z + nt ? rise[nt - 1 - (i - z)] : 0f;
                        output[outOff + i] = lpdOverlap[i] * wr + _winOut[i] * wl;
                    }
                }
                else
                {
                    for (var i = 0; i < n; i++)
                    {
                        float v;
                        if (i < z + lfac) v = lpdOverlap[i];
                        else if (i < z + nt) v = _winOut[i] * rise[i - z] + fac[i - z - lfac];
                        else if (i < z + 3 * lfac) v = _winOut[i] + fac[i - z - lfac];
                        else v = _winOut[i];
                        output[outOff + i] = v;
                    }
                }
                for (var i = 0; i < n; i++) _overlap[i] = _buf[n + i];
            }
            else for (var i = 0; i < n; i++) { output[outOff + i] = _overlap[i] + _buf[i]; _overlap[i] = _buf[n + i]; }
            _prevShape = shape;
        }
    }
}
