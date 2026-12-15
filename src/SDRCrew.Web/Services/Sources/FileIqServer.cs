using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Soapy;

namespace SDRCrew.Web.Services.Sources
{
    /// <summary>
    /// A recording of IQ (cu8, cs8, cs16, cf32 or a SigMF) offered to the modules as if it were a dongle, at its real speed. Tuning works on the
    /// recording's own band: asking for a frequency moves the signals digitally (a module that tunes 100 kHz below a signal finds it 100 kHz
    /// above its centre), and the rate the module wants is made from the recording's (resampled). At the end the file starts again.
    /// </summary>
    internal sealed class FileIqServer : IRtlServer
    {
        private const float TargetRms = 0.07f;
        private readonly ExtraSource _src;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _lifetime = new();
        private Task _acceptLoop = Task.CompletedTask;
        private volatile bool _disposed;
        private readonly object _cmdLock = new();
        private long _freqHz;
        private double _wantedRate;
        private volatile bool _rateChanged;

        public int Port { get; }
        public bool IsAlive => !_disposed;
        public HubReading? Reading => null;

        private FileIqServer(ExtraSource src)
        {
            _src = src;
            _freqHz = (long)(src.CenterMHz * 1e6); _wantedRate = src.SampleRate;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(4);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public static FileIqServer Open(ExtraSource src)
        {
            if (!File.Exists(src.Path)) throw new FileNotFoundException(Loc.T("File non trovato: ", "File not found: ") + src.Path);
            if (src.SampleRate < 1000) throw new InvalidOperationException(Loc.T("Frequenza di campionamento del file non valida.", "Invalid sample rate of the file."));
            var s = new FileIqServer(src);
            s._acceptLoop = Task.Run(s.AcceptLoopAsync);
            AppLog.Write("File", $"{src.Name}: {src.Format} a {src.SampleRate / 1e6:0.###} MS/s, centro {src.CenterMHz:0.###} MHz");
            return s;
        }

        private static int BytesPerSample(string fmt) => fmt switch { "cu8" or "cs8" => 2, "cs16" => 4, "cf32" => 8, _ => 2 };

        private async Task AcceptLoopAsync()
        {
            while (!_lifetime.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { break; }
                try { await ServeAsync(client); }
                catch (Exception ex) { AppLog.Write("File", ex.Message); }
                finally { try { client.Dispose(); } catch { } }
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            lock (_cmdLock) { _freqHz = (long)(_src.CenterMHz * 1e6); _wantedRate = _src.SampleRate; _rateChanged = false; }
            var header = new byte[12]; header[0] = (byte)'R'; header[1] = (byte)'T'; header[2] = (byte)'L'; header[3] = (byte)'0';
            header[7] = 5; header[11] = (byte)Math.Min(255, SpectrumEngine.TunerGainStepsTenthsDb.Length);
            await stream.WriteAsync(header);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var token = cts.Token;
            var stream1 = Task.Run(() => StreamLoop(stream, token));
            var cmd = new byte[5];
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var got = 0;
                    while (got < 5) { var n = await stream.ReadAsync(cmd.AsMemory(got, 5 - got), token); if (n == 0) throw new EndOfStreamException(); got += n; }
                    var p = ((uint)cmd[1] << 24) | ((uint)cmd[2] << 16) | ((uint)cmd[3] << 8) | cmd[4];
                    lock (_cmdLock)
                    {
                        if (cmd[0] == 0x01) _freqHz = p;
                        else if (cmd[0] == 0x02 && p > 0) { _wantedRate = p; _rateChanged = true; }
                    }
                }
            }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            finally { cts.Cancel(); try { await stream1; } catch { } }
        }

        private void StreamLoop(NetworkStream stream, CancellationToken token)
        {
            var bps = BytesPerSample(_src.Format);
            var fileRate = _src.SampleRate; var fileCenter = _src.CenterMHz * 1e6;
            var chunkSamples = (int)Math.Clamp(fileRate / 20, 4096, 262144);          // ~50 ms
            var raw = new byte[chunkSamples * bps]; var f32 = new float[chunkSamples * 2];
            float[] rs = Array.Empty<float>(); byte[] outBuf = new byte[8];
            IqResampler? resampler = null; double outRate = 0; float scale = 0;
            double phase = 0; var clock = System.Diagnostics.Stopwatch.StartNew(); long sent = 0;
            var fs = new FileStream(_src.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    long freq; double wanted;
                    lock (_cmdLock) { freq = _freqHz; wanted = _wantedRate; if (_rateChanged) { _rateChanged = false; resampler = null; outRate = 0; clock.Restart(); sent = 0; } }
                    if (outRate != wanted)
                    {
                        outRate = wanted;
                        resampler = Math.Abs(outRate - fileRate) > 1 ? new IqResampler(fileRate, outRate) : null;
                        rs = new float[2 * (resampler?.MaxOutput(chunkSamples) ?? chunkSamples) + 16];
                        clock.Restart(); sent = 0;
                    }
                    var read = 0;
                    while (read < raw.Length)
                    {
                        var n = fs.Read(raw, read, raw.Length - read);
                        if (n == 0) { if (!_src.Loop) return; fs.Position = 0; phase = 0; continue; }
                        read += n;
                    }
                    var cnt = read / bps;
                    ToFloat(raw, cnt, f32);
                    // the signals as the module expects them: the file's own centre moved to the frequency the module asked for
                    var shift = fileCenter - freq;
                    if (Math.Abs(shift) > 1)
                    {
                        var w = 2 * Math.PI * shift / fileRate; double cr, ci;
                        for (var i = 0; i < cnt; i++)
                        {
                            cr = Math.Cos(phase); ci = Math.Sin(phase);
                            var re = f32[2 * i]; var im = f32[2 * i + 1];
                            f32[2 * i] = (float)(re * cr - im * ci); f32[2 * i + 1] = (float)(re * ci + im * cr);
                            phase += w;
                        }
                        phase %= 2 * Math.PI;
                    }
                    float[] src = f32; var count = cnt;
                    if (resampler != null) { count = resampler.Process(f32, cnt, rs); src = rs; }
                    if (count == 0) continue;
                    if (outBuf.Length < 2 * count) outBuf = new byte[2 * count];
                    Quantize(src, count, outBuf, ref scale);
                    stream.Write(outBuf, 0, 2 * count);
                    sent += count;
                    // real time: not faster than the rate that was asked for
                    var due = sent / outRate; var ahead = due - clock.Elapsed.TotalSeconds;
                    if (ahead > 0.002) Thread.Sleep((int)(ahead * 1000));
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally { fs.Dispose(); }
        }

        private unsafe void ToFloat(byte[] raw, int count, float[] dst)
        {
            fixed (byte* p = raw)
            {
                switch (_src.Format)
                {
                    case "cu8": for (var i = 0; i < 2 * count; i++) dst[i] = (p[i] - 127.5f) / 127.5f; break;
                    case "cs8": { var s = (sbyte*)p; for (var i = 0; i < 2 * count; i++) dst[i] = s[i] / 128f; break; }
                    case "cs16": { var s = (short*)p; for (var i = 0; i < 2 * count; i++) dst[i] = s[i] / 32768f; break; }
                    default: { var f = (float*)p; for (var i = 0; i < 2 * count; i++) dst[i] = f[i]; break; }
                }
            }
        }

        // 8-bit unsigned output with a slow digital gain, as the Soapy server does
        private static void Quantize(float[] x, int count, byte[] dst, ref float scale)
        {
            double sum = 0;
            for (var i = 0; i < 2 * count; i++) sum += x[i] * x[i];
            var rms = (float)Math.Sqrt(sum / (2 * count)) + 1e-9f;
            var wanted = Math.Min(TargetRms / rms, 4000f);
            if (scale == 0) scale = wanted;
            else if (wanted < scale) scale = Math.Max(wanted, scale * 0.5f);
            else scale += (wanted - scale) * 0.02f;
            var k = 127.5f * scale;
            for (var i = 0; i < 2 * count; i++) { var v = 127.5f + k * x[i]; dst[i] = v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + 0.5f); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true; _lifetime.Cancel();
            try { _listener.Stop(); } catch { }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }
}
