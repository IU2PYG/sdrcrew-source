using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Soapy
{
    // A rtl_tcp-compatible server on top of SoapySDR, for the receivers that are not an RTL-SDR (Airspy, HackRF, SDRplay). It speaks the
    // same protocol as RtlDeviceServer, so every module of the app (spectrum, satellites, DAB, digital voice, SatDump live...) uses
    // such a receiver exactly like a dongle: it connects, sets frequency / sample rate / gain, and reads 8-bit IQ.
    //
    // What it adds on the way: the receiver is run at a rate it supports and the stream is resampled to the rate the module asked for
    // (an Airspy R2 only does 2.5 and 10 MS/s, the modules want 2.048); and because 8 bits cannot hold the 12-bit samples of an Airspy
    // at a fixed scale, the level is normalised with a slow digital gain (so the gain slider changes the signal-to-noise, not the
    // absolute level, and the S-meter is only indicative).
    //
    // Frequency correction (ppm) is ignored on purpose: the value in the settings belongs to an RTL-SDR's crystal, and these receivers
    // have an accurate reference. Written without the hardware at hand: tested with an RTL-SDR through SoapySDR's own rtlsdr module.
    internal sealed class SoapySdrServer : IRtlServer
    {
        private const int DefaultSampleRate = 2_048_000;
        private const int QueueBlocks = 32;
        private const float TargetRms = 0.07f;          // normalised level: ~9 LSB rms per component of the 8-bit output

        private readonly int _index;
        private readonly string _label;
        private readonly IntPtr _dev;
        private readonly TcpListener _listener;
        private readonly object _cmdLock = new();
        private readonly CancellationTokenSource _lifetime = new();
        private Task _acceptLoop = Task.CompletedTask;
        private volatile TcpClient? _currentClient;
        private volatile bool _deviceFailed;
        private bool _disposed;

        // tuner state, as the client set it
        private long _freqHz = 100_000_000;
        private double _targetRate = DefaultSampleRate;
        private bool _gainAuto = true;
        private volatile bool _wide;
        private int _gainTenths;
        private volatile bool _rateChanged;
        private bool _ppmLogged;

        private readonly HubLevelMeter _meter = new();
        public int Port { get; }
        public bool IsAlive => !_disposed && !_deviceFailed;
        public HubReading? Reading => _meter.Reading;

        private SoapySdrServer(int index, string label, IntPtr dev)
        {
            _index = index; _label = label; _dev = dev; _meter.DiagLabel = label;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(4);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            HackrfStages.Changed += OnStagesChanged;
        }

        public static SoapySdrServer Open(int index)
        {
            if (!SoapyNative.IsAvailable)
                throw new FileNotFoundException(Loc.T("SoapySDR non trovato (installazione danneggiata? prova a reinstallare SDRCrew).", "SoapySDR not found (damaged installation? Try reinstalling SDRCrew)."));
            SoapyNative.EnsureModules();
            var args = SoapyDevices.ArgsFor(index)
                ?? throw new InvalidOperationException(Loc.T("Ricevitore non trovato: ricollegalo e riprova.", "Receiver not found: plug it in again and retry."));
            var dev = SoapyNative.SoapySDRDevice_makeStrArgs(args);
            if (dev == IntPtr.Zero)
                throw new InvalidOperationException(Loc.T("Impossibile aprire il ricevitore: ", "Cannot open the receiver: ") + SoapyNative.LastError());
            var label = SoapyDevices.LabelFor(index) ?? args;
            var server = new SoapySdrServer(index, label, dev);
            server._acceptLoop = Task.Run(server.AcceptLoopAsync);
            Console.WriteLine($"[soapy {index}] {label} aperto, server rtl_tcp interno su 127.0.0.1:{server.Port}");
            AppLog.Write("Soapy", $"{label} aperto (indice {index})");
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
                catch (Exception ex) { Console.WriteLine($"[soapy {_index}] client error: {ex.GetType().Name}: {ex.Message}"); }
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
                _stagesManual = false;
                if (HasThreeStageGain())
                {
                    // the stages and the antenna supply come from the HackRF card (the same in every tab; the supply is off until switched on there)
                    LoadStages();
                    SetAntennaPower(HackrfStages.AntennaPower);
                }
            }

            // header: "RTL0" + tuner type (R820T = 5) + number of gain steps; the modules only look at the magic
            var header = new byte[12];
            header[0] = (byte)'R'; header[1] = (byte)'T'; header[2] = (byte)'L'; header[3] = (byte)'0';
            WriteBe32(header, 4, 5); WriteBe32(header, 8, (uint)SpectrumEngine.TunerGainStepsTenthsDb.Length);
            await stream.WriteAsync(header, 0, header.Length);

            using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var token = clientCts.Token;
            var streamDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var streamThread = new Thread(() =>
            {
                try { StreamLoop(stream, token); }
                catch (Exception ex) { Console.WriteLine($"[soapy {_index}] stream: {ex.GetType().Name}: {ex.Message}"); AppLog.Write("Soapy", "flusso: " + ex.Message); _deviceFailed = true; }
                finally { streamDone.TrySetResult(true); }
            }) { IsBackground = true, Name = $"soapy-{_index}-stream" };
            streamThread.Start();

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

        // ------------------------------------------------------------------ tuner commands (rtl_tcp)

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
                    case 0x05:
                        if (!_ppmLogged) { _ppmLogged = true; AppLog.Write("Soapy", $"{_label}: correzione ppm ignorata (valore di un RTL-SDR)"); }
                        break;
                    // HackRF control card (the app's own extension of the protocol): the three stages set one by one, and the antenna supply
                    case 0x80: _stagesAmp = param != 0; _stagesManual = true; ApplyGain(); break;
                    case 0x81: _stagesLna = (int)param; _stagesManual = true; ApplyGain(); break;
                    case 0x82: _stagesVga = (int)param; _stagesManual = true; ApplyGain(); break;
                    case 0x0E: if (HasThreeStageGain()) SetAntennaPower(param != 0); break;
                    // 0x06 IF gain, 0x07 test mode, 0x08 RTL AGC, 0x09 direct sampling, 0x0A offset tuning, 0x0B/0x0C xtal, 0x0E bias tee: not applicable
                }
            }
        }

        private unsafe void ApplyFrequency()
        {
            try { var rc = SoapyNative.SoapySDRDevice_setFrequency(_dev, SoapyNative.Rx, 0, _freqHz, null); if (rc != 0) AppLog.Write("Soapy", $"{_label}: frequenza {_freqHz} rifiutata: {SoapyNative.LastError()}"); }
            catch (Exception ex) { AppLog.Write("Soapy", "frequenza: " + ex.Message); }
        }

        // The modules use the RTL-SDR gain scale (0 .. 49.6 dB); it is spread over the range of this receiver.
        // HackRF One has three separate analogue stages and no single gain: AMP (RF, on/off about 11 dB), LNA (IF, 0-40 dB in 8 dB steps)
        // and VGA (baseband, 0-62 dB in 2 dB steps). Handing SoapySDR one overall figure leaves most of that to chance, so the slider is
        // spread over the stages by hand, following the HackRF documentation: amp off, IF and baseband raised together, the amp only at
        // the top of the slider (weak signals). Without a hardware AGC, "auto" is the documented starting point: amp off, IF 16, baseband 16.
        private bool? _threeStage;
        private bool HasThreeStageGain()
        {
            if (_threeStage is bool known) return known;
            var names = GainElementNames();
            _threeStage = names.Contains("AMP") && names.Contains("LNA") && names.Contains("VGA");
            if (_threeStage == true) AppLog.Write("Soapy", $"{_label}: guadagno a 3 stadi ({string.Join(", ", names)})");
            return _threeStage == true;
        }

        private unsafe System.Collections.Generic.List<string> GainElementNames()
        {
            var list = new System.Collections.Generic.List<string>();
            try
            {
                nuint n = 0;
                var arr = SoapyNative.SoapySDRDevice_listGains(_dev, SoapyNative.Rx, 0, &n);
                for (nuint i = 0; arr != null && i < n; i++)
                    list.Add(System.Runtime.InteropServices.Marshal.PtrToStringAnsi((IntPtr)arr[i]) ?? "");
                if (arr != null) SoapyNative.SoapySDRStrings_clear(&arr, n);
            }
            catch (Exception ex) { AppLog.Write("Soapy", "elenco guadagni: " + ex.Message); }
            return list;
        }

        // set by the HackRF card of the SDR tab: the stages come from there and not from the single slider
        private bool _stagesManual, _stagesAmp;
        private int _stagesLna = 16, _stagesVga = 16;

        private void LoadStages()
        {
            _stagesAmp = HackrfStages.Amp; _stagesLna = HackrfStages.LnaDb; _stagesVga = HackrfStages.VgaDb; _stagesManual = true;
        }

        // the card was changed in one of the tabs: apply it at once to the running client
        private void OnStagesChanged()
        {
            if (_disposed || _currentClient == null || !HasThreeStageGain()) return;
            lock (_cmdLock)
            {
                LoadStages();
                ApplyGain();
                SetAntennaPower(HackrfStages.AntennaPower);
            }
        }

        /// <summary>The HackRF's antenna port supply (5 V for an active antenna or an LNA; the setting is called "bias_tx" in the module).</summary>
        private void SetAntennaPower(bool on)
        {
            try
            {
                var rc = SoapyNative.SoapySDRDevice_writeSetting(_dev, "bias_tx", on ? "true" : "false");
                if (rc != 0) AppLog.Write("Soapy", $"{_label}: alimentazione antenna non impostata: {SoapyNative.LastError()}");
                else if (on) AppLog.Write("Soapy", $"{_label}: alimentazione antenna (5 V) accesa");
            }
            catch (Exception ex) { AppLog.Write("Soapy", "alimentazione antenna: " + ex.Message); }
        }

        private void ApplyThreeStageGain()
        {
            double amp = 0, lna = 16, vga = 16;
            if (_stagesManual)
            {
                amp = _stagesAmp ? 1 : 0;
                lna = Math.Clamp(Math.Round(_stagesLna / 8.0) * 8, 0, 40);
                vga = Math.Clamp(Math.Round(_stagesVga / 2.0) * 2, 0, 62);
            }
            else if (!_gainAuto)
            {
                var frac = Math.Clamp(_gainTenths / (double)SpectrumEngine.TunerGainStepsTenthsDb[^1], 0, 1);
                var total = frac * (40 + 62);
                lna = Math.Clamp(Math.Round(total * 0.4 / 8) * 8, 0, 40);
                vga = Math.Clamp(Math.Round((total - lna) / 2) * 2, 0, 62);
                amp = frac >= 0.9 ? 1 : 0;
            }
            SoapyNative.SoapySDRDevice_setGainElement(_dev, SoapyNative.Rx, 0, "AMP", amp > 0 ? 11 : 0);
            SoapyNative.SoapySDRDevice_setGainElement(_dev, SoapyNative.Rx, 0, "LNA", lna);
            SoapyNative.SoapySDRDevice_setGainElement(_dev, SoapyNative.Rx, 0, "VGA", vga);        }

        // Airspy R2 / Mini: the three amplifier stages (LNA, mixer, VGA) set the way the radio's own library does it. SoapyAirspy's single overall gain
        // fills the VGA first and leaves the LNA at the bottom (a poor noise figure), and its AGC mode pumps on broadband signals; libairspy's "linearity"
        // table (22 steps, used by SDR#, SDR++ and OnAir) raises the three stages together, LNA first, and runs with both AGCs off.
        private static readonly byte[] AirspyLinVga = { 13, 12, 11, 11, 11, 11, 11, 10, 10, 10, 10, 10, 10, 10, 10, 10, 9, 8, 7, 6, 5, 4 };
        private static readonly byte[] AirspyLinMix = { 12, 12, 11, 9, 8, 7, 6, 6, 5, 0, 0, 1, 0, 0, 2, 2, 1, 1, 1, 1, 0, 0 };
        private static readonly byte[] AirspyLinLna = { 14, 14, 14, 13, 12, 10, 9, 9, 8, 9, 8, 6, 5, 3, 1, 0, 0, 0, 0, 0, 0, 0 };
        private const int AirspyAutoStep = 12;                       // "auto": a middle step, as the app has no level feedback to steer it
        private bool? _airspyStages;
        private bool HasAirspyStages()
        {
            if (_airspyStages is bool known) return known;
            var names = GainElementNames();
            _airspyStages = SoapyDevices.DriverFor(_index) == "airspy" && names.Contains("LNA") && names.Contains("MIX") && names.Contains("VGA");
            if (_airspyStages == true) AppLog.Write("Soapy", $"{_label}: guadagno a 3 stadi come libairspy (LNA, mixer, VGA), senza AGC");
            return _airspyStages == true;
        }

        private void ApplyAirspyGain()
        {
            var step = _gainAuto ? AirspyAutoStep : (int)Math.Round(Math.Clamp(_gainTenths / (double)SpectrumEngine.TunerGainStepsTenthsDb[^1], 0, 1) * 21);
            var i = 21 - Math.Clamp(step, 0, 21);                    // libairspy counts the table from the top
            if (SoapyNative.SoapySDRDevice_hasGainMode(_dev, SoapyNative.Rx, 0)) SoapyNative.SoapySDRDevice_setGainMode(_dev, SoapyNative.Rx, 0, false);
            SoapyNative.SoapySDRDevice_setGainElement(_dev, SoapyNative.Rx, 0, "VGA", AirspyLinVga[i]);
            SoapyNative.SoapySDRDevice_setGainElement(_dev, SoapyNative.Rx, 0, "MIX", AirspyLinMix[i]);
            SoapyNative.SoapySDRDevice_setGainElement(_dev, SoapyNative.Rx, 0, "LNA", AirspyLinLna[i]);
        }

        private void ApplyGain()
        {
            try
            {
                if (HasAirspyStages()) { ApplyAirspyGain(); return; }
                if (HasThreeStageGain()) { ApplyThreeStageGain(); return; }
                var range = SoapyNative.SoapySDRDevice_getGainRange(_dev, SoapyNative.Rx, 0);
                var has = SoapyNative.SoapySDRDevice_hasGainMode(_dev, SoapyNative.Rx, 0);
                if (_gainAuto)
                {
                    if (has) { SoapyNative.SoapySDRDevice_setGainMode(_dev, SoapyNative.Rx, 0, true); return; }
                    SoapyNative.SoapySDRDevice_setGain(_dev, SoapyNative.Rx, 0, range.Minimum + 0.55 * (range.Maximum - range.Minimum));
                    return;
                }
                if (has) SoapyNative.SoapySDRDevice_setGainMode(_dev, SoapyNative.Rx, 0, false);
                var top = SpectrumEngine.TunerGainStepsTenthsDb[^1];
                var frac = Math.Clamp(_gainTenths / (double)top, 0, 1);
                SoapyNative.SoapySDRDevice_setGain(_dev, SoapyNative.Rx, 0, range.Minimum + frac * (range.Maximum - range.Minimum));
            }
            catch (Exception ex) { AppLog.Write("Soapy", "guadagno: " + ex.Message); }
        }

        /// <summary>The hardware rate to run at for a wanted rate: the wanted one if the receiver does it, else the nearest above, else the highest.</summary>
        private unsafe double ChooseHardwareRate(double wanted)
        {
            try
            {
                nuint n = 0;
                var ranges = SoapyNative.SoapySDRDevice_getSampleRateRange(_dev, SoapyNative.Rx, 0, &n);
                if (ranges == null || n == 0) return wanted;
                double bestAbove = double.MaxValue, highest = 0;
                for (nuint i = 0; i < n; i++)
                {
                    var r = ranges[i];
                    highest = Math.Max(highest, r.Maximum);
                    if (r.Maximum - r.Minimum < 1)                                          // a single rate
                    {
                        if (Math.Abs(r.Minimum - wanted) < 1) { SoapyNative.SoapySDR_free(ranges); return wanted; }
                        if (r.Minimum > wanted) bestAbove = Math.Min(bestAbove, r.Minimum);
                    }
                    else if (wanted >= r.Minimum && wanted <= r.Maximum) { SoapyNative.SoapySDR_free(ranges); return wanted; }
                    else if (r.Minimum > wanted) bestAbove = Math.Min(bestAbove, r.Minimum);
                }
                SoapyNative.SoapySDR_free(ranges);
                return bestAbove < double.MaxValue ? bestAbove : highest > 0 ? highest : wanted;
            }
            catch { return wanted; }
        }

        // ------------------------------------------------------------------ streaming

        private unsafe void StreamLoop(NetworkStream stream, CancellationToken token)
        {
            var queue = System.Threading.Channels.Channel.CreateBounded<(byte[] Buf, int Count)>(
                new System.Threading.Channels.BoundedChannelOptions(QueueBlocks) { SingleReader = true, SingleWriter = true, FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait });
            var pool = new System.Collections.Concurrent.ConcurrentBag<byte[]>();
            var writer = new Thread(() =>
            {
                try
                {
                    while (queue.Reader.WaitToReadAsync(token).AsTask().GetAwaiter().GetResult())
                        while (queue.Reader.TryRead(out var item))
                        {
                            stream.Write(item.Buf, 0, item.Count);
                            pool.Add(item.Buf);
                        }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                try { _currentClient?.Dispose(); } catch { }
            }) { IsBackground = true, Name = $"soapy-{_index}-write" };
            writer.Start();

            IntPtr st = IntPtr.Zero;
            IqResampler? resampler = null;
            double hwRate = 0;
            var format = "CF32"; var bytesPerElem = 8;
            var raw = new byte[0]; var f32 = new float[0]; var rs = new float[0];
            var mtu = 0; long dropped = 0, overflows = 0; var errors = 0;
            float scale = 0, scaleWide = 0; // digital gain, set from the first blocks
            var meterBuf = new byte[65536];

            bool Start()
            {
                int rc;
                lock (_cmdLock)
                {
                    var target = _targetRate;
                    hwRate = ChooseHardwareRate(target);
                    rc = SoapyNative.SoapySDRDevice_setSampleRate(_dev, SoapyNative.Rx, 0, hwRate);
                    if (rc != 0) { AppLog.Write("Soapy", $"{_label}: frequenza di campionamento {hwRate} rifiutata: {SoapyNative.LastError()}"); return false; }
                    ApplyFrequency(); ApplyGain();
                    resampler = Math.Abs(hwRate - target) > 1 ? new IqResampler(hwRate, target) : null;
                    if (resampler != null) AppLog.Write("Soapy", $"{_label}: ricevitore a {hwRate / 1e6:0.###} MS/s, riportato a {target / 1e6:0.###} MS/s");
                    _rateChanged = false;
                }
                nuint ch = 0;
                foreach (var f in new[] { "CF32", "CS16", "CS8" })
                {
                    st = SoapyNative.SoapySDRDevice_setupStream(_dev, SoapyNative.Rx, f, &ch, 1, null);
                    if (st != IntPtr.Zero) { format = f; bytesPerElem = f == "CF32" ? 8 : f == "CS16" ? 4 : 2; break; }
                }
                if (st == IntPtr.Zero) { AppLog.Write("Soapy", $"{_label}: flusso non apribile: {SoapyNative.LastError()}"); return false; }
                mtu = (int)Math.Clamp((long)SoapyNative.SoapySDRDevice_getStreamMTU(_dev, st), 16384, 262144);
                raw = new byte[mtu * bytesPerElem]; f32 = new float[mtu * 2];
                rs = new float[2 * (resampler?.MaxOutput(mtu) ?? mtu) + 16];
                rc = SoapyNative.SoapySDRDevice_activateStream(_dev, st, 0, 0, 0);
                if (rc != 0) { AppLog.Write("Soapy", $"{_label}: flusso non attivato: {SoapyNative.LastError()}"); SoapyNative.SoapySDRDevice_closeStream(_dev, st); st = IntPtr.Zero; return false; }
                scale = 0;
                return true;
            }

            void Stop()
            {
                if (st == IntPtr.Zero) return;
                try { SoapyNative.SoapySDRDevice_deactivateStream(_dev, st, 0, 0); SoapyNative.SoapySDRDevice_closeStream(_dev, st); } catch { }
                st = IntPtr.Zero;
            }

            try
            {
                if (!Start()) { _deviceFailed = true; return; }
                var clock = System.Diagnostics.Stopwatch.StartNew(); long total = 0;
                while (!token.IsCancellationRequested)
                {
                    if (_rateChanged) { Stop(); if (!Start()) { _deviceFailed = true; break; } }
                    int flags = 0; long timeNs = 0; int n;
                    fixed (byte* p = raw)
                    {
                        void* buf = p;
                        n = SoapyNative.SoapySDRDevice_readStream(_dev, st, &buf, (nuint)mtu, &flags, &timeNs, 200_000);
                    }
                    if (n == SoapyNative.Timeout) continue;
                    if (n == SoapyNative.Overflow) { overflows++; continue; }
                    if (n < 0)
                    {
                        if (++errors > 20) { AppLog.Write("Soapy", $"{_label}: errore di lettura {n}: ricevitore perso"); _deviceFailed = true; break; }
                        Thread.Sleep(20); continue;
                    }
                    errors = 0;
                    if (n == 0) continue;

                    // to float I,Q
                    fixed (byte* p = raw)
                    {
                        if (format == "CF32") { var fp = (float*)p; for (var i = 0; i < 2 * n; i++) f32[i] = fp[i]; }
                        else if (format == "CS16") { var sp = (short*)p; for (var i = 0; i < 2 * n; i++) f32[i] = sp[i] / 32768f; }
                        else { var bp = (sbyte*)p; for (var i = 0; i < 2 * n; i++) f32[i] = bp[i] / 128f; }
                    }
                    float[] src = f32; var count = n;
                    if (resampler != null) { count = resampler.Process(f32, n, rs); src = rs; }
                    if (count == 0) continue;

                    var wide = _wide; var bytes = (wide ? 4 : 2) * count;
                    if (!pool.TryTake(out var outBuf) || outBuf.Length < bytes) outBuf = new byte[Math.Max(bytes, 65536)];
                    if (wide)
                    {
                        IqWide.ToInt16(src, count, outBuf, ref scaleWide);
                        if (meterBuf.Length < 2 * count) meterBuf = new byte[2 * count];
                        Quantize(src, count, meterBuf, ref scale);                   // the level meter reads 8 bits
                        _meter.DigitalGainDb = 20 * Math.Log10(scale); _meter.Feed(meterBuf, 2 * count);
                    }
                    else { Quantize(src, count, outBuf, ref scale); _meter.DigitalGainDb = 20 * Math.Log10(scale); _meter.Feed(outBuf, 2 * count); }
                    total += bytes;
                    if (!queue.Writer.TryWrite((outBuf, bytes))) { dropped++; pool.Add(outBuf); }
                }
                if (clock.Elapsed.TotalSeconds > 1)
                    Console.WriteLine($"[soapy {_index}] sessione: {total / 1e6:F1} MB in {clock.Elapsed.TotalSeconds:F1}s = {total / clock.Elapsed.TotalSeconds / 1e6:F2} MB/s, persi {dropped}, overflow {overflows}");
            }
            finally
            {
                Stop();
                queue.Writer.TryComplete();
                writer.Join(2000);
            }
        }

        // 8-bit unsigned output, centred on 127.5, with a slow digital gain that keeps the rms near TargetRms (a fast cut on overload).
        internal static void Quantize(float[] x, int count, byte[] dst, ref float scale)
        {
            double sum = 0;
            for (var i = 0; i < 2 * count; i++) sum += x[i] * x[i];
            var rms = (float)Math.Sqrt(sum / (2 * count)) + 1e-9f;
            var wanted = Math.Min(TargetRms / rms, 4000f);
            if (scale == 0) scale = wanted;
            else if (wanted < scale) scale = Math.Max(wanted, scale * 0.5f);      // louder than expected: come down quickly
            else scale += (wanted - scale) * 0.02f;                              // quieter: go up slowly
            var k = 127.5f * scale;
            for (var i = 0; i < 2 * count; i++)
            {
                var v = 127.5f + k * x[i];
                dst[i] = v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + 0.5f);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            HackrfStages.Changed -= OnStagesChanged;
            _lifetime.Cancel();
            try { _listener.Stop(); } catch { }
            try { _currentClient?.Dispose(); } catch { }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(3)); } catch { }
            try { SoapyNative.SoapySDRDevice_unmake(_dev); } catch { }
            Console.WriteLine($"[soapy {_index}] ricevitore chiuso");
        }

        private static void WriteBe32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value >> 24); buf[offset + 1] = (byte)(value >> 16); buf[offset + 2] = (byte)(value >> 8); buf[offset + 3] = (byte)value;
        }

        private static uint ReadBe32(byte[] buf, int offset) =>
            ((uint)buf[offset] << 24) | ((uint)buf[offset + 1] << 16) | ((uint)buf[offset + 2] << 8) | buf[offset + 3];
    }
}
