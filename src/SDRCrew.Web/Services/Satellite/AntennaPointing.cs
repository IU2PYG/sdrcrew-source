using System;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>How strong the strongest carrier is: dB above the median of the spectrum, and where it sits from the tuned frequency.</summary>
    public readonly record struct SignalReading(double Db, double OffsetHz);

    /// <summary>The signal meter used to point an antenna: a relative figure (higher is better), not a calibrated level or a C/N0.</summary>
    public static class AntennaPointing
    {
        private const int N = 4096;

        public static SignalReading Measure(ReadOnlySpan<byte> cu8, int sampleRate)
        {
            var power = new double[N]; var re = new double[N]; var im = new double[N]; var blocks = 0;
            for (var at = 0; at + 2 * N <= cu8.Length; at += 2 * N, blocks++)
            {
                for (var i = 0; i < N; i++)
                {
                    var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N);
                    re[i] = (cu8[at + 2 * i] - 127.5) * w; im[i] = (cu8[at + 2 * i + 1] - 127.5) * w;
                }
                SatIqPostDecoder.Fft(re, im);
                for (var i = 0; i < N; i++) power[i] += re[i] * re[i] + im[i] * im[i];
            }
            if (blocks == 0) return default;
            var median = power.OrderBy(x => x).ElementAt(N / 2) + 1e-9;
            double best = 0; var bin = 0;
            for (var k = -N * 45 / 100; k <= N * 45 / 100; k++)
            {
                if (Math.Abs(k) <= 8) continue;                       // the receiver's own spike at the centre
                var p = (power[(k - 1 + N) % N] + power[(k + N) % N] + power[(k + 1 + N) % N]) / 3;
                if (p > best) { best = p; bin = k; }
            }
            return new SignalReading(10 * Math.Log10(Math.Max(best, 1e-9) / median), bin * (double)sampleRate / N);
        }

        public static string CompassPoint(double azimuth)
        {
            string[] names = { "N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", Loc.T("SSO", "SSW"), Loc.T("SO", "SW"), Loc.T("OSO", "WSW"), Loc.T("O", "W"), Loc.T("ONO", "WNW"), Loc.T("NO", "NW"), Loc.T("NNO", "NNW") };
            return names[(int)Math.Round((azimuth % 360 + 360) % 360 / 22.5) % 16];
        }
    }
}
