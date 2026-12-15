using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // What RtlTcpHub keeps per dongle: something that listens on a local TCP port with the rtl_tcp protocol.
    internal interface IRtlServer : IDisposable
    {
        int Port { get; }
        bool IsAlive { get; }
        HubReading? Reading { get; }
    }

    // In-process replacement for rtl_tcp.exe: owns one open librtlsdr device handle for the whole
    // life of the app and serves it over the standard rtl_tcp protocol on a local port, one client
    // at a time. Every module (the C# engines, dsd-neo, ...) connects as a normal rtl_tcp client.
    //
    // Why not just keep PothosSDR's rtl_tcp.exe alive: it crashes (0xc0000005 inside libusb-1.0.dll,
    // seen in the Windows event log) when it restarts its async read for a second client. Here the
    // device is read with rtlsdr_read_sync only - there is no async transfer to cancel/restart - so
    // a client leaving is just "stop calling read_sync" and the next client is a retune on the same
    // open handle.
    internal sealed class RtlDeviceServer : IRtlServer
    {
        private const int ReadBlockBytes = 524288;
        // A block is read from the dongle in one go and handed on as a whole: 524288 bytes are 227 ms at 1.152 MS/s, so the narrow-band modules (digital voice, TETRA...)
        // received their samples, and played their voice, in bursts of a quarter of a second - heard as choppy audio. Blocks of about 32 ms keep the delivery regular.
        private int BlockBytes()
        {
            var rate = _meter.SampleRate;
            if (rate <= 0) return ReadBlockBytes;
            return Math.Clamp((int)(rate * 2 * 0.032) / 512 * 512, 16384, ReadBlockBytes);
        }
        private const int QueueBlocks = 128; // ~4 s of samples (blocks of ~32 ms)
        private const int DefaultSampleRate = 2_048_000;
        private static readonly bool DiagEnabled = Environment.GetEnvironmentVariable("SDRCREW_RTL_DIAG") == "1";

        private readonly int _index;
        private readonly IntPtr _dev;
        private readonly TcpListener _listener;
        private readonly object _cmdLock = new();
        private readonly CancellationTokenSource _lifetime = new();
        private Task _acceptLoop = Task.CompletedTask;
        private volatile TcpClient? _currentClient;
        private volatile bool _deviceFailed;
        private bool _asyncMode;
        private volatile System.Threading.Channels.ChannelWriter<(byte[] Buf, int Count)>? _sink;
        private readonly System.Collections.Concurrent.ConcurrentBag<byte[]> _pool = new();
        private long _asyncDropped;
        private RtlSdrNative.ReadAsyncCallback? _asyncCallback; // kept referenced for the native side
        private bool _disposed;
        private Sources.IqRing? _ring;
        /// <summary>Starts the "time machine" (see IqRing): the last <paramref name="minutes"/> minutes of what the dongle delivers are kept on disk.</summary>
        public void EnableRing(int minutes, string path)
        {
            _ring = new Sources.IqRing(path, minutes);
            _ring.Reset(DefaultSampleRate, 100_000_000);
        }
        public double RingSeconds => _ring?.SecondsAvailable ?? 0;
        public long SaveRing(double seconds, string path) => (_ring ?? throw new InvalidOperationException(Loc.T("La registrazione circolare è spenta (impostala nella scheda Sorgenti).", "The time machine is off (set it in the Sources tab)."))).Save(seconds, path);

        public int Port { get; }
        public bool IsAlive => !_disposed && !_deviceFailed;
        private readonly HubLevelMeter _meter = new();
        public HubReading? Reading => _meter.Reading;

        private RtlDeviceServer(int index, IntPtr dev)
        {
            _index = index;
            _dev = dev;
            _meter.DiagLabel = $"RTL-SDR #{index}";
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(4);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        // asyncMode: keep several USB transfers permanently in flight (rtlsdr_read_async) so there is never a gap between
        // reads. Only used in the helper process (RtlHubHost): async reading is never cancelled/restarted there - that
        // is the path that crashed libusb 1.0.24 in PothosSDR's rtl_tcp.exe - the process just exits when done.
        public static RtlDeviceServer Open(int index, bool asyncMode = false)
        {
            if (!RtlSdrNative.IsAvailable)
                throw new FileNotFoundException(Loc.T("rtlsdr.dll non trovata (installazione danneggiata? prova a reinstallare SDRCrew).", "rtlsdr.dll not found (damaged installation? Try reinstalling SDRCrew)."));

            // Right after the previous run of the app (or another tool) let go of the dongle, Windows can take a few
            // seconds before it can be opened again ("usb_open error -3"): retry instead of failing at once.
            IntPtr dev = IntPtr.Zero;
            var rc = -1;
            for (var attempt = 1; attempt <= 12; attempt++)
            {
                rc = RtlSdrNative.rtlsdr_open(out dev, (uint)index);
                if (rc >= 0 && dev != IntPtr.Zero) break;
                Console.WriteLine($"[rtl hub {index}] rtlsdr_open errore {rc} (tentativo {attempt}/12)");
                Thread.Sleep(1000);
            }
            if (rc < 0 || dev == IntPtr.Zero)
                throw new InvalidOperationException(Loc.T("Impossibile connettersi a rtl_tcp: dongle non disponibile o driver non WinUSB (vedi Zadig).", "Cannot connect to rtl_tcp: dongle not available or driver is not WinUSB (see Zadig)."));

            try { RtlSdrNative.rtlsdr_set_and_get_tuner_bandwidth(dev, 0, out _, 1); } catch { /* older librtlsdr */ }

            var server = new RtlDeviceServer(index, dev) { _asyncMode = asyncMode };
            server._acceptLoop = Task.Run(server.AcceptLoopAsync);
            if (asyncMode) server.StartAsyncReader();
            Console.WriteLine($"[rtl hub {index}] dongle aperto, server rtl_tcp interno su 127.0.0.1:{server.Port}");
            return server;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_lifetime.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { break; } // listener stopped

                try { await ServeClientAsync(client); }
                catch (Exception ex) { Console.WriteLine($"[rtl hub {_index}] client error: {ex.GetType().Name}: {ex.Message}"); }
                finally { try { client.Dispose(); } catch { } _currentClient = null; }
            }
        }

        private async Task ServeClientAsync(TcpClient client)
        {
            _currentClient = client;
            client.NoDelay = true;
            var stream = client.GetStream();

            // A previous client may have left direct sampling / AGC / offset tuning / manual gain /
            // ppm behind - every client starts from the same clean baseline.
            lock (_cmdLock)
            {
                RtlSdrNative.rtlsdr_set_direct_sampling(_dev, 0);
                RtlSdrNative.rtlsdr_set_offset_tuning(_dev, 0);
                RtlSdrNative.rtlsdr_set_agc_mode(_dev, 0);
                RtlSdrNative.rtlsdr_set_tuner_gain_mode(_dev, 0);
                RtlSdrNative.rtlsdr_set_freq_correction(_dev, 0);
                RtlSdrNative.rtlsdr_set_sample_rate(_dev, DefaultSampleRate);
                _meter.SampleRate = DefaultSampleRate; _meter.GainAuto = true; _meter.DirectSampling = 0;
            }

            // 12-byte dongle info header: "RTL0" + tuner type (be32) + gain count (be32).
            var header = new byte[12];
            header[0] = (byte)'R'; header[1] = (byte)'T'; header[2] = (byte)'L'; header[3] = (byte)'0';
            WriteBe32(header, 4, (uint)RtlSdrNative.rtlsdr_get_tuner_type(_dev));
            WriteBe32(header, 8, (uint)Math.Max(0, RtlSdrNative.GainCount(_dev)));
            await stream.WriteAsync(header, 0, header.Length);

            if (!_asyncMode) RtlSdrNative.rtlsdr_reset_buffer(_dev);

            using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var token = clientCts.Token;
            var streamDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var streamThread = new Thread(() =>
            {
                try { StreamLoop(stream, token); }
                finally { streamDone.TrySetResult(true); }
            }) { IsBackground = true, Name = $"rtl-hub-{_index}-stream" };
            streamThread.Start();

            // Commands come in on this same connection; EOF = the client is gone.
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
                // read_sync returns within a block's time once the flag is set. If the dongle is stuck in a USB transfer it never does:
                // waiting without a limit would stop this server from ever accepting another client, so after a few seconds the dongle is
                // declared lost and the hub reopens it on the next use.
                if (await Task.WhenAny(streamDone.Task, Task.Delay(5000)) != streamDone.Task)
                {
                    _deviceFailed = true;
                    Console.WriteLine($"[rtl hub {_index}] la lettura USB non finisce: dongle dichiarato perso, sara' riaperto");
                    DongleLossTracker.Report($"RTL-SDR {_index}");
                }
            }
        }

        // The USB reader and the socket writer are separate threads joined by a queue. rtlsdr_read_sync only
        // has a transfer in flight while it is running: the RTL2832U's on-chip FIFO holds about a millisecond
        // of samples, so every time the reader was late for the next call (a slow socket write, a GC pause, the
        // scheduler) the dongle silently dropped samples. That is invisible to FM audio but it breaks DAB's
        // frame-synchronous OFDM decoding (measured: frames arriving early by 700..27000 samples). Here the
        // reader does nothing but call read_sync back to back.
        private unsafe void StreamLoop(NetworkStream stream, CancellationToken token)
        {
            var queue = System.Threading.Channels.Channel.CreateBounded<(byte[] Buf, int Count)>(
                new System.Threading.Channels.BoundedChannelOptions(QueueBlocks) { SingleReader = true, SingleWriter = true, FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait });
            var pool = _pool;
            long dropped = 0;

            var writer = new Thread(() =>
            {
                long total = 0, windowBytes = 0;
                double maxWriteMs = 0;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var window = System.Diagnostics.Stopwatch.StartNew();
                var op = new System.Diagnostics.Stopwatch();
                try
                {
                    while (queue.Reader.WaitToReadAsync(token).AsTask().GetAwaiter().GetResult())
                    {
                        while (queue.Reader.TryRead(out var item))
                        {
                            op.Restart();
                            stream.Write(item.Buf, 0, item.Count);
                            _meter.Feed(item.Buf, item.Count);
                            _ring?.Write(item.Buf, item.Count);
                            maxWriteMs = Math.Max(maxWriteMs, op.Elapsed.TotalMilliseconds);
                            total += item.Count; windowBytes += item.Count;
                            pool.Add(item.Buf);
                            if (DiagEnabled && window.Elapsed.TotalSeconds >= 5)
                            {
                                Console.WriteLine($"[rtl hub {_index}] {windowBytes / window.Elapsed.TotalSeconds / 1e6:F3} MB/s, max write {maxWriteMs:F1} ms, queue {queue.Reader.Count} blocks, dropped so far {Volatile.Read(ref dropped)}");
                                window.Restart(); windowBytes = 0; maxWriteMs = 0;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                if (clock.Elapsed.TotalSeconds > 1)
                    Console.WriteLine($"[rtl hub {_index}] sessione: {total / 1e6:F1} MB in {clock.Elapsed.TotalSeconds:F1}s = {total / clock.Elapsed.TotalSeconds / 1e6:F2} MB/s, blocchi persi (client lento): {Volatile.Read(ref dropped)}");
                try { _currentClient?.Dispose(); } catch { } // the writer is gone: end the session
            }) { IsBackground = true, Name = $"rtl-hub-{_index}-write" };
            writer.Start();

            if (_asyncMode)
            {
                // the USB side is fed by the permanent async reader: just attach this client's queue to it
                _sink = queue.Writer;
                try { while (!token.IsCancellationRequested && IsAlive) Thread.Sleep(20); }
                finally { _sink = null; }
                queue.Writer.TryComplete();
                writer.Join(2000);
                return;
            }

            try { Thread.CurrentThread.Priority = ThreadPriority.Highest; } catch { }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double lastEnd = sw.Elapsed.TotalMilliseconds, lastPauseMs = 0;
            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            while (!token.IsCancellationRequested)
            {
                var blockBytes = BlockBytes();
                if (!pool.TryTake(out var buf) || buf.Length < blockBytes) buf = new byte[Math.Max(blockBytes, 65536)];
                int rc, n;
                var callAt = sw.Elapsed.TotalMilliseconds;
                if (DiagEnabled && callAt - lastEnd > 0.4)
                {
                    Console.WriteLine($"[rtl hub {_index}] gap between reads {callAt - lastEnd:F2} ms at t={callAt / 1000:F1}s (GC0 +{GC.CollectionCount(0) - gc0}, GC1 +{GC.CollectionCount(1) - gc1}, GC2 +{GC.CollectionCount(2) - gc2})");
                    gc0 = GC.CollectionCount(0); gc1 = GC.CollectionCount(1); gc2 = GC.CollectionCount(2);
                }
                fixed (byte* p = buf) { rc = RtlSdrNative.rtlsdr_read_sync(_dev, p, blockBytes, out n); }
                lastEnd = sw.Elapsed.TotalMilliseconds;
                if (DiagEnabled && lastEnd - callAt > 1000.0 * blockBytes / 4_096_000 + 2)
                    { var pause = GC.GetTotalPauseDuration().TotalMilliseconds; Console.WriteLine($"[rtl hub {_index}] slow read {lastEnd - callAt:F1} ms (expected {1000.0 * blockBytes / 4_096_000:F1}) at t={callAt / 1000:F1}s, GC pause since last report {pause - lastPauseMs:F1} ms, latency mode {System.Runtime.GCSettings.LatencyMode}"); lastPauseMs = pause; }
                if (rc < 0)
                {
                    _deviceFailed = true; // unplugged / USB error: hub will reopen on next use
                    Console.WriteLine($"[rtl hub {_index}] read_sync errore {rc}: dongle perso");
                    DongleLossTracker.Report($"RTL-SDR {_index}");
                    break;
                }
                if (n <= 0) { pool.Add(buf); continue; }
                if (!queue.Writer.TryWrite((buf, n)))
                {
                    // client not draining (writer stalled for ~QueueBlocks blocks): drop, never block the USB reader
                    Interlocked.Increment(ref dropped);
                    pool.Add(buf);
                }
            }
            queue.Writer.TryComplete();
            writer.Join(2000);
        }

        private unsafe void StartAsyncReader()
        {
            _asyncCallback = OnAsyncData;
            var thread = new Thread(() =>
            {
                RtlSdrNative.rtlsdr_set_sample_rate(_dev, DefaultSampleRate);
                RtlSdrNative.rtlsdr_reset_buffer(_dev);
                var rc = RtlSdrNative.rtlsdr_read_async(_dev, _asyncCallback, IntPtr.Zero, 0, (uint)ReadBlockBytes);
                _deviceFailed = true; // read_async only returns when the device is gone or something broke
                Console.WriteLine($"[rtl hub {_index}] read_async terminato ({rc}): dongle perso");
                if (!_disposed) DongleLossTracker.Report($"RTL-SDR {_index}");
            }) { IsBackground = true, Name = $"rtl-hub-{_index}-usb" };
            thread.Start();
        }

        // Runs on libusb's event thread: copy out and hand over, never block.
        private unsafe void OnAsyncData(byte* buf, uint len, IntPtr ctx)
        {
            var sink = _sink;
            if (sink == null || len == 0) return;
            if (!_pool.TryTake(out var b) || b.Length < len) b = new byte[Math.Max(ReadBlockBytes, (int)len)];
            System.Runtime.InteropServices.Marshal.Copy((IntPtr)buf, b, 0, (int)len);
            if (!sink.TryWrite((b, (int)len))) { Interlocked.Increment(ref _asyncDropped); _pool.Add(b); }
        }

        private unsafe void ApplyCommand(byte cmd, uint param)
        {
            lock (_cmdLock)
            {
                switch (cmd)
                {
                    case 0x01: _meter.CenterHz = param; RtlSdrNative.rtlsdr_set_center_freq(_dev, param); _ring?.Reset(_meter.SampleRate, _meter.CenterHz); break;
                    case 0x02: _meter.SampleRate = (int)param; RtlSdrNative.rtlsdr_set_sample_rate(_dev, param); _ring?.Reset(_meter.SampleRate, _meter.CenterHz); break;
                    case 0x03: _meter.GainAuto = param == 0; RtlSdrNative.rtlsdr_set_tuner_gain_mode(_dev, (int)param); break;
                    case 0x04: _meter.GainTenthsDb = (int)param; RtlSdrNative.rtlsdr_set_tuner_gain(_dev, (int)param); break;
                    case 0x05: RtlSdrNative.rtlsdr_set_freq_correction(_dev, (int)param); break;
                    case 0x08: RtlSdrNative.rtlsdr_set_agc_mode(_dev, (int)param); break;
                    case 0x09: _meter.DirectSampling = (int)param; RtlSdrNative.rtlsdr_set_direct_sampling(_dev, (int)param); break;
                    case 0x0A: RtlSdrNative.rtlsdr_set_offset_tuning(_dev, (int)param); break;
                    case 0x0D:
                        {
                            var count = RtlSdrNative.GainCount(_dev);
                            if (count > 0 && param < (uint)count)
                            {
                                var gains = new int[count];
                                fixed (int* g = gains) RtlSdrNative.rtlsdr_get_tuner_gains(_dev, g);
                                RtlSdrNative.rtlsdr_set_tuner_gain(_dev, gains[param]);
                            }
                            break;
                        }
                    case 0x0E: RtlSdrNative.rtlsdr_set_bias_tee(_dev, (int)param); break;
                    // 0x06 IF gain, 0x07 test mode, 0x0B/0x0C xtal: not needed by any module here.
                }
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
            // In async mode the transfers are still in flight: closing (or cancelling) them is the crashing path, so the
            // helper process simply exits and Windows releases the device.
            if (!_asyncMode) RtlSdrNative.rtlsdr_close(_dev);
            Console.WriteLine($"[rtl hub {_index}] dongle chiuso");
        }

        private static void WriteBe32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value >> 24);
            buf[offset + 1] = (byte)(value >> 16);
            buf[offset + 2] = (byte)(value >> 8);
            buf[offset + 3] = (byte)value;
        }

        private static uint ReadBe32(byte[] buf, int offset) =>
            ((uint)buf[offset] << 24) | ((uint)buf[offset + 1] << 16) | ((uint)buf[offset + 2] << 8) | buf[offset + 3];
    }
}
