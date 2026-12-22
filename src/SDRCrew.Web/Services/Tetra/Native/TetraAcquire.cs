using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>Finds a TETRA carrier in a short capture: tries a few small frequency shifts (carriers sit on a 6,25 kHz grid, dongles have their own error) and reports the one with valid synchronisation blocks.</summary>
    public static class TetraAcquire
    {
        public static readonly int[] Shifts = { 0, 3000, -3000, 6250, -6250, 1500, -1500, 4500, -4500 };

        /// <summary>Baseband (72 kHz) of a capture made with the carrier 500 kHz above the centre.</summary>
        public static (float[] i, float[] q) ToBaseband(ReadOnlySpan<byte> capture, int captureRateHz = 1_800_000)
        {
            var fe = new TetraFrontEnd(captureRateHz, 500_000); var bi = new List<float>(); var bq = new List<float>();
            for (var k = 0; k < capture.Length; k += 2 * 90_000)
            {
                var (xi, xq) = fe.Process(capture.Slice(k, Math.Min(2 * 90_000, capture.Length - k)));
                bi.AddRange(xi); bq.AddRange(xq);
            }
            return (bi.ToArray(), bq.ToArray());
        }

        /// <summary>The shift (Hz) at which the receiver finds the network, or null. <paramref name="sync"/> is the network found.</summary>
        /// <summary>
        /// Where in the 72 kHz baseband the TETRA carrier sits: the power spectrum is averaged and the 18 kHz wide stretch holding the most power is taken (a TETRA signal is a flat 18 kHz band).
        /// A dongle with a crystal error puts the carrier many kHz away from the raster frequency it was asked for; trying only the nearest shifts missed it.
        /// </summary>
        public static int EstimateOffsetHz(float[] bi, float[] bq)
        {
            const int n = 1024; var fft = new SDRCrew.Web.Services.Ftx.MixedFft(n); var psd = new double[n];
            var inp = new System.Numerics.Complex[n]; var outp = new System.Numerics.Complex[n]; var cnt = 0;
            for (var start = 0; start + n <= bi.Length; start += n / 2)
            {
                for (var k = 0; k < n; k++) { var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (k + 0.5) / n); inp[k] = new System.Numerics.Complex(bi[start + k] * w, bq[start + k] * w); }
                fft.Forward(inp, outp);
                for (var k = 0; k < n; k++) psd[k] += outp[k].Real * outp[k].Real + outp[k].Imaginary * outp[k].Imaginary;
                cnt++;
            }
            if (cnt == 0) return 0;
            var binHz = (double)TetraFrontEnd.OutputRateHz / n; var width = (int)(18000 / binHz); double best = -1; var bestCentre = 0;
            for (var c = -n / 2 + width / 2; c < n / 2 - width / 2; c++)
            {
                double sum = 0; for (var d = -width / 2; d <= width / 2; d++) sum += psd[((c + d) % n + n) % n];
                if (sum > best) { best = sum; bestCentre = c; }
            }
            return (int)Math.Round(bestCentre * binHz);
        }

        public static int? FindShift(float[] bi, float[] bq, out TetraSyncPdu? sync, out long syncBlocks) => FindShift(bi, bq, out sync, out syncBlocks, out _);

        /// <summary>As above; <paramref name="airEncryption"/> says whether the cell announces air interface encryption in its SYSINFO broadcast (null = no SYSINFO
        /// read in this capture).</summary>
        public static int? FindShift(float[] bi, float[] bq, out TetraSyncPdu? sync, out long syncBlocks, out bool? airEncryption)
        {
            airEncryption = null;
            var est = EstimateOffsetHz(bi, bq); var tried = new HashSet<int>();
            var order = new List<int> { est, est + 1500, est - 1500, est + 3000, est - 3000 };
            order.AddRange(Shifts); foreach (var extra in new[] { 9000, -9000, 12000, -12000, 15000, -15000 }) order.Add(extra);
            foreach (var shift in order)
            {
                if (Math.Abs(shift) > 20000 || !tried.Add(shift)) continue;
                var rx = new TetraReceiver(TetraFrontEnd.OutputRateHz, tryMirrored: false);
                var ri = new float[bi.Length]; var rq = new float[bi.Length];
                var w = 2 * Math.PI * shift / TetraFrontEnd.OutputRateHz;
                for (var k = 0; k < ri.Length; k++)
                {
                    var c = (float)Math.Cos(w * k); var s = (float)Math.Sin(w * k);       // brings a carrier at +shift to zero
                    ri[k] = bi[k] * c + bq[k] * s; rq[k] = bq[k] * c - bi[k] * s;
                }
                rx.Process(ri, rq);
                if (rx.SyncBlocks > 0 || rx.Sync != null)
                {
                    sync = rx.Sync; syncBlocks = Math.Max(rx.SyncBlocks, 1);
                    if (rx.Sysinfo == null) { rx.LockNow(); rx.Process(ri, rq); }
                    airEncryption = rx.Sysinfo?.AirInterfaceEncryption;
                    return shift;
                }
            }
            sync = null; syncBlocks = 0; return null;
        }
    }
}
