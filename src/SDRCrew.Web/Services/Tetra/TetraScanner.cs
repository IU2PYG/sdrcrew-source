using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Tetra
{
    /// <param name="AirEncryption">What the cell announces about air interface encryption; null when the check did not read that broadcast.</param>
    public record TetraCandidate(long FrequencyHz, double LevelDb, bool? AirEncryption = null);

    /// <summary>
    /// Finds TETRA-shaped carriers (~15 kHz wide pi/4-DQPSK signals, on the standard 25 kHz TETRA raster) anywhere in
    /// the dongle's range, in two passes: a fast energy sweep (FFT over each 1.4 MHz capture, convolved with a 25 kHz
    /// window, compared to the segment's median noise floor) finds anything louder than the noise, then each survivor
    /// is briefly re-checked with the native TETRA receiver (valid synchronisation blocks) - the energy test alone cannot tell TETRA apart
    /// from any other narrowband VHF/UHF signal (analog FM, DMR, PMR, ...), so on a band with no actual TETRA traffic
    /// it would otherwise report plenty of "candidates" that are just ordinary RF energy. No assumption about which
    /// band is used: TETRA is deployed at 380-400 MHz for public safety in most of Europe, but also at other
    /// frequencies depending on country and operator - the caller picks the range.
    /// </summary>
    public static class TetraScanner
    {
        private const int CaptureRateHz = 1_800_000;
        private const int FftSize = 4096;
        private const double ChannelWidthHz = 25_000;
        private const double ThresholdDb = 8.0;
        // Real channel plans (TETRA or not) land on a round raster, not wherever the FFT bin happens to
        // peak - snapping each candidate here makes it a clean, dialable frequency instead of a jittery
        // one a few hundred Hz off (FftSize bin resolution is CaptureRateHz/FftSize =~ 439 Hz).
        private const double RasterHz = 12_500;
        // Confirmation pass: how long to listen at each energy candidate, and how many physical-layer
        // bursts tetra-rx must report in that window before the candidate is trusted. A real TETRA base
        // station transmits continuously, so this window easily catches dozens of bursts; anything else
        // the energy sweep flagged (FM, DMR, ...) never produces a single one, since tetra-demod's burst
        // sync simply never locks onto it.
        private static readonly TimeSpan ConfirmWindow = TimeSpan.FromSeconds(1.2);
        private const int MinBurstsToConfirm = 1;        // a base station sends one synchronisation burst per multiframe (1,02 s) and each carries a 16 bit CRC: one valid block in the 1,2 s window is proof enough

        public static async Task<List<TetraCandidate>> ScanAsync(int deviceIndex, long lowHz, long highHz, int gainTenthsDb, Action<string>? progress, CancellationToken ct, int ppmError = 0)
        {
            var found = new List<(long f, double db)>();

            // Energy sweep: its own connection, closed before the confirmation pass below opens the
            // demod/rx pair's own one - the dongle's rtl_tcp hub only ever serves one client at a time.
            // A dongle that drops off the USB bus in the middle of the sweep (seen live: "read_sync error -9", then the
            // tuner no longer answers) used to end the whole scan; now the step is repeated after the hub has reopened it.
            TcpClient? client = null; NetworkStream? stream = null;
            async Task ConnectAsync(bool afterLoss)
            {
                try { client?.Dispose(); } catch { }
                if (afterLoss) await Task.Delay(1500, ct);                    // the dongle needs a moment to show up again on the USB bus
                var port = await RtlTcpHub.Instance.EnsureAsync(deviceIndex);   // reopens the dongle if the hub saw it fail
                client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, ct);
                stream = client.GetStream();
                Send(stream, 0x02, CaptureRateHz);
                Send(stream, 0x03, 1);
                Send(stream, 0x04, (uint)Math.Max(0, gainTenthsDb));
                Send(stream, 0x05, unchecked((uint)ppmError));
            }

            await ConnectAsync(false);
            try
            {
                var step = (long)(CaptureRateHz * 0.8);
                var center = lowHz + CaptureRateHz / 2;
                var raw = new byte[CaptureRateHz / 2]; // 0.25 s discard while settling + reuse buffer size for capture chunks
                var capture = new byte[CaptureRateHz]; // ~0.56 s of IQ at this centre
                var losses = 0;

                while (center < highHz + CaptureRateHz / 2 && !ct.IsCancellationRequested)
                {
                    try
                    {
                        Send(stream!, 0x01, (uint)center);
                        await Task.Delay(220, ct);
                        await ReadExact(stream!, raw, raw.Length, ct);   // discard settle period
                        await ReadExact(stream!, capture, capture.Length, ct);
                        // a tuner whose PLL did not lock (or that is just recovering) gives a flat block: retune once and read again
                        if (IsFlat(capture))
                        {
                            Send(stream!, 0x01, (uint)(center + 100_000)); await Task.Delay(100, ct);
                            Send(stream!, 0x01, (uint)center); await Task.Delay(300, ct);
                            await ReadExact(stream!, raw, raw.Length, ct);
                            await ReadExact(stream!, capture, capture.Length, ct);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException && !ct.IsCancellationRequested)
                    {
                        if (ct.IsCancellationRequested) throw;
                        if (++losses > 3)
                            throw new InvalidOperationException(Loc.T("Il dongle si è scollegato più volte durante la scansione: controlla il cavo e la porta USB (meglio una porta diretta del computer, non un hub senza alimentazione).",
                                                                       "The dongle dropped off several times during the scan: check the cable and the USB port (a direct port of the computer is best, not an unpowered hub)."), ex);
                        progress?.Invoke(Loc.T($"Il dongle si è fermato ({ex.GetType().Name}): lo riapro e riprovo ({losses}/3)…", $"The dongle stopped ({ex.GetType().Name}): reopening it and retrying ({losses}/3)…"));
                        await ConnectAsync(true);
                        continue;                                    // the same step again
                    }

                    AnalyseBlock(capture, center, found);
                    progress?.Invoke(Loc.T($"Scansione: {center / 1e6:0.0} MHz", $"Scanning: {center / 1e6:0.0} MHz"));
                    center += step;
                }
                try { Send(stream!, 0x01, 100_000_000); } catch { }
            }
            finally { try { client?.Dispose(); } catch { } }

            // merge neighbours (same carrier spread across a few adjacent FFT bins), keep the strongest of each cluster.
            // This threshold tracks the boxcar smoothing width (ChannelWidthHz, ~25 kHz), not the final
            // 12.5 kHz output raster below - too narrow here and a single real carrier's energy plateau
            // gets cut into two separate "candidates" a few bins apart, both at ~the same level (a real
            // bug hit live: shrinking this to 10 kHz for the raster produced exactly that duplicate pair).
            found.Sort((a, b) => a.f.CompareTo(b.f));
            var merged = new List<TetraCandidate>();
            foreach (var (f, db) in found)
            {
                if (merged.Count > 0 && Math.Abs(f - merged[^1].FrequencyHz) < 20_000)
                {
                    if (db > merged[^1].LevelDb) merged[^1] = new TetraCandidate(f, db);
                }
                else merged.Add(new TetraCandidate(f, db));
            }

            // snap onto the 12.5 kHz raster, then re-merge: two clusters that only differ by sub-raster
            // jitter (e.g. the FFT bin landed on either side of a grid point) must not show up as two candidates.
            var byEnergy = merged
                .Select(c => c with { FrequencyHz = (long)Math.Round(c.FrequencyHz / RasterHz) * (long)RasterHz })
                .GroupBy(c => c.FrequencyHz)
                .Select(g => g.OrderByDescending(c => c.LevelDb).First())
                .OrderByDescending(c => c.LevelDb)
                .ToList();

            // Confirmation pass: energy alone cannot tell a TETRA carrier apart from any other signal that
            // happens to be loud enough - only keep candidates where the real decoder actually locks burst sync.
            var confirmed = new List<TetraCandidate>();
            foreach (var c in byEnergy)
            {
                if (ct.IsCancellationRequested) break;
                progress?.Invoke(Loc.T($"Verifica portante: {c.FrequencyHz / 1e6:0.0000} MHz…", $"Confirming carrier: {c.FrequencyHz / 1e6:0.0000} MHz…"));
                int bursts, shiftHz; bool? encrypted;
                try { (bursts, shiftHz, encrypted) = await CountBurstsAsync(c.FrequencyHz, deviceIndex, gainTenthsDb, ppmError, ct, progress); }
                catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException && !ct.IsCancellationRequested)
                {
                    // the dongle dropped while checking this one: give it a moment, the next EnsureAsync reopens it
                    progress?.Invoke(Loc.T($"{c.FrequencyHz / 1e6:0.0000} MHz: dongle fermo durante la verifica, proseguo…", $"{c.FrequencyHz / 1e6:0.0000} MHz: dongle stopped during the check, going on…"));
                    await Task.Delay(1500, ct);
                    continue;
                }
                var ok = bursts >= MinBurstsToConfirm;
                progress?.Invoke(ok
                    ? Loc.T($"{c.FrequencyHz / 1e6:0.0000} MHz: confermata ({bursts} burst)", $"{c.FrequencyHz / 1e6:0.0000} MHz: confirmed ({bursts} bursts)")
                    : Loc.T($"{c.FrequencyHz / 1e6:0.0000} MHz: scartata, non è TETRA ({bursts} burst)", $"{c.FrequencyHz / 1e6:0.0000} MHz: discarded, not TETRA ({bursts} bursts)"));
                // the receiver also locks on a carrier a channel away (it tolerates several kHz): the frequency at which it locked says where the carrier really is
                if (ok) confirmed.Add(c with { FrequencyHz = (long)Math.Round((c.FrequencyHz + shiftHz) / RasterHz) * (long)RasterHz, AirEncryption = encrypted });
            }
            // the same carrier found from two neighbouring raster points is one carrier: keep the strongest
            var distinct = new List<TetraCandidate>();
            foreach (var c in confirmed.OrderByDescending(x => x.LevelDb))
            {
                var same = distinct.FindIndex(d => Math.Abs(d.FrequencyHz - c.FrequencyHz) < 12_500);
                if (same < 0) distinct.Add(c);
                else if (distinct[same].AirEncryption == null) distinct[same] = distinct[same] with { AirEncryption = c.AirEncryption };
            }
            return distinct.OrderBy(x => x.FrequencyHz).ToList();
        }

        // Briefly listens at one frequency with the program's own TETRA receiver (Services/Tetra/Native) and counts the synchronisation blocks whose
        // check bits are correct (BSCH): random noise or any other signal never produces them, a real TETRA base station sends dozens a second.
        // Everything goes through ONE connection to the dongle's server and one short read: no other program to start, nothing that could keep the dongle busy.
        private static async Task<(int Blocks, int ShiftHz, bool? AirEncryption)> CountBurstsAsync(long freqHz, int deviceIndex, int gainTenthsDb, int ppmError, CancellationToken ct, Action<string>? progress = null)
        {
            var port = await RtlTcpHub.Instance.EnsureAsync(deviceIndex);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, ct);
            var stream = client.GetStream();
            Send(stream, 0x02, CaptureRateHz); Send(stream, 0x03, 1); Send(stream, 0x04, (uint)Math.Max(0, gainTenthsDb)); Send(stream, 0x05, unchecked((uint)ppmError));
            Send(stream, 0x01, (uint)(freqHz - 500_000));                       // tuned 500 kHz below the carrier, as the receiver expects
            await Task.Delay(300, ct);
            var raw = new byte[CaptureRateHz / 2]; await ReadExact(stream, raw, raw.Length, ct);   // discard: the tuner settles
            var capture = new byte[(int)(CaptureRateHz * 2 * ConfirmWindow.TotalSeconds)];
            await ReadExact(stream, capture, capture.Length, ct);
            try { Send(stream, 0x01, 100_000_000); } catch { }

            // the candidate is on a 12,5 kHz grid but real carriers sit on a 6,25 kHz grid and the dongle has its own error: the channel is filtered and brought to
            // 72 kHz once, then tried with a few small frequency shifts (cheap at that rate)
            var (bi, bq) = Native.TetraAcquire.ToBaseband(capture, CaptureRateHz);
            var shift = Native.TetraAcquire.FindShift(bi, bq, out var sync, out var blocks, out var encryption);
            if (shift != null)
            {
                progress?.Invoke(Loc.T($"{freqHz / 1e6:0.0000} MHz: rete MCC {sync?.Mcc} MNC {sync?.Mnc}", $"{freqHz / 1e6:0.0000} MHz: network MCC {sync?.Mcc} MNC {sync?.Mnc}"));
                return ((int)blocks, shift.Value, encryption);
            }
            return (0, 0, null);
        }

        /// <summary>True when the block has no signal variation at all (all samples the same): the tuner is not delivering real data.</summary>
        private static bool IsFlat(byte[] iq)
        {
            var first = iq[0]; var differ = 0;
            for (var i = 1; i < iq.Length && differ < 64; i += 7) if (iq[i] != first) differ++;
            return differ < 8;
        }

        private static async Task PumpAsync(Stream from, Stream to, CancellationToken ct)
        {
            try { await from.CopyToAsync(to, 8192, ct); } catch { } finally { try { to.Close(); } catch { } }
        }

        private static void AnalyseBlock(byte[] iq, long centerHz, List<(long, double)> results)
        {
            var n = iq.Length / 2;
            var segs = n / FftSize;
            if (segs < 1) return;
            var psd = new double[FftSize];
            var re = new double[FftSize]; var im = new double[FftSize];
            var window = Hann(FftSize);

            for (var s = 0; s < segs; s++)
            {
                for (var i = 0; i < FftSize; i++)
                {
                    var idx = (s * FftSize + i) * 2;
                    re[i] = (iq[idx] - 127.5) * window[i];
                    im[i] = (iq[idx + 1] - 127.5) * window[i];
                }
                Fft(re, im);
                for (var i = 0; i < FftSize; i++)
                {
                    var k = (i + FftSize / 2) % FftSize; // fftshift
                    psd[k] += re[i] * re[i] + im[i] * im[i];
                }
            }

            var binHz = (double)CaptureRateHz / FftSize;
            var w = Math.Max(1, (int)(ChannelWidthHz / binHz));
            var smooth = BoxcarAvg(psd, w);
            var median = Median(smooth);
            if (median <= 0) return;

            for (var k = 0; k < FftSize; k++)
            {
                var freqOffset = (k - FftSize / 2) * binHz;
                if (Math.Abs(freqOffset) < 40_000 || Math.Abs(freqOffset) > CaptureRateHz * 0.36) continue; // skip DC spike and edges
                var db = 10 * Math.Log10(smooth[k] / median);
                if (db > ThresholdDb) results.Add((centerHz + (long)freqOffset, db));
            }
        }

        private static double[] Hann(int n)
        {
            var w = new double[n];
            for (var i = 0; i < n; i++) w[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
            return w;
        }

        private static double[] BoxcarAvg(double[] x, int w)
        {
            var n = x.Length;
            var cumsum = new double[n + 1];
            for (var i = 0; i < n; i++) cumsum[i + 1] = cumsum[i] + x[i];
            var o = new double[n];
            for (var i = 0; i < n; i++)
            {
                var a = Math.Max(0, i - w / 2); var b = Math.Min(n, i + w / 2 + 1);
                o[i] = (cumsum[b] - cumsum[a]) / (b - a);
            }
            return o;
        }

        private static double Median(double[] x)
        {
            var copy = (double[])x.Clone();
            Array.Sort(copy);
            return copy[copy.Length / 2];
        }

        // Iterative radix-2 Cooley-Tukey, in place (FftSize is a power of two).
        private static void Fft(double[] re, double[] im)
        {
            var n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                var bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
            }
            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = -2 * Math.PI / len;
                var wr = Math.Cos(ang); var wi = Math.Sin(ang);
                for (var i = 0; i < n; i += len)
                {
                    double cwr = 1, cwi = 0;
                    for (var k = 0; k < len / 2; k++)
                    {
                        var ur = re[i + k]; var ui = im[i + k];
                        var vr = re[i + k + len / 2] * cwr - im[i + k + len / 2] * cwi;
                        var vi = re[i + k + len / 2] * cwi + im[i + k + len / 2] * cwr;
                        re[i + k] = ur + vr; im[i + k] = ui + vi;
                        re[i + k + len / 2] = ur - vr; im[i + k + len / 2] = ui - vi;
                        var nwr = cwr * wr - cwi * wi; cwi = cwr * wi + cwi * wr; cwr = nwr;
                    }
                }
            }
        }

        private static void Send(NetworkStream s, byte cmd, uint param)
        {
            var b = new byte[5];
            b[0] = cmd; b[1] = (byte)(param >> 24); b[2] = (byte)(param >> 16); b[3] = (byte)(param >> 8); b[4] = (byte)param;
            s.Write(b, 0, 5);
        }

        private static async Task ReadExact(NetworkStream s, byte[] buf, int count, CancellationToken ct)
        {
            var off = 0;
            while (off < count)
            {
                var n = await s.ReadAsync(buf.AsMemory(off, count - off), ct);
                if (n == 0) throw new IOException("rtl_tcp closed the connection");
                off += n;
            }
        }
    }
}
