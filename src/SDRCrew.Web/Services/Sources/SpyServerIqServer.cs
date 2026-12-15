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
    /// A SpyServer on the network (Airspy One / HF+ or RTL-SDR shared by someone, or your own) offered to the modules like a local dongle: a local rtl_tcp port.
    /// A module's commands become SpyServer settings (frequency; the sample rate picks the decimation stage with the smallest rate that is not lower, then the
    /// stream is resampled to exactly the wanted rate; gain is scaled onto the server's gain index when the server lets us control it). The server is only connected
    /// while a module is using it, so a server with one slot is free again as soon as the tab is closed.
    /// </summary>
    internal sealed class SpyServerIqServer : IRtlServer
    {
        private const float TargetRms = 0.07f;
        private readonly string _host; private readonly int _port; private readonly string _label;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _lifetime = new();
        private Task _acceptLoop = Task.CompletedTask;
        private volatile bool _disposed;
        public int Port { get; }
        public bool IsAlive => !_disposed;
        public HubReading? Reading => null;
        public string Description { get; private set; } = "";

        private SpyServerIqServer(string host, int port, string label)
        {
            _host = host; _port = port; _label = label;
            _listener = new TcpListener(IPAddress.Loopback, 0); _listener.Start(4);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        /// <summary>Checks that a SpyServer answers (hello and device description) before offering it; the connection is closed again.</summary>
        public static async Task<SpyServerIqServer> OpenAsync(string host, int port, string label)
        {
            using (var probe = new SpyServerClient())
            {
                await probe.ConnectAsync(host, port);
                var i = probe.Info!;
                var s0 = new SpyServerIqServer(host, port, label) { Description = $"{i.TypeName}, {i.MaximumSampleRate / 1e6:0.###} MS/s, {i.MinimumFrequency / 1e6:0.###}-{i.MaximumFrequency / 1e6:0.###} MHz" };
                s0._acceptLoop = Task.Run(s0.AcceptLoopAsync);
                AppLog.Write("SpyServer", $"{label}: {s0.Description}");
                return s0;
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_lifetime.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { break; }
                try { await ServeAsync(client); }
                catch (Exception ex) { AppLog.Write("SpyServer", ex.Message); }
                finally { try { client.Dispose(); } catch { } }
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            client.NoDelay = true; var stream = client.GetStream();
            using var spy = new SpyServerClient();
            await spy.ConnectAsync(_host, _port);
            var info = spy.Info!;
            long freq = Math.Clamp(100_000_000L, info.MinimumFrequency, Math.Max(info.MinimumFrequency, info.MaximumFrequency)); double wanted = 2_048_000;
            var header = new byte[12]; header[0] = (byte)'R'; header[1] = (byte)'T'; header[2] = (byte)'L'; header[3] = (byte)'0'; header[7] = 5; header[11] = (byte)Math.Min(255, SpectrumEngine.TunerGainStepsTenthsDb.Length);
            await stream.WriteAsync(header);

            var gate = new object(); IqResampler? resampler = null; double inRate = 0, outRate = 0; float scale = 0; float[] rs = Array.Empty<float>(); byte[] outBuf = new byte[8192]; var failed = false;
            int StageFor(double want)
            {
                var best = (int)info.MinimumIQDecimation;
                for (var s = (int)info.MinimumIQDecimation; s <= (int)info.DecimationStageCount; s++) if (info.RateOfStage(s) >= want * 0.999) best = s;
                return best;
            }
            void Apply()
            {
                var st = StageFor(wanted); inRate = info.RateOfStage(st); outRate = wanted;
                resampler = Math.Abs(inRate - outRate) > 1 ? new IqResampler(inRate, outRate) : null;
                if (spy.Stage != st) spy.SetStage(st);
            }
            spy.Iq += (f, n) =>
            {
                lock (gate)
                {
                    if (failed) return;
                    try
                    {
                        float[] src = f; var count = n;
                        if (resampler != null) { var need = 2 * resampler.MaxOutput(n) + 16; if (rs.Length < need) rs = new float[need]; count = resampler.Process(f, n, rs); src = rs; }
                        if (count == 0) return; if (outBuf.Length < 2 * count) outBuf = new byte[2 * count];
                        Quantize(src, count, outBuf, ref scale); stream.Write(outBuf, 0, 2 * count);
                    }
                    catch (Exception) { failed = true; }
                }
            };
            lock (gate) Apply();
            spy.Start(1, StageFor(wanted), freq, -1);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); var token = cts.Token;
            spy.Closed += _ => { try { cts.Cancel(); } catch { } };
            var cmd = new byte[5];
            try
            {
                while (!token.IsCancellationRequested && !failed)
                {
                    var got = 0;
                    while (got < 5) { var n = await stream.ReadAsync(cmd.AsMemory(got, 5 - got), token); if (n == 0) throw new EndOfStreamException(); got += n; }
                    var p = ((uint)cmd[1] << 24) | ((uint)cmd[2] << 16) | ((uint)cmd[3] << 8) | cmd[4];
                    switch (cmd[0])
                    {
                        case 0x01: freq = p; spy.SetFrequency(freq); break;
                        case 0x02: if (p > 0) { lock (gate) { wanted = p; Apply(); } } break;
                        case 0x04: // manual gain in tenths of a dB, scaled onto the server's index (an RTL tuner tops out near 50 dB)
                            if (info.MaximumGainIndex > 0) spy.SetGainIndex((int)Math.Clamp(Math.Round(p / 496.0 * info.MaximumGainIndex), 0, info.MaximumGainIndex)); break;
                    }
                }
            }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            finally { cts.Cancel(); spy.Stop(); }
        }

        private static void Quantize(float[] x, int count, byte[] dst, ref float scale)
        {
            double sum = 0; for (var i = 0; i < 2 * count; i++) sum += x[i] * x[i];
            var rms = (float)Math.Sqrt(sum / (2 * count)) + 1e-9f; var wanted = Math.Min(TargetRms / rms, 4000f);
            if (scale == 0) scale = wanted; else if (wanted < scale) scale = Math.Max(wanted, scale * 0.5f); else scale += (wanted - scale) * 0.02f;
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
