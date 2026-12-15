using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Soapy;

namespace SDRCrew.Web.Services.Perseus
{
    // A rtl_tcp-compatible server on top of libperseus-sdr, like SdrplayServer and SoapySdrServer: every module of the app connects as to a dongle.
    // The receiver runs at the nearest rate it has (48 kS/s .. 2 MS/s, the FPGA images inside the library), the 24-bit I/Q is resampled to the rate the
    // module asked for and sent as 8 bit with a slow digital gain. The DDC tunes the whole range of the receiver (10 kHz - 40 MHz) by itself,
    // with the preselector filters following. Written without a Perseus at hand: checked against a stand-in libperseus-sdr.dll.
    internal sealed class PerseusServer : IRtlServer
    {
        private const int DefaultSampleRate = 2_048_000;
        private static readonly int[] HwRates = { 48_000, 95_000, 96_000, 125_000, 192_000, 250_000, 500_000, 1_000_000, 1_600_000, 2_000_000 };

        private readonly string _label;
        private IntPtr _dev;
        private readonly TcpListener _listener;
        private readonly object _cmdLock = new();
        private readonly CancellationTokenSource _lifetime = new();
        private Task _acceptLoop = Task.CompletedTask;
        private volatile TcpClient? _currentClient;
        private volatile bool _deviceFailed;
        private bool _disposed;
        private readonly bool _swapIq;
        private volatile bool _wide;

        private long _freqHz = 7_100_000;
        private double _targetRate = DefaultSampleRate;
        private bool _gainAuto = true;
        private int _gainTenths;
        private volatile bool _rateChanged;
        private volatile bool _streaming;
        private int _attenuation = -1;

        private readonly HubLevelMeter _meter = new();
        private Channel<float[]>? _queue;
        private PerseusNative.InputCallback? _cb;

        public int Port { get; }
        public bool IsAlive => !_disposed && !_deviceFailed;
        public HubReading? Reading => _meter.Reading;

        private PerseusServer(string label, IntPtr dev, bool swapIq)
        {
            _label = label; _dev = dev; _swapIq = swapIq; _meter.DiagLabel = label;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(4);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        /// <summary>True if the library is there and sees a Perseus on the USB bus (the receiver is not opened).</summary>
        public static bool IsPresent() => PerseusNative.Count() > 0;

        public static PerseusServer Open(bool swapIq)
        {
            var dev = PerseusNative.Open(out var error, out var serial);
            if (dev == IntPtr.Zero) throw new InvalidOperationException(error);
            var label = "Perseus" + (serial > 0 ? " " + serial : "");
            var server = new PerseusServer(label, dev, swapIq);
            server._acceptLoop = Task.Run(server.AcceptLoopAsync);
            Console.WriteLine($"[perseus] {label} aperto, server rtl_tcp interno su 127.0.0.1:{server.Port}");
            AppLog.Write("Perseus", $"{label} aperto (libperseus-sdr)");
            return server;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_lifetime.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { break; }
                try { await ServeClientAsync(client); }
                catch (Exception ex) { Console.WriteLine($"[perseus] client error: {ex.GetType().Name}: {ex.Message}"); }
                finally { try { client.Dispose(); } catch { } _currentClient = null; }
            }
        }

        private async Task ServeClientAsync(TcpClient client)
        {
            _currentClient = client;
            client.NoDelay = true;
            var stream = client.GetStream();
            lock (_cmdLock)
            {
                _targetRate = DefaultSampleRate; _gainAuto = true; _gainTenths = 0; _rateChanged = false;
                _wide = false;                                     // every client starts with 8 bit samples: only the ones that ask for 16 bit get them (a flag left by the last client broke AIS, VDL2 and the others)
                _meter.SampleRate = DefaultSampleRate; _meter.GainAuto = true; _meter.DirectSampling = 0;
            }
            var header = new byte[12];
            header[0] = (byte)'R'; header[1] = (byte)'T'; header[2] = (byte)'L'; header[3] = (byte)'0';
            WriteBe32(header, 4, 5); WriteBe32(header, 8, (uint)SpectrumEngine.TunerGainStepsTenthsDb.Length);
            await stream.WriteAsync(header, 0, header.Length);

            using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var token = clientCts.Token;
            var streamDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                try { StreamLoop(stream, token); }
                catch (Exception ex) { Console.WriteLine($"[perseus] stream: {ex.GetType().Name}: {ex.Message}"); AppLog.Write("Perseus", "flusso: " + ex.Message); _deviceFailed = true; }
                finally { streamDone.TrySetResult(true); }
            }) { IsBackground = true, Name = "perseus-stream" };
            worker.Start();

            var cmdBuf = new byte[5];
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var got = 0;
                    while (got < 5)
                    {
                        var n = await stream.ReadAsync(cmdBuf.AsMemory(got, 5 - got), token);
                        if (n == 0) throw new EndOfStreamException();
                        got += n;
                    }
                    ApplyCommand(cmdBuf[0], ReadBe32(cmdBuf, 1));
                }
            }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
            finally
            {
                clientCts.Cancel();
                await streamDone.Task;
            }
        }

        private void ApplyCommand(byte cmd, uint param)
        {
            lock (_cmdLock)
            {
                switch (cmd)
                {
                    case IqWide.Command: _wide = param != 0; break;          // 16-bit samples instead of 8 (the client asks for them: see IqWide)
                    case 0x01: _freqHz = param; _meter.CenterHz = param; ApplyFrequency(); break;
                    case 0x02: _targetRate = param; _meter.SampleRate = (int)param; _rateChanged = true; break;
                    case 0x03: _gainAuto = param == 0; _meter.GainAuto = _gainAuto; ApplyGain(); break;
                    case 0x04: _gainTenths = (int)param; _meter.GainTenthsDb = (int)param; ApplyGain(); break;
                    case 0x0D:
                        {
                            var steps = SpectrumEngine.TunerGainStepsTenthsDb;
                            if (param < (uint)steps.Length) { _gainTenths = steps[param]; _meter.GainTenthsDb = _gainTenths; ApplyGain(); }
                            break;
                        }
                    // ppm, direct sampling, bias tee and the other RTL-SDR commands do not apply here
                }
            }
        }

        private void ApplyFrequency()
        {
            if (!_streaming) return;
            var rc = PerseusNative.SetFrequency(_dev, _freqHz, true);
            if (rc < 0) AppLog.Write("Perseus", $"{_label}: frequenza {_freqHz} rifiutata: {PerseusNative.LastError()}");
        }

        // The RTL-SDR gain scale (0 .. 49.6 dB) is spread over the attenuator of the Perseus (0, 10, 20, 30 dB); auto = no attenuation.
        private void ApplyGain()
        {
            var top = SpectrumEngine.TunerGainStepsTenthsDb[^1];
            var frac = _gainAuto ? 1.0 : Math.Clamp(_gainTenths / (double)top, 0, 1);
            var att = frac > 0.75 ? 0 : frac > 0.5 ? 10 : frac > 0.25 ? 20 : 30;
            if (att == _attenuation || !_streaming) { return; }
            _attenuation = att;
            var rc = PerseusNative.SetAttenuator(_dev, att);
            if (rc < 0) AppLog.Write("Perseus", $"{_label}: attenuatore {att} dB rifiutato: {PerseusNative.LastError()}");
        }

        /// <summary>The nearest receiver rate that is not lower than the wanted one (or the highest).</summary>
        private static int ChooseHardwareRate(double wanted)
        {
            var rates = PerseusNative.Rates is { Length: > 0 } fromDevice ? fromDevice : HwRates;
            foreach (var r in rates) if (r >= wanted - 1) return r;
            return rates[^1];
        }

        private void OnData(float[] block)
        {
            _queue?.Writer.TryWrite(block);
        }

        private unsafe int Callback(IntPtr buf, int size, IntPtr extra)
        {
            var n = size / 6;                                        // 24-bit I then 24-bit Q, little endian
            if (n <= 0) return 0;
            var f = new float[2 * n];
            var p = (byte*)buf;
            for (var i = 0; i < n; i++)
            {
                var a = (p[6 * i] << 8) | (p[6 * i + 1] << 16) | (p[6 * i + 2] << 24);
                var b = (p[6 * i + 3] << 8) | (p[6 * i + 4] << 16) | (p[6 * i + 5] << 24);
                var iv = (a >> 8) / 8388608f; var qv = (b >> 8) / 8388608f;
                if (_swapIq) { f[2 * i] = qv; f[2 * i + 1] = iv; } else { f[2 * i] = iv; f[2 * i + 1] = qv; }
            }
            OnData(f);
            return 0;
        }

        private bool StartStream(int hwRate)
        {
            _attenuation = -1;
            var rc = PerseusNative.SetRate(_dev, hwRate);
            if (rc < 0) { AppLog.Write("Perseus", $"{_label}: velocità {hwRate} rifiutata: {PerseusNative.LastError()}"); return false; }
            PerseusNative.SetAdc(_dev, true, false);                 // dither on, preamplifier off
            _queue = Channel.CreateBounded<float[]>(new BoundedChannelOptions(128) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropWrite });
            _cb = Callback;
            _streaming = true;                                       // from here on tuner commands go straight to the receiver
            lock (_cmdLock) { ApplyFrequency(); ApplyGain(); }
            rc = PerseusNative.Start(_dev, _cb);
            if (rc < 0) { _streaming = false; AppLog.Write("Perseus", $"{_label}: avvio del flusso fallito: {PerseusNative.LastError()}"); return false; }
            return true;
        }

        private void StopStream()
        {
            if (!_streaming) return;
            _streaming = false;
            try { PerseusNative.Stop(_dev); } catch { }
            _queue?.Writer.TryComplete();
        }

        private void StreamLoop(NetworkStream stream, CancellationToken token)
        {
            IqResampler? resampler = null;
            var rs = Array.Empty<float>();
            float scale = 0, scaleWide = 0;
            var wideBuf = new byte[65536];
            long total = 0;

            int Reconfigure()
            {
                double target;
                lock (_cmdLock) { target = _targetRate; _rateChanged = false; }
                var hw = ChooseHardwareRate(target);
                resampler = Math.Abs(hw - target) > 1 ? new IqResampler(hw, target) : null;
                if (resampler != null) AppLog.Write("Perseus", $"{_label}: ricevitore a {hw / 1e3:0.###} kS/s, riportato a {target / 1e3:0.###} kS/s");
                return hw;
            }

            try
            {
                var hw = Reconfigure();
                if (!StartStream(hw)) { _deviceFailed = true; return; }
                var reader = _queue!.Reader;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var outBuf = new byte[65536];
                while (!token.IsCancellationRequested)
                {
                    if (_rateChanged)
                    {
                        var wantedHw = ChooseHardwareRate(_targetRate);
                        if (wantedHw == hw) Reconfigure();                     // same receiver rate: only the resampler changes
                        else
                        {
                            // another receiver rate means another FPGA image: the stream is stopped and started again
                            StopStream();
                            hw = Reconfigure();
                            scale = 0;
                            if (!StartStream(hw)) { _deviceFailed = true; break; }
                            reader = _queue!.Reader;
                        }
                    }
                    if (!reader.WaitToReadAsync(token).AsTask().Wait(200, token)) { if (_deviceFailed) break; continue; }
                    while (reader.TryRead(out var f))
                    {
                        var n = f.Length / 2;
                        float[] src = f; var count = n;
                        if (resampler != null)
                        {
                            var need = 2 * resampler.MaxOutput(n) + 16;
                            if (rs.Length < need) rs = new float[need];
                            count = resampler.Process(f, n, rs); src = rs;
                        }
                        if (count == 0) continue;
                        if (outBuf.Length < 2 * count) outBuf = new byte[2 * count];
                        SoapySdrServer.Quantize(src, count, outBuf, ref scale);          // 8 bits: the level meter, and the clients that read 8 bits
                        _meter.DigitalGainDb = 20 * Math.Log10(scale);
                        _meter.Feed(outBuf, 2 * count);
                        if (_wide)
                        {
                            if (wideBuf.Length < 4 * count) wideBuf = new byte[4 * count];
                            IqWide.ToInt16(src, count, wideBuf, ref scaleWide);
                            stream.Write(wideBuf, 0, 4 * count);
                            
                        }
                        else { stream.Write(outBuf, 0, 2 * count);  }
                        total += 2 * count;
                    }
                }
                if (clock.Elapsed.TotalSeconds > 1)
                    Console.WriteLine($"[perseus] sessione: {total / 1e6:F1} MB in {clock.Elapsed.TotalSeconds:F1}s");
            }
            catch (OperationCanceledException) { }
            catch (AggregateException ae) when (ae.InnerException is OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                StopStream();
                try { _currentClient?.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            try { _listener.Stop(); } catch { }
            try { _currentClient?.Dispose(); } catch { }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(3)); } catch { }
            StopStream();
            try { PerseusNative.Close(_dev); } catch { }
            Console.WriteLine("[perseus] ricevitore chiuso");
        }

        private static void WriteBe32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value >> 24); buf[offset + 1] = (byte)(value >> 16); buf[offset + 2] = (byte)(value >> 8); buf[offset + 3] = (byte)value;
        }

        private static uint ReadBe32(byte[] buf, int offset) =>
            ((uint)buf[offset] << 24) | ((uint)buf[offset + 1] << 16) | ((uint)buf[offset + 2] << 8) | buf[offset + 3];
    }
}
