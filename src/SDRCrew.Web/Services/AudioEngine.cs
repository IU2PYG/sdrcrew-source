using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services
{
    // Generic tunable audio receiver (the "ricevitore radioamatoriale" module: CW/LSB/USB/AM,
    // narrowband FM and wideband/broadcast FM as explicit, user-picked modes). It is a client of the
    // always-open dongle hub (RtlTcpHub): it pulls raw IQ over rtl_tcp and demodulates in software
    // (Demodulator), instead of spawning rtl_fm.exe - so starting, stopping, retuning or changing
    // gain never touches the USB device, and everything is applied instantly over the live
    // connection. The resulting PCM is fanned out to any number of subscribed HTTP responses (see
    // /api/radio/stream in Startup.cs), each of which wraps it in a streaming WAV container.
    public class AudioEngine : IDisposable
    {
        private const int BlockSamples = 4096;

        private TcpClient? _client;
        private NetworkStream? _stream;
        private volatile bool _running;
        private readonly object _controlLock = new();
        private readonly Demodulator _demod = new();
        // RDS (station name / RadioText) for wide-band FM, decoded from the same IQ stream.
        public RdsDecoder Rds { get; } = new();
        private readonly object _demodLock = new();
        private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _subscribers = new();
        private CancellationTokenSource? _cts;

        public bool IsRunning => _running;
        public int DeviceIndex { get; private set; }
        public DemodMode Mode { get; private set; }
        public long FrequencyHz { get; private set; }
        public int SampleRateHz => _demod.CurrentOutputSampleRateHz;

        public bool GainAuto { get; private set; } = true;
        public int ManualGainTenthsDb { get; private set; } = 364;
        public bool RtlAgc { get; private set; }
        public bool OffsetTuning { get; private set; }
        public int DirectSamplingMode { get; private set; }
        public int FrequencyCorrectionPpm { get; private set; }

        public async Task StartAsync(int deviceIndex, DemodMode mode, long frequencyHz)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo radio è già in esecuzione.", "The radio module is already running."));
            if (mode != DemodMode.Usb && mode != DemodMode.Lsb && mode != DemodMode.Cw && mode != DemodMode.Fsk &&
                mode != DemodMode.Am && mode != DemodMode.Wfm && mode != DemodMode.Nfm)
                throw new ArgumentException(Loc.T("Modo di demodulazione non supportato: ", "Unsupported demodulation mode: ") + mode);

            DeviceIndex = deviceIndex;
            Mode = mode;
            FrequencyHz = frequencyHz;
            lock (_demodLock) { _demod.SetMode(mode); }
            Rds.Reset();

            var client = await RtlTcp.ConnectAsync(deviceIndex);
            var stream = client.GetStream();
            RtlTcp.Send(stream, RtlTcp.CmdSampleRate, Demodulator.InputSampleRateHz);
            // Direct sampling (and the other source settings) must reach librtlsdr before the
            // center-frequency command - see SpectrumEngine.ReadLoop for the full explanation of why
            // tuning first leaves a fake "locked" spike on HF when direct sampling was requested.
            ApplySourceSettings(stream);
            RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, frequencyHz);

            _client = client;
            _stream = stream;
            _cts = new CancellationTokenSource();
            _running = true;
            _ = ReadLoopAsync(client, stream, _cts.Token);
        }

        // Retune and mode change are just live commands / local state - no process restart, so
        // already-connected audio listeners keep their stream (compare Stop(), which clears them).
        public void Retune(DemodMode mode, long frequencyHz)
        {
            if (!IsRunning) throw new InvalidOperationException(Loc.T("Il modulo radio non è in esecuzione.", "The radio module is not running."));
            lock (_demodLock)
            {
                Mode = mode;
                _demod.SetMode(mode);
            }
            if (frequencyHz != FrequencyHz) Rds.Reset(); // a different station: old PI/PS/RadioText and locks no longer apply
            FrequencyHz = frequencyHz;
            lock (_controlLock)
            {
                if (_stream != null) RtlTcp.Send(_stream, RtlTcp.CmdCenterFreq, frequencyHz);
            }
        }

        public void SetSourceSettings(bool gainAuto, int manualGainTenthsDb, bool rtlAgc,
            bool offsetTuning, int directSamplingMode, int frequencyCorrectionPpm)
        {
            GainAuto = gainAuto;
            if (!gainAuto)
                ManualGainTenthsDb = SpectrumEngine.TunerGainStepsTenthsDb
                    .OrderBy(g => Math.Abs(g - manualGainTenthsDb)).First();
            RtlAgc = rtlAgc;
            OffsetTuning = offsetTuning;
            DirectSamplingMode = directSamplingMode;
            FrequencyCorrectionPpm = frequencyCorrectionPpm;

            lock (_controlLock)
            {
                if (_stream != null) ApplySourceSettings(_stream);
            }
        }

        private void ApplySourceSettings(NetworkStream stream)
        {
            RtlTcp.Send(stream, RtlTcp.CmdGainMode, GainAuto ? 0 : 1);
            if (!GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, ManualGainTenthsDb);
            RtlTcp.Send(stream, RtlTcp.CmdAgcMode, RtlAgc ? 1 : 0);
            RtlTcp.Send(stream, RtlTcp.CmdOffsetTuning, OffsetTuning ? 1 : 0);
            RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, DirectSamplingMode);
            RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, FrequencyCorrectionPpm);
        }

        public void Stop()
        {
            _cts?.Cancel();
            _running = false;
            var client = _client;
            _client = null;
            lock (_controlLock) { _stream = null; }
            try { client?.Dispose(); } catch { /* best effort */ }
            foreach (var kv in _subscribers) kv.Value.Writer.TryComplete();
            _subscribers.Clear();
        }

        public (Guid Id, ChannelReader<byte[]> Reader) Subscribe()
        {
            var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            var id = Guid.NewGuid();
            _subscribers[id] = channel;
            return (id, channel.Reader);
        }

        public void Unsubscribe(Guid id)
        {
            if (_subscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
        }

        private async Task ReadLoopAsync(TcpClient client, NetworkStream stream, CancellationToken token)
        {
            var iq = new byte[BlockSamples * 2];
            var pcm = new List<short>(1024);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await RtlTcp.ReadExactAsync(stream, iq, token);

                    if (Mode == DemodMode.Wfm) Rds.Process(iq, BlockSamples);

                    int flushSamples;
                    lock (_demodLock)
                    {
                        _demod.Process(iq, BlockSamples, pcm);
                        flushSamples = _demod.CurrentOutputSampleRateHz / 50; // ~20ms per push
                    }
                    if (pcm.Count >= flushSamples)
                    {
                        var bytes = new byte[pcm.Count * 2];
                        Buffer.BlockCopy(pcm.ToArray(), 0, bytes, 0, bytes.Length);
                        foreach (var kv in _subscribers) kv.Value.Writer.TryWrite(bytes);
                        pcm.Clear();
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                if (ReferenceEquals(_client, client)) _running = false;
            }
        }

        public void Dispose() => Stop();
    }
}
