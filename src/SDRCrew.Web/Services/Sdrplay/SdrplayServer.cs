using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Soapy;

namespace SDRCrew.Web.Services.Sdrplay
{
    // A rtl_tcp-compatible server on top of the SDRplay API (RSP1, RSP1A, RSP1B, RSP2, RSPduo, RSPdx, RSPdx-R2), like SoapySdrServer is for the
    // other receivers: every module of the app connects as to a dongle, sets frequency / rate / gain and reads 8-bit IQ.
    // The receiver runs in zero-IF at a rate of 2 MS/s or more, the stream is resampled to what the module asked for, and the level is
    // normalised with a slow digital gain (the 12-bit samples do not fit 8 bits at a fixed scale).
    // Written without an RSP at hand: checked against a stand-in sdrplay_api.dll built from the structures of the 3.15 specification.
    internal sealed class SdrplayServer : IRtlServer
    {
        private const int DefaultSampleRate = 2_048_000;
        private const double MinHwRate = 2_000_000, MaxHwRate = 10_000_000;

        private readonly int _index;
        private readonly string _label;
        private SdrplayNative.DeviceT _device;
        private readonly IntPtr _paramsPtr;
        private unsafe SdrplayNative.DeviceParamsT* _params => (SdrplayNative.DeviceParamsT*)_paramsPtr;
        private readonly TcpListener _listener;
        private readonly object _cmdLock = new();
        private readonly CancellationTokenSource _lifetime = new();
        private Task _acceptLoop = Task.CompletedTask;
        private volatile TcpClient? _currentClient;
        private volatile bool _deviceFailed;
        private bool _disposed;

        private long _freqHz = 100_000_000;
        private double _targetRate = DefaultSampleRate;
        private volatile bool _wide;
        private bool _gainAuto = !SdrplayStages.Manual;               // the card (SdrplayStages) decides, not the module
        private int _gainTenths;
        private volatile bool _rateChanged;
        private volatile bool _streaming;

        // gain policy (see tools/sdrplay/ANALISI-SDRPLAY.md): in automatic mode the API's AGC works on the IF gain only and the LNA state is ours
        private const int DefaultLnaState = 4;                        // SDRplay's own rtl_tcp server starts at 4
        private const int HighIfGr = 55, LowIfGr = 28;                // IF gain reduction (20..59): near 59 = too much signal for this LNA state
        private const long UpAfterMs = 1500, DownAfterMs = 30_000, HoldDownAfterUpMs = 120_000, MinBetweenChangesMs = 1500;
        private int _lnaAuto = -1;                                    // LNA state in automatic mode (-1 = not chosen yet)
        private SdrplayGainTables.Band _appliedBand = (SdrplayGainTables.Band)(-1);
        private int _evGr = -1;                                       // last IF gain reduction reported by GainChange (-1 = none)
        private int _evLnaGr = -1, _evCount;
        private float _evCurrGain;
        private int _overloads;                                       // overload events seen in the current 30 s log window
        private long _overloadAtMs;                                   // when the last overload was reported (it is acted on even if a change was too recent)
        private long _lastChangeMs, _highSinceMs = -1, _lowSinceMs = -1, _holdDownUntilMs;

        private readonly HubLevelMeter _meter = new();
        private Channel<float[]>? _queue;
        private SdrplayNative.StreamCallback? _streamCb;          // kept alive for the native side
        private SdrplayNative.StreamCallback? _streamCbB;
        private SdrplayNative.EventCallback? _eventCb;

        public int Port { get; }
        public bool IsAlive => !_disposed && !_deviceFailed;
        public HubReading? Reading => _meter.Reading;

        private unsafe SdrplayServer(int index, string label, SdrplayNative.DeviceT device, SdrplayNative.DeviceParamsT* parms)
        {
            _index = index; _label = label; _device = device; _paramsPtr = (IntPtr)parms; _meter.DiagLabel = label; _meter.OwnDiagSnippets = true;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(4);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            SdrplayOptions.Changed += OnOptionsChanged;
            SdrplayStages.Changed += OnStagesChanged;
        }

        public static unsafe SdrplayServer Open(int index, string serial, string label)
        {
            var problem = SdrplayNative.Select(serial, out var dev, out var parms, SdrplayOptions.Antenna == 2 ? SdrplayNative.Tuner_B : SdrplayNative.Tuner_A);
            if (problem != null) throw new InvalidOperationException(problem);
            SdrplayOptions.NoteModel(dev.hwVer);
            var server = new SdrplayServer(index, label, dev, parms);
            server._acceptLoop = Task.Run(server.AcceptLoopAsync);
            Console.WriteLine($"[sdrplay {index}] {label} aperto, server rtl_tcp interno su 127.0.0.1:{server.Port}");
            AppLog.Write("SDRplay", $"{label} aperto (indice {index}, API {SdrplayNative.ApiVersion:0.00})");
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
                catch (Exception ex) { Console.WriteLine($"[sdrplay {_index}] client error: {ex.GetType().Name}: {ex.Message}"); }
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
                _targetRate = DefaultSampleRate; _gainAuto = !SdrplayStages.Manual; _gainTenths = 0; _rateChanged = false;
                _wide = false;                                     // every client starts with 8 bit samples: only the ones that ask for 16 bit get them (a flag left by the last client broke AIS, VDL2 and the others)
                _meter.SampleRate = DefaultSampleRate; _meter.GainAuto = _gainAuto; _meter.DirectSampling = 0;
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
                catch (Exception ex) { Console.WriteLine($"[sdrplay {_index}] stream: {ex.GetType().Name}: {ex.Message}"); AppLog.Write("SDRplay", "flusso: " + ex.Message); _deviceFailed = true; }
                finally { streamDone.TrySetResult(true); }
            }) { IsBackground = true, Name = $"sdrplay-{_index}-stream" };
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
                    // gain (0x03 mode, 0x04 value, 0x0D step): ignored on purpose. The RTL-SDR gain scale means nothing on an RSP, so the gain of an
                    // RSP is set only by its card (SdrplayStages), the same in every tab.
                    case 0x03: case 0x04: case 0x0D: break;
                    // ppm (0x05) is ignored on purpose: the stored value belongs to an RTL-SDR's crystal
                }
            }
        }

        private unsafe SdrplayNative.RxChannelParamsT* Rx => _device.tuner == SdrplayNative.Tuner_B ? _params->rxChannelB : _params->rxChannelA;

        private unsafe void Update(uint reason)
        {
            if (!_streaming) return;                                // before Init the values are simply read when Init starts
            var rc = SdrplayNative.Update(_device.dev, _device.tuner, reason);
            if (rc != SdrplayNative.Success) AppLog.Write("SDRplay", $"{_label}: aggiornamento {reason:X} rifiutato: {SdrplayNative.ErrorText(rc)}");
        }

        private unsafe void ApplyFrequency()
        {
            Rx->tunerParams.rfFreq.rfHz = _freqHz;
            Update(SdrplayNative.Update_Tuner_Frf);
            // the LNA / IF gain tables are per band: a retune across a band edge needs the gain of the new band
            if (SdrplayGainTables.BandOf(_freqHz) != _appliedBand) ApplyGain();
        }

        private SdrplayGainTables.Band CurrentBand => SdrplayGainTables.BandOf(_freqHz);

        private int MaxLna()
        {
            var m = SdrplayGainTables.MaxLnaState(_device.hwVer, CurrentBand);
            return m < 0 ? 0 : m;
        }

        // The AGC scheme and times are those of SDRplay's own rtl_tcp server and of SDRconnect: "latest scheme", set point -30 dBFS
        // (the range SDRplay advises is -20 .. -30), attack 500 ms, decay 500 ms, decay delay 200 ms, decay threshold 5 dB.
        private static unsafe void SetAgc(SdrplayNative.RxChannelParamsT* ch, bool on)
        {
            ch->ctrlParams.agc.enable = on ? SdrplayNative.AgcCtrlEn : SdrplayNative.AgcDisable;
            ch->ctrlParams.agc.setPoint_dBfs = SdrplayStages.SetPointDbfs;
            ch->ctrlParams.agc.attack_ms = 500;
            ch->ctrlParams.agc.decay_ms = 500;
            ch->ctrlParams.agc.decay_delay_ms = 200;
            ch->ctrlParams.agc.decay_threshold_dB = 5;
        }

        // Writes the gain fields from the module's setting (no Update call).
        //  automatic: IF AGC on, the LNA state is ours (starts at 4, then follows the overload / IF gain policy below);
        //  manual: the 29 steps of the RTL gain scale become (LNA state, IF gain reduction) with SDRplay's own table for the model and band.
        private unsafe void SetGainFields()
        {
            var ch = Rx;
            var band = CurrentBand;
            if (band != _appliedBand) { _appliedBand = band; _lnaAuto = -1; _evGr = -1; _highSinceMs = _lowSinceMs = -1; }
            if (_gainAuto)
            {
                var max = MaxLna();
                if (_lnaAuto < 0 || _lnaAuto > max) _lnaAuto = Math.Min(DefaultLnaState, max);
                SetAgc(ch, true);
                ch->tunerParams.gain.LNAstate = (byte)_lnaAuto;
                // Before Init: least gain (59 dB of reduction), so the loop climbs up to its target from the quiet side instead of starting hot on a strong FM / DAB
                // signal. While running: write back the reduction the AGC last reported, because Update_Tuner_Gr submits the whole gain structure and the old value
                // in it (our start value) would otherwise be forced onto the AGC at every LNA or band change.
                if (!_streaming) ch->tunerParams.gain.gRdB = 59;
                else if (_evGr >= SdrplayStages.MinIfgr && _evGr <= SdrplayStages.MaxIfgr) ch->tunerParams.gain.gRdB = _evGr;
                return;
            }
            // manual: the LNA state and the IF gain reduction of the card (the LNA state limited to what the model has in this band)
            SetAgc(ch, false);
            var maxLna = MaxLna();
            _lnaAuto = Math.Clamp(SdrplayStages.Lna, 0, maxLna);
            ch->tunerParams.gain.LNAstate = (byte)_lnaAuto;
            ch->tunerParams.gain.gRdB = Math.Clamp(SdrplayStages.Ifgr, SdrplayStages.MinIfgr, SdrplayStages.MaxIfgr);
        }

        private unsafe void ApplyGain()
        {
            SetGainFields();
            Update(SdrplayNative.Update_Ctrl_Agc | SdrplayNative.Update_Tuner_Gr);
            CycleAgc("guadagno");
        }

        // The API starts (or restarts) the IF AGC loop on a CHANGE of agc.enable, not when the same value is written again: with the loop enabled in
        // the parameters before Init, or re-sent after a gain update, it can sit inert. Switching it off and on again makes it a real transition.
        // (Found on real RSPs by the VibeSDR project, which documents it; here written from that description, not yet confirmed on an RSP of ours.)
        private unsafe void CycleAgc(string why)
        {
            if (!_streaming) return;
            var agc = &Rx->ctrlParams.agc;
            var want = agc->enable;
            if (want == SdrplayNative.AgcDisable) return;
            agc->enable = SdrplayNative.AgcDisable;
            Update(SdrplayNative.Update_Ctrl_Agc);
            agc->enable = want;
            Update(SdrplayNative.Update_Ctrl_Agc);
            if (!_agcCycleLogged) { _agcCycleLogged = true; AppLog.Write("SDRplay", $"{_label}: AGC spento e riacceso dopo {why} (riavvio del ciclo)"); }
        }
        private bool _agcCycleLogged;

        // Automatic mode, called often by the stream loop. SDRplay: "leave the IF AGC on, watch the IF gain reduction: when it nears 59 raise the
        // RF gain reduction by one step, when it sits well below lower it"; and an overload warning means "reduce the RF gain".
        private unsafe void AutoLnaTick()
        {
            var now = Environment.TickCount64;
            lock (_cmdLock)
            {
                var ovAt = Volatile.Read(ref _overloadAtMs);
                var overload = ovAt > _lastChangeMs && now - ovAt <= 5000;          // reported after the last change, and not stale
                if (!_gainAuto || !_streaming) { _highSinceMs = _lowSinceMs = -1; return; }
                var max = MaxLna();
                if (max <= 0 || _lnaAuto < 0) return;
                var gr = Volatile.Read(ref _evGr);
                var canChange = now - _lastChangeMs >= MinBetweenChangesMs;

                // "IF gain reduction near its maximum" means the IF AGC has no more room - but with a low AGC set point (the card goes down to -60 dBFS) it hits that
                // end on plain noise at a level that is nowhere near overloading the ADC, and raising the RF attenuation then only throws sensitivity away (a tester's
                // RSPduo sat at LNA state 8-9, 57-64 dB, on every VHF/UHF tuning with the set point at -50). An overload event still raises the attenuation at once.
                var hot = Volatile.Read(ref _levelCdb) >= AdcSafeLevelDbfs * 100;
                if (gr >= HighIfGr && hot) { if (_highSinceMs < 0) _highSinceMs = now; } else _highSinceMs = -1;
                if (gr >= 0 && gr <= LowIfGr) { if (_lowSinceMs < 0) _lowSinceMs = now; } else _lowSinceMs = -1;

                if (overload && canChange && _lnaAuto < max) { MoveLna(_lnaAuto + 1, "sovraccarico", gr, now, up: true); return; }
                if (_highSinceMs >= 0 && now - _highSinceMs >= UpAfterMs && canChange && _lnaAuto < max) { MoveLna(_lnaAuto + 1, "riduzione IF alta", gr, now, up: true); return; }
                if (_lowSinceMs >= 0 && now - _lowSinceMs >= DownAfterMs && now >= _holdDownUntilMs && canChange && _lnaAuto > 0)
                    MoveLna(_lnaAuto - 1, "riduzione IF bassa", gr, now, up: false);
            }
        }

        private unsafe void MoveLna(int state, string why, int gr, long now, bool up)
        {
            AppLog.Write("SDRplay", $"{_label}: stato LNA {_lnaAuto} -> {state} ({why}, riduzione IF {gr} dB, {_freqHz / 1e6:0.###} MHz)");
            if (up && state >= MaxLna() - 2) { var hw = _device.hwVer; var f = _freqHz; var st = state; var mx = MaxLna(); _ = Task.Run(() => SdrplayAdvisor.CheckStrongBroadband(hw, f, st, mx)); }
            _lnaAuto = state;
            Rx->tunerParams.gain.LNAstate = (byte)state;
            if (gr >= SdrplayStages.MinIfgr && gr <= SdrplayStages.MaxIfgr) Rx->tunerParams.gain.gRdB = gr;   // keep the AGC's own reduction: the update submits the whole structure
            Update(SdrplayNative.Update_Tuner_Gr);
            CycleAgc("cambio di stato LNA");
            _lastChangeMs = now; _highSinceMs = _lowSinceMs = -1; _evGr = -1;     // the old reading belongs to the old state
            if (up) _holdDownUntilMs = now + HoldDownAfterUpMs;
        }

        /// <summary>Zero-IF runs at 2 .. 10 MS/s: the wanted rate if it is in there, else 2 MS/s (lower wanted rates are resampled).</summary>
        private static double ChooseHardwareRate(double wanted)
        {
            var forced = SdrplayOptions.HwRateHz;                       // chosen by the user in Sources: 0 = automatic
            if (forced > 0) return Math.Clamp(forced, MinHwRate, MaxHwRate);
            return wanted < MinHwRate ? MinHwRate : Math.Min(wanted, MaxHwRate);
        }

        // analogue filter: the widest one under the hardware rate
        private static int ChooseBandwidth(double hwRate) => hwRate >= 8_000_000 ? 8000 : hwRate >= 7_000_000 ? 7000 : hwRate >= 6_000_000 ? 6000 : hwRate >= 5_000_000 ? 5000 : 1536;

        // ------------------------------------------------------------------ streaming

        private unsafe void OnSamples(short* xi, short* xq, uint n)
        {
            var queue = _queue;
            if (queue == null || n == 0) return;
            var buf = new float[2 * n];
            for (var i = 0; i < n; i++) { buf[2 * i] = xi[i] / 32768f; buf[2 * i + 1] = xq[i] / 32768f; }
            // DropWrite makes TryWrite report success even when the block is discarded, so a full queue is detected here (the module or this loop is too slow)
            var depth = queue.Reader.Count;
            if (depth > Volatile.Read(ref _maxQueue)) Volatile.Write(ref _maxQueue, depth);
            if (depth >= QueueBlocks) Interlocked.Increment(ref _dropBlocks); else queue.Writer.TryWrite(buf);
            Interlocked.Add(ref _inSamples, n); Interlocked.Increment(ref _inBlocks);
            var cap = _rawCap;                                       // diagnostic snippet straight from the hardware (opt-in, see HubDiag)
            if (cap != null && _rawFill < cap.Length)
            {
                var take = (int)Math.Min(n, (uint)((cap.Length - _rawFill) / 2));
                for (var i = 0; i < take; i++) { cap[_rawFill++] = xi[i]; cap[_rawFill++] = xq[i]; }
                if (_rawFill >= cap.Length) { _rawCap = null; var bytes = new byte[cap.Length * 2]; Buffer.BlockCopy(cap, 0, bytes, 0, bytes.Length); HubDiag.RaiseSnippet("iq-raw", $"hardware {_rawRate / 1e6:0.###} MS/s, int16 I/Q interleaved, {_freqHz / 1e6:0.######} MHz", bytes); }
            }
        }
        private int _levelCdb = -10000;                          // mean power of the incoming I/Q in centi-dBFS (a complex full-scale tone = 0 dBFS), measured about once a second
        private const int AdcSafeLevelDbfs = -32;                    // the IF AGC at the end of its range is a problem only if the signal really is this hot
        private const int QueueBlocks = 512;                       // ~ a second or more of samples: a short stall of this loop or of the module must not lose data
        private long _inSamples, _dropBlocks, _inBlocks; private int _maxQueue;
        private short[]? _rawCap; private int _rawFill; private double _rawRate;

        private unsafe void OnEvent(int eventId, int tuner, IntPtr p)
        {
            if (eventId == SdrplayNative.Event_GainChange)
            {
                // union at p: uint gRdB, uint lnaGRdB (the LNA reduction in dB, not the state), double currGain; gRdB >= 200 is a placeholder
                if (p == IntPtr.Zero) return;
                var gr = *(uint*)p;
                if (gr >= 200) return;
                Volatile.Write(ref _evGr, (int)gr);
                _evLnaGr = (int)*((uint*)p + 1);
                _evCurrGain = (float)*(double*)((byte*)p + 8);
                Interlocked.Increment(ref _evCount);
            }
            else if (eventId == SdrplayNative.Event_PowerOverloadChange)
            {
                // first field of the event parameters: 0 = overload detected, 1 = overload corrected
                var detected = p == IntPtr.Zero || *(int*)p == 0;
                if (detected) { Interlocked.Increment(ref _overloadsTotal); Interlocked.Increment(ref _overloads); Volatile.Write(ref _overloadAtMs, Environment.TickCount64); }
                AppLog.Write("SDRplay", $"{_label}: sovraccarico {(detected ? "RILEVATO" : "rientrato")} (LNA stato {Rx->tunerParams.gain.LNAstate}, riduzione IF {Rx->tunerParams.gain.gRdB} dB)");
                SdrplayNative.Update(_device.dev, tuner, SdrplayNative.Update_Ctrl_OverloadMsgAck);   // the API wants an acknowledge
            }
            else if (eventId == SdrplayNative.Event_DeviceRemoved || eventId == SdrplayNative.Event_DeviceFailure)
            {
                AppLog.Write("SDRplay", $"{_label}: ricevitore perso (evento {eventId})");
                _deviceFailed = true;
            }
        }

        // One line for "Invia il log": what the receiver is really doing with the gain (a user's RSP1A worked only at gain 0)
        private unsafe void LogGain()
        {
            try
            {
                var ch = Rx;
                var g = ch->tunerParams.gain;
                var agc = ch->ctrlParams.agc;
                var ov = Interlocked.Exchange(ref _overloads, 0);
                var ev = Interlocked.Exchange(ref _evCount, 0);
                AppLog.Write("SDRplay", $"{_label}: {_freqHz / 1e6:0.###} MHz, LNA stato {g.LNAstate} (riduzione LNA {_evLnaGr} dB), riduzione IF {g.gRdB} dB (ultima dal GainChange: {Volatile.Read(ref _evGr)}), guadagno {g.gainVals.curr:0.#} dB (GainChange {_evCurrGain:0.#}; min {g.gainVals.min:0.#}, max {g.gainVals.max:0.#}); AGC {(agc.enable == SdrplayNative.AgcDisable ? "spento" : "acceso, schema " + agc.enable)}, punto di lavoro {agc.setPoint_dBfs} dBfs, {agc.attack_ms}/{agc.decay_ms}/{agc.decay_delay_ms}/{agc.decay_threshold_dB}; la scheda chiede {(_gainAuto ? "auto" : "manuale")}; eventi GainChange {ev}, sovraccarichi {ov} negli ultimi 30 s");
            }
            catch (Exception ex) { AppLog.Write("SDRplay", $"{_label}: lettura del guadagno fallita: {ex.Message}"); }
        }

        // The card changed (mode, LNA state, IF reduction, AGC set point): apply it now, also while the receiver is running.
        private void OnStagesChanged()
        {
            if (_disposed) return;
            lock (_cmdLock)
            {
                try
                {
                    _gainAuto = !SdrplayStages.Manual; _meter.GainAuto = _gainAuto;
                    _lnaAuto = -1; _evGr = -1; _highSinceMs = _lowSinceMs = -1;     // the automatic policy starts over from its default state
                    ApplyGain();
                    AppLog.Write("SDRplay", $"{_label}: guadagno dalla scheda: {(_gainAuto ? "automatico, punto di lavoro " + SdrplayStages.SetPointDbfs + " dBfs" : "manuale, LNA stato " + SdrplayStages.Lna + ", riduzione IF " + SdrplayStages.Ifgr + " dB")}");
                }
                catch (Exception ex) { AppLog.Write("SDRplay", $"{_label}: aggiornamento del guadagno fallito: {ex.Message}"); }
            }
        }

        private long _livePublishedMs;
        // What the card shows as "now": at most once a second.
        private unsafe void PublishLive()
        {
            var now = Environment.TickCount64;
            if (now - _livePublishedMs < 1000) return;
            _livePublishedMs = now;
            try
            {
                int lnaState, maxLna, ifgr;
                lock (_cmdLock) { lnaState = _lnaAuto >= 0 ? _lnaAuto : Rx->tunerParams.gain.LNAstate; maxLna = MaxLna(); ifgr = _gainAuto ? Volatile.Read(ref _evGr) : SdrplayStages.Ifgr; }
                SdrplayStages.Live = new SdrplayStages.LiveState(_streaming, SdrplayNative.ModelName(_device.hwVer), lnaState, maxLna, _evLnaGr, ifgr, _evCurrGain, Volatile.Read(ref _overloadAtMs), Volatile.Read(ref _overloadsTotal));
            }
            catch { /* the card just keeps the old reading */ }
        }
        private int _overloadsTotal;

        private unsafe void SetOptionFields()
        {
            var bc = (byte)(SdrplayOptions.BroadcastNotch ? 1 : 0);
            var dab = (byte)(SdrplayOptions.DabNotch ? 1 : 0);
            var bias = (byte)(SdrplayOptions.BiasT ? 1 : 0);
            var antenna = Math.Clamp(SdrplayOptions.Antenna, 0, 2);
            var refOut = SdrplayOptions.RefClockOut ? 1 : 0;
            var ch = Rx;
            _params->devParams->ppm = SdrplayOptions.Ppm;
            _params->devParams->rsp1aParams.rfNotchEnable = bc;
            _params->devParams->rsp1aParams.rfDabNotchEnable = dab;
            ch->rsp1aTunerParams.biasTEnable = bias;
            _params->devParams->rspDxParams.rfNotchEnable = bc;
            _params->devParams->rspDxParams.rfDabNotchEnable = dab;
            _params->devParams->rspDxParams.biasTEnable = bias;
            _params->devParams->rspDxParams.antennaSel = antenna;               // 0 A, 1 B, 2 C
            ch->rsp2TunerParams.rfNotchEnable = bc;
            ch->rsp2TunerParams.biasTEnable = bias;
            ch->rsp2TunerParams.antennaSel = antenna == 1 ? SdrplayNative.Rsp2_Antenna_B : SdrplayNative.Rsp2_Antenna_A;
            ch->rsp2TunerParams.amPortSel = antenna == 2 ? 1 : 0;               // 1 = the Hi-Z port, 0 = the 50 ohm antennas A / B
            _params->devParams->rsp2Params.extRefOutputEn = (byte)refOut;
            ch->rspDuoTunerParams.rfNotchEnable = bc;
            ch->rspDuoTunerParams.rfDabNotchEnable = dab;
            ch->rspDuoTunerParams.biasTEnable = bias;
            ch->rspDuoTunerParams.tuner1AmPortSel = antenna == 1 ? 1 : 0;       // RSPduo: 1 = Hi-Z port of tuner 1 (entries 0 and 1 are tuner 1, entry 2 is tuner 2)
            _params->devParams->rspDuoParams.extRefOutputEn = refOut;
        }

        private double _appliedHwOpt = double.NaN;

        // The user changed an option while the receiver is running: write the fields and tell the API which ones changed.
        private unsafe void OnOptionsChanged()
        {
            if (_disposed) return;
            lock (_cmdLock)
            {
                try
                {
                    var antenna = Math.Clamp(SdrplayOptions.Antenna, 0, 2);
                    var swapped = false;
                    if (_streaming && _device.hwVer == 3 && (antenna == 2) != (_device.tuner == SdrplayNative.Tuner_B))
                    {
                        // RSPduo: the other tuner is wanted (tuner 2 is the third entry). The API swaps the active tuner on the fly.
                        var tuner = _device.tuner;
                        int src;
                        try { src = SdrplayNative.SwapDuoTuner(_device.dev, ref tuner, antenna == 1 ? 1 : 0); }
                        catch (Exception ex) { src = -1; AppLog.Write("SDRplay", $"{_label}: cambio del sintonizzatore non disponibile: {ex.Message}"); }
                        if (src == SdrplayNative.Success) { _device.tuner = tuner; swapped = true; }
                        else AppLog.Write("SDRplay", $"{_label}: cambio del sintonizzatore rifiutato: {SdrplayNative.ErrorText(src)}");
                    }
                    SetOptionFields();
                    if (!_streaming) return;                           // before Init the values are read when Init starts
                    var dev = _device.dev; var tuner2 = _device.tuner;
                    int rc;
                    switch (_device.hwVer)
                    {
                        case 255: case 6:                              // RSP1A, RSP1B
                            rc = SdrplayNative.Update(dev, tuner2, SdrplayNative.Update_Rsp1a_BiasT | SdrplayNative.Update_Rsp1a_RfNotch | SdrplayNative.Update_Rsp1a_RfDabNotch); break;
                        case 2:                                        // RSP2
                            rc = SdrplayNative.Update(dev, tuner2, SdrplayNative.Update_Rsp2_BiasT | SdrplayNative.Update_Rsp2_RfNotch | SdrplayNative.Update_Rsp2_AmPortSelect | SdrplayNative.Update_Rsp2_AntennaControl | SdrplayNative.Update_Rsp2_ExtRefControl); break;
                        case 3:                                        // RSPduo
                            // the Hi-Z / 50 ohm choice of the AM port belongs to tuner 1 only: asking for it on tuner 2 makes the API answer sdrplay_api_OutOfRange and the whole update
                            // (notch included) is refused - a tester's log showed exactly that on "Tuner 2 50 ohm". The notch filters themselves work on both SMA ports.
                            rc = SdrplayNative.Update(dev, tuner2, SdrplayNative.Update_RspDuo_BiasT | SdrplayNative.Update_RspDuo_RfNotch | SdrplayNative.Update_RspDuo_RfDabNotch | (tuner2 == SdrplayNative.Tuner_B ? 0u : SdrplayNative.Update_RspDuo_AmPortSelect) | SdrplayNative.Update_RspDuo_ExtRefControl); break;
                        case 4: case 7:                                // RSPdx, RSPdx-R2
                            rc = SdrplayNative.UpdateExt(dev, tuner2, 0, SdrplayNative.Update_Ext1_RspDx_BiasT | SdrplayNative.Update_Ext1_RspDx_RfNotch | SdrplayNative.Update_Ext1_RspDx_RfDabNotch | SdrplayNative.Update_Ext1_RspDx_AntennaControl); break;
                        default: rc = SdrplayNative.Success; break;    // RSP1: no filters, no antenna power
                    }
                    var rcPpm = SdrplayNative.Update(dev, tuner2, SdrplayNative.Update_Dev_Ppm);
                    if (swapped) { ApplyFrequency(); ApplyGain(); }     // the new tuner has its own channel parameters
                    if (SdrplayOptions.HwRateHz != _appliedHwOpt) { _appliedHwOpt = SdrplayOptions.HwRateHz; _rateChanged = true; }
                    var names = SdrplayOptions.AntennaNames(_device.hwVer);
                    var bad = rc != SdrplayNative.Success ? rc : rcPpm;
                    AppLog.Write("SDRplay", $"{_label}: opzioni aggiornate (notch broadcast {(SdrplayOptions.BroadcastNotch ? "sì" : "no")}, notch DAB {(SdrplayOptions.DabNotch ? "sì" : "no")}, bias-T {(SdrplayOptions.BiasT ? "sì" : "no")}" + (names.Length > 0 ? ", antenna " + names[antenna] : "") + $", uscita clock {(SdrplayOptions.RefClockOut ? "sì" : "no")}, ppm {SdrplayOptions.Ppm:0.###}, campionamento {(SdrplayOptions.HwRateHz > 0 ? (SdrplayOptions.HwRateHz / 1e6).ToString("0.###") + " MS/s" : "automatico")})" + (bad == SdrplayNative.Success ? "" : ": rifiutato: " + SdrplayNative.ErrorText(bad)));
                }
                catch (Exception ex) { AppLog.Write("SDRplay", $"{_label}: aggiornamento delle opzioni fallito: {ex.Message}"); }
            }
        }

        private unsafe bool StartStream(out string error)
        {
            error = "";
            double hwRate;
            lock (_cmdLock)
            {
                hwRate = ChooseHardwareRate(_targetRate);
                _params->devParams->fsFreq.fsHz = hwRate;
                var ch = Rx;
                ch->tunerParams.bwType = ChooseBandwidth(hwRate);
                ch->tunerParams.ifType = SdrplayNative.IfZero;
                // set explicitly what SDR++ and OnAir set (the API's defaults are the same, but they are not ours to assume): automatic local
                // oscillator, normal minimum gain reduction (20 dB), the API's DC offset and I/Q imbalance correction on, no decimation
                ch->tunerParams.loMode = 1;                                         // LO_Auto
                ch->tunerParams.gain.minGr = 20;                                    // NORMAL_MIN_GR
                ch->ctrlParams.dcOffset.DCenable = 1; ch->ctrlParams.dcOffset.IQenable = 1;
                ch->ctrlParams.decimation.enable = 0;
                ch->tunerParams.rfFreq.rfHz = _freqHz;
                _rateChanged = false;
                // The broadcast notch filters (MW/FM and DAB) and the antenna power (bias-T) of the RSP1A / RSP1B / RSP2 / RSPduo / RSPdx follow the
                // user's choice (Sources tab, off by default: the notches would cut exactly the bands the FM and DAB modules listen to).
                // The fields of other models are simply ignored.
                SetOptionFields();
                ch->rspDuoTunerParams.tuner1AmNotchEnable = 0;
                SetGainFields();                                       // AGC and LNA state / IF gain reduction (set before Init: nothing runs yet)
            }
            _queue = Channel.CreateBounded<float[]>(new BoundedChannelOptions(QueueBlocks) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite });
            var dev = _device;
            _streamCb = (xi, xq, p, n, reset, ctx) => OnSamples(xi, xq, n);
            _streamCbB = (xi, xq, p, n, reset, ctx) => { };
            _eventCb = (ev, tuner, p, ctx) => OnEvent(ev, tuner, p);
            var cb = new SdrplayNative.CallbackFnsT
            {
                StreamA = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_streamCb),
                StreamB = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_streamCbB),
                Event = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_eventCb),
            };
            var rc = SdrplayNative.Init(_device.dev, &cb);
            if (rc != SdrplayNative.Success)
            {
                // The API judges the COMBINATION of IF reduction and LNA state: a saved pair can be refused although each part is legal, and the receiver
                // would then be down at every start. Back off to less total reduction and say so, rather than refusing to start.
                int wantedGr, wantedLna;
                lock (_cmdLock) { wantedGr = Rx->tunerParams.gain.gRdB; wantedLna = Rx->tunerParams.gain.LNAstate; }
                var firstError = SdrplayNative.ErrorText(rc);
                var mid = MaxLna() / 2;
                var ladder = new (int gr, int lna, string why)[] { (40, -1, "riduzione IF 40"), (40, mid, "riduzione IF 40 e LNA a metà"), (20, 0, "riduzione IF 20 e LNA al massimo guadagno") };
                foreach (var (gr, lna, why) in ladder)
                {
                    lock (_cmdLock)
                    {
                        Rx->tunerParams.gain.gRdB = gr;
                        if (lna >= 0) { Rx->tunerParams.gain.LNAstate = (byte)lna; _lnaAuto = lna; }
                    }
                    rc = SdrplayNative.Init(_device.dev, &cb);
                    if (rc == SdrplayNative.Success)
                    {
                        AppLog.Write("SDRplay", $"{_label}: la radio ha rifiutato il guadagno (riduzione IF {wantedGr}, LNA {wantedLna}: {firstError}); avviata con {why}");
                        break;
                    }
                }
            }
            if (rc != SdrplayNative.Success)
            {
                error = SdrplayNative.ErrorText(rc);
                AppLog.Write("SDRplay", $"{_label}: avvio del flusso fallito: {error}");
                return false;
            }
            _streaming = true;
            // a moment later (the module has sent its frequency by then) check the settings against what is being listened to, and ask about the aerial
            ScheduleAdvice(_device.hwVer);
            lock (_cmdLock)
            {
                CycleAgc("l'avvio");
                var bands = new[] { SdrplayGainTables.Band.Am, SdrplayGainTables.Band.Vhf, SdrplayGainTables.Band.Band3, SdrplayGainTables.Band.Band45, SdrplayGainTables.Band.LBand };
                var states = string.Join(", ", Array.ConvertAll(bands, b => $"{b} {SdrplayGainTables.MaxLnaState(_device.hwVer, b) + 1}"));
                var g = Rx->tunerParams.gain;
                AppLog.Write("SDRplay", $"{_label}: aperto {SdrplayNative.ModelName(_device.hwVer)} (hwVer {_device.hwVer}), API {SdrplayNative.ApiVersion:0.00}; stati LNA per banda: {states}; partito con riduzione IF {g.gRdB}, LNA {g.LNAstate}, {hwRate / 1e6:0.###} MS/s; opzioni: notch FM {(SdrplayOptions.BroadcastNotch ? "sì" : "no")}, notch DAB {(SdrplayOptions.DabNotch ? "sì" : "no")}, bias-T {(SdrplayOptions.BiasT ? "sì" : "no")}, antenna {SdrplayOptions.Antenna}, ppm {SdrplayOptions.Ppm:0.###}");
            }
            return true;
        }

        private void ScheduleAdvice(byte hwVer) =>
            _ = Task.Run(async () => { await Task.Delay(1500); if (_streaming && !_disposed) SdrplayAdvisor.Check(hwVer, Interlocked.Read(ref _freqHz)); });

        private unsafe void StopStream()
        {
            if (!_streaming) return;
            _streaming = false;
            try { SdrplayNative.Uninit(_device.dev); } catch { }
            _queue?.Writer.TryComplete();
        }

        private unsafe void StreamLoop(NetworkStream stream, CancellationToken token)
        {
            IqResampler? resampler = null;
            double hwRate = 0, outRate = 0;
            var rs = Array.Empty<float>();
            float scale = 0, scaleWide = 0;
            var wideBuf = new byte[65536];
            long total = 0, blocks = 0;

            void Reconfigure()
            {
                double target;
                lock (_cmdLock) { target = _targetRate; }
                hwRate = ChooseHardwareRate(target);
                resampler = Math.Abs(hwRate - target) > 1 ? new IqResampler(hwRate, target) : null;
                outRate = target;
                if (resampler != null) AppLog.Write("SDRplay", $"{_label}: ricevitore a {hwRate / 1e6:0.###} MS/s, riportato a {target / 1e6:0.###} MS/s");
            }

            try
            {
                if (!StartStream(out var err)) { _deviceFailed = true; return; }
                Reconfigure();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var reader = _queue!.Reader;
                var outBuf = new byte[65536];
                var nextGainLog = 5.0;                                // seconds on the clock: first line after 5 s, then every 30 s
                double lvSum = 0; long lvN = 0; var lvClock = System.Diagnostics.Stopwatch.StartNew();
                var nextDiag = 5.0; long dgIn = Interlocked.Read(ref _inSamples), dgOut = 0, dgDrop = Interlocked.Read(ref _dropBlocks), dgBlocks = Interlocked.Read(ref _inBlocks);     // the counters live as long as the server: start from where they are
                Interlocked.Exchange(ref _maxQueue, 0); double dgSum = 0, dgPk = 0; long dgN = 0; var dgClock = System.Diagnostics.Stopwatch.StartNew();
                byte[]? outCap = null; var outFill = 0; var snippetsDone = false;
                HubDiag.RaiseStarted(_label);
                while (!token.IsCancellationRequested)
                {
                    AutoLnaTick();
                    PublishLive();
                    if (clock.Elapsed.TotalSeconds >= nextGainLog)
                    {
                        nextGainLog = clock.Elapsed.TotalSeconds + 30;
                        LogGain();
                    }
                    if (clock.Elapsed.TotalSeconds >= nextDiag)
                    {
                        // what really flows, every 5 s: samples per second in (hardware) and out (module), dropped blocks, level before resampling
                        nextDiag = clock.Elapsed.TotalSeconds + 5;
                        var dt = dgClock.Elapsed.TotalSeconds; dgClock.Restart();
                        var inNow = Interlocked.Read(ref _inSamples); var dropNow = Interlocked.Read(ref _dropBlocks);
                        AppLog.Write("SDRplay", $"{_label}: flusso {(inNow - dgIn) / dt / 1e6:0.###} MS/s dal ricevitore (atteso {hwRate / 1e6:0.###}), {dgOut / dt / 1e6:0.###} MS/s al modulo (atteso {outRate / 1e6:0.###}), blocchi persi {dropNow - dgDrop}, blocchi {(Interlocked.Read(ref _inBlocks) - dgBlocks) / dt:0}/s, coda massima {Interlocked.Exchange(ref _maxQueue, 0)}/{QueueBlocks}, livello prima del ricampionamento: efficace {(dgN > 0 ? Math.Sqrt(dgSum / dgN) : 0):0.0000}, picco {dgPk:0.000} (fondo scala 1), {_freqHz / 1e6:0.######} MHz, scala 8 bit {scale:0.###}");
                        dgIn = inNow; dgBlocks = Interlocked.Read(ref _inBlocks); dgDrop = dropNow; dgOut = 0; dgSum = 0; dgPk = 0; dgN = 0;
                        if (HubDiag.Collect && !snippetsDone && clock.Elapsed.TotalSeconds >= 12)
                        {
                            snippetsDone = true;
                            _rawRate = hwRate; outRate = outRate > 0 ? outRate : hwRate;
                            _rawFill = 0; _rawCap = new short[2 * 262144];                       // ~0.1 s at 2.4 MS/s, 1 MB
                            outCap = new byte[Math.Min(2_000_000, (int)(2 * outRate))]; outFill = 0;   // up to 1 s at the module's rate, 2 MB max
                        }
                    }
                    if (_rateChanged)
                    {
                        // a new rate: the filter and the sample rate are updated in place, then the resampler follows
                        lock (_cmdLock)
                        {
                            hwRate = ChooseHardwareRate(_targetRate);
                            _params->devParams->fsFreq.fsHz = hwRate;
                            Rx->tunerParams.bwType = ChooseBandwidth(hwRate);
                            _rateChanged = false;
                        }
                        Update(SdrplayNative.Update_Dev_Fs | SdrplayNative.Update_Tuner_BwType);
                        Reconfigure();
                    }
                    if (!reader.WaitToReadAsync(token).AsTask().Wait(200, token)) { if (_deviceFailed) break; continue; }
                    while (reader.TryRead(out var f))
                    {
                        var n = f.Length / 2;
                        for (var i = 0; i < f.Length; i++) { var a = Math.Abs(f[i]); dgSum += (double)f[i] * f[i]; if (a > dgPk) dgPk = a; }
                        lvN += f.Length;
                        for (var i = 0; i < f.Length; i++) lvSum += (double)f[i] * f[i];
                        if (lvClock.ElapsedMilliseconds >= 1000 && lvN > 0) { Volatile.Write(ref _levelCdb, (int)Math.Round(1000 * Math.Log10(Math.Max(2 * lvSum / lvN, 1e-12)))); lvSum = 0; lvN = 0; lvClock.Restart(); }
                        dgN += f.Length;
                        float[] src = f; var count = n;
                        if (resampler != null)
                        {
                            var need = 2 * resampler.MaxOutput(n) + 16;
                            if (rs.Length < need) rs = new float[need];
                            count = resampler.Process(f, n, rs); src = rs;
                        }
                        if (count == 0) continue;
                        dgOut += count;
                        if (outBuf.Length < 2 * count) outBuf = new byte[2 * count];
                        SoapySdrServer.Quantize(src, count, outBuf, ref scale);          // 8 bits: the level meter, and the clients that read 8 bits
                        if (outCap != null)
                        {
                            var take = Math.Min(2 * count, outCap.Length - outFill); Buffer.BlockCopy(outBuf, 0, outCap, outFill, take); outFill += take;
                            if (outFill >= outCap.Length) { var done = outCap; outCap = null; HubDiag.RaiseSnippet("iq-out", $"module {outRate / 1e6:0.###} MS/s, uint8 I/Q interleaved (already quantised, scale {scale:0.###}), {_freqHz / 1e6:0.######} MHz", done); }
                        }
                        _meter.DigitalGainDb = 20 * Math.Log10(scale);
                        _meter.Feed(outBuf, 2 * count);
                        if (_wide)
                        {
                            if (wideBuf.Length < 4 * count) wideBuf = new byte[4 * count];
                            IqWide.ToInt16(src, count, wideBuf, ref scaleWide);
                            stream.Write(wideBuf, 0, 4 * count);
                            total += 4 * count;
                        }
                        else { stream.Write(outBuf, 0, 2 * count); total += 2 * count; }
                        blocks++;
                    }
                    if (_deviceFailed) break;
                }
                if (clock.Elapsed.TotalSeconds > 1)
                    Console.WriteLine($"[sdrplay {_index}] sessione: {total / 1e6:F1} MB in {clock.Elapsed.TotalSeconds:F1}s = {total / clock.Elapsed.TotalSeconds / 1e6:F2} MB/s");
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
            SdrplayOptions.Changed -= OnOptionsChanged;
            SdrplayStages.Changed -= OnStagesChanged;
            SdrplayStages.Live = null;
            _lifetime.Cancel();
            try { _listener.Stop(); } catch { }
            try { _currentClient?.Dispose(); } catch { }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(3)); } catch { }
            StopStream();
            try { SdrplayNative.Release(ref _device); } catch { }
            Console.WriteLine($"[sdrplay {_index}] ricevitore chiuso");
        }

        private static void WriteBe32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value >> 24); buf[offset + 1] = (byte)(value >> 16); buf[offset + 2] = (byte)(value >> 8); buf[offset + 3] = (byte)value;
        }

        private static uint ReadBe32(byte[] buf, int offset) =>
            ((uint)buf[offset] << 24) | ((uint)buf[offset + 1] << 16) | ((uint)buf[offset + 2] << 8) | buf[offset + 3];
    }
}
