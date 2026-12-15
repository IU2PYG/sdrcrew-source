using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Numerics;
using System.Threading;
using SDRCrew.Web.Services.Scanner;
using System.Threading.Channels;
using System.Threading.Tasks;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services
{
    // Waterfall/FFT spectrum viewer. Spawns rtl_tcp (bundled with PothosSDR) as a child process
    // - it just streams raw 8-bit interleaved I/Q samples over a local TCP socket, no DSP of its
    // own - then this class connects to it, runs a Hann-windowed FFT per block, and publishes
    // downsampled power-spectrum rows over SSE for the browser to paint as a waterfall canvas.
    // One published power-spectrum row (dB per display bin, low frequency first, tuned frequency in the middle).
    /// <summary>One spectrum row. Smooth (when present) is the same row averaged over time: the display uses it for the trace and the noise floor, Bins stays raw for the waterfall.</summary>
    public record SpectrumRow(double[] Bins, long CenterFrequencyHz, int SampleRateHz, double[]? Smooth = null);

    public class SpectrumEngine : IDisposable
    {
        private const int FftSize = 2048;
        private const int DisplayBins = 512;
        private const int DefaultSampleRateHz = 2_048_000;
        public const int CaptureSampleRateHz = DefaultSampleRateHz;
        // The dongle's sample rate: 2.048 MS/s, or 1.024 MS/s when asked for (less USB traffic and CPU on slow PCs). The decoders,
        // IQ file playback and the HackRF stages are built for 2.048 MS/s, so only the plain audio + spectrum use goes lower.
        private int _rate = DefaultSampleRateHz;
        private int _requestedRate = DefaultSampleRateHz;
        private int SampleRateHz => _rate;
        /// <summary>1_024_000 or 2_048_000; takes effect the next time the receiver starts.</summary>
        public int ReceiveRateHz { get => _requestedRate; set => _requestedRate = value == 1_024_000 ? 1_024_000 : DefaultSampleRateHz; }
        private static readonly TimeSpan PublishInterval = TimeSpan.FromMilliseconds(100);
        // The display (waterfall) gets its own, finer rows: a 16384-point FFT over the last 8 ms of IQ (125 Hz per bin) 25 times a second,
        // 8192 bins. The old rows (512 bins, 10 a second) stay for everything else (phone, Milsat sweep, squelch timing).
        private static readonly TimeSpan FineInterval = TimeSpan.FromMilliseconds(40);
        private const int FineBins = 8192;
        private double[]? _fineSmoothed;
        public event Action<SpectrumRow>? FineRowUpdated;

        private readonly EventBroadcaster _broadcaster;
        // Linear-power exponential moving average per display bin, carried across published rows.
        // A single 2048-point FFT snapshot is an inherently noisy power estimate (a raw periodogram
        // bin for stationary noise is chi-squared with only 2 degrees of freedom - easily 5+ dB of
        // spread from its true mean), and publishing one snapshot per row - done for CPU reasons, see
        // ReadLoop's comment on why FFTs aren't run on every incoming block - meant the "noise floor"
        // shown was really the max of ~512 already-noisy single-sample estimates: biased well above
        // the true average and only ~20-25 dB below genuine signal peaks, instead of the 40+ dB gap a
        // properly averaged spectrum (any reference SDR app) shows. Smoothing over a handful of rows
        // in the linear power domain (must happen before the dB conversion, not after) gets that
        // averaging back at negligible CPU cost - no extra FFTs, just one multiply-add per display bin.
        private double[]? _smoothedPower;
        private TcpClient? _client;
        private volatile bool _running;
        private CancellationTokenSource? _cts;
        private Task? _readLoop;
        private NetworkStream? _controlStream;
        private readonly object _controlLock = new();

        // Software demod on the same IQ stream used for the FFT (see Demodulator.cs) - this is
        // what makes the spectrum view listenable on a single dongle, no second rtl_fm needed.
        private readonly Demodulator _demod = new();
        private readonly object _demodLock = new();
        private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _audioSubscribers = new();
        private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _rawSubscribers = new();   // audio before the neural noise suppression, for speech-to-text

        // RDS (station name / RadioText) - only meaningful in Wfm mode, runs off the same IQ.
        private readonly RdsDecoder _rds = new();
        public RdsDecoder Rds => _rds;

        // ----- IQ recording (WAV, see IqRecorder) and playback of an IQ recording instead of the dongle -----
        private readonly IqRecorder _recorder = new();
        public IqRecorder Recorder => _recorder;

        private bool _fileMode;
        private long _fileCenterHz;
        private double _fileOffsetHz;             // tuned frequency minus the recording's centre
        private volatile bool _filePaused;
        private double _seekSeconds = -1;
        private long _fileFrames, _filePosFrames;

        public bool IsFilePlayback => _fileMode;
        public string? FilePath { get; private set; }
        public long FileCenterHz => _fileCenterHz;
        public double FileDurationSeconds => _fileFrames / (double)SampleRateHz;
        public double FilePositionSeconds => Interlocked.Read(ref _filePosFrames) / (double)SampleRateHz;
        public bool FilePaused { get => _filePaused; set => _filePaused = value; }
        public bool FileLoop { get; set; } = true;
        public void SeekFile(double seconds) => _seekSeconds = Math.Clamp(seconds, 0, Math.Max(0, FileDurationSeconds));

        public string StartRecording(string folder)
        {
            if (!IsRunning) throw new InvalidOperationException(Loc.T("Avvia prima lo spettro.", "Start the spectrum first."));
            if (_fileMode) throw new InvalidOperationException(Loc.T("Non si registra mentre si riascolta un file.", "Cannot record while playing back a file."));
            return _recorder.Start(folder, CenterFrequencyHz, SampleRateHz);
        }

        public void StopRecording() => _recorder.Stop();

        // A wide-band receiver (HackRF) can be run at 2, 4, 8 or 16 times the 2.048 MS/s the demodulator and the decoders are built for:
        // the spectrum is then computed on the wide block, and a decimated copy centred on the tuned frequency feeds everything else.
        private int _decim = 1;
        /// <summary>The sample rate of the live capture (the displayed span); recordings and the decoders stay at 2.048 MS/s.</summary>
        public int CaptureRateHz => _fileMode ? SampleRateHz : SampleRateHz * _decim;

        private sealed class Pipeline
        {
            public readonly int Decim;
            public readonly int N;                                   // samples in one block read from the receiver
            public readonly int SpecBlocks, SpecN;                   // blocks used by one spectrum FFT, and its length
            public readonly Complex[] Fft;
            private readonly byte[] _ring;
            private float[]? _ringF;                                 // the same, as floats, when the receiver delivers more than 8 bits
            private int _ringPos, _filled;
            public DateTime LastFine = DateTime.MinValue;
            public readonly double[] Hann;
            public readonly List<short> Pcm = new(256);
            public readonly List<short> RawPcm = new(256);
            public DateTime LastPublish = DateTime.MinValue;

            // decimation by 2 per stage with a 7-tap half-band filter, state kept from block to block
            public readonly byte[] Narrow = new byte[FftSize * 2];
            private readonly int _stages;
            private readonly float[][] _bufI = new float[2][], _bufQ = new float[2][];
            private readonly float[][] _histI, _histQ;

            public Pipeline(int decim = 1)
            {
                Decim = decim; N = FftSize * decim;
                SpecBlocks = decim == 1 ? 8 : 1; SpecN = N * SpecBlocks;
                Fft = new Complex[SpecN];
                Hann = BuildHannWindow(SpecN);
                _ring = new byte[SpecN * 2];
                _stages = decim switch { 2 => 1, 4 => 2, 8 => 3, _ => 0 };
                if (_stages == 0) { _histI = _histQ = Array.Empty<float[]>(); return; }
                for (var b = 0; b < 2; b++) { _bufI[b] = new float[N + 6]; _bufQ[b] = new float[N + 6]; }
                _histI = new float[_stages][]; _histQ = new float[_stages][];
                for (var s = 0; s < _stages; s++) { _histI[s] = new float[6]; _histQ[s] = new float[6]; }
            }

            public bool Ready => _filled >= SpecBlocks;

            /// <summary>Wide samples (+-1): kept as floats, for the spectrum only.</summary>
            public void PushF(float[] x)
            {
                _ringF ??= new float[SpecN * 2];
                var n = N * 2;
                Array.Copy(x, 0, _ringF, _ringPos, n);
                _ringPos = (_ringPos + n) % _ringF.Length;
                if (_filled < SpecBlocks) _filled++;
            }

            /// <summary>Keeps the last SpecBlocks blocks of IQ.</summary>
            public void Push(byte[] wide)
            {
                var bytes = N * 2;
                Buffer.BlockCopy(wide, 0, _ring, _ringPos, bytes);
                _ringPos = (_ringPos + bytes) % _ring.Length;
                if (_filled < SpecBlocks) _filled++;
            }

            /// <summary>The kept IQ, oldest first, DC removed and windowed, into Fft.</summary>
            public void FillFft()
            {
                if (_ringF != null) { FillFftF(); return; }
                var len = _ring.Length;
                double dcI = 0, dcQ = 0;
                for (var i = 0; i < SpecN; i++) { dcI += _ring[2 * i]; dcQ += _ring[2 * i + 1]; }
                dcI /= SpecN; dcQ /= SpecN;
                var pos = _ringPos;                                   // the oldest byte
                for (var i = 0; i < SpecN; i++)
                {
                    var re = (_ring[pos] - dcI) / 127.5;
                    var im = (_ring[pos + 1] - dcQ) / 127.5;
                    pos += 2; if (pos >= len) pos = 0;
                    var w = Hann[i];
                    Fft[i] = new Complex(re * w, im * w);
                }
            }

            private void FillFftF()
            {
                var r = _ringF!; var len = r.Length;
                double dcI = 0, dcQ = 0;
                for (var i = 0; i < SpecN; i++) { dcI += r[2 * i]; dcQ += r[2 * i + 1]; }
                dcI /= SpecN; dcQ /= SpecN;
                var pos = _ringPos;
                for (var i = 0; i < SpecN; i++)
                {
                    var re = r[pos] - dcI; var im = r[pos + 1] - dcQ;
                    pos += 2; if (pos >= len) pos = 0;
                    var w = Hann[i];
                    Fft[i] = new Complex(re * w, im * w);
                }
            }

            /// <summary>wide (N samples of unsigned 8-bit IQ) to Narrow (FftSize samples), low-passed to the narrow Nyquist band.</summary>
            public void Decimate(byte[] wide)
            {
                var m = N;
                var ai = _bufI[0]; var aq = _bufQ[0];
                for (var i = 0; i < m; i++) { ai[6 + i] = wide[2 * i] - 127.5f; aq[6 + i] = wide[2 * i + 1] - 127.5f; }
                var cur = 0;
                for (var s = 0; s < _stages; s++)
                {
                    var si = _bufI[cur]; var sq = _bufQ[cur];
                    var di = _bufI[1 - cur]; var dq = _bufQ[1 - cur];
                    Array.Copy(_histI[s], 0, si, 0, 6); Array.Copy(_histQ[s], 0, sq, 0, 6);
                    Array.Copy(si, m, _histI[s], 0, 6); Array.Copy(sq, m, _histQ[s], 0, 6);
                    var half = m / 2;
                    for (var j = 0; j < half; j++)
                    {
                        var p = 2 * j;
                        di[6 + j] = (9f * (si[p + 2] + si[p + 4]) + 16f * si[p + 3] - si[p] - si[p + 6]) * (1f / 32);
                        dq[6 + j] = (9f * (sq[p + 2] + sq[p + 4]) + 16f * sq[p + 3] - sq[p] - sq[p + 6]) * (1f / 32);
                    }
                    m = half; cur = 1 - cur;
                }
                var oi = _bufI[cur]; var oq = _bufQ[cur];
                for (var i = 0; i < FftSize; i++)
                {
                    Narrow[2 * i] = (byte)Math.Clamp((int)Math.Round(oi[6 + i] + 127.5f), 0, 255);
                    Narrow[2 * i + 1] = (byte)Math.Clamp((int)Math.Round(oq[6 + i] + 127.5f), 0, 255);
                }
            }
        }

        public int HackrfRateFactor { get; private set; } = 1;
        /// <summary>HackRF only: 1, 2, 4 or 8 times 2.048 MS/s; takes effect the next time the spectrum starts.</summary>
        public void SetHackrfRateFactor(int factor) => HackrfRateFactor = factor is 2 or 4 or 8 ? factor : 1;

        // Raised on the read-loop thread for every published row (~10 Hz), in addition to the SSE event the web tab uses.
        public event Action<SpectrumRow>? RowUpdated;

        /// <summary>Raised on the read-loop thread for every block of raw IQ (unsigned 8-bit, interleaved) and its length in IQ pairs. The buffer is reused: process it before returning.</summary>
        public event Action<byte[], int>? IqBlock;

        // True while this engine holds its connection to the hub's rtl_tcp. The read loop clears
        // it on its own when the stream dies (device unplugged, rtl_tcp crashed) so
        // ModuleManager's stale-claim check still notices without going through Stop().
        public bool IsRunning => _running;
        public int DeviceIndex { get; private set; }
        public long CenterFrequencyHz { get; private set; }
        public DemodMode AudioMode { get; private set; } = DemodMode.Wfm;
        public int AudioSampleRateHz => _demod.CurrentOutputSampleRateHz;

        // Source (tuner/dongle) settings - sent live over the rtl_tcp control connection,
        // same as Retune(): no process restart. Values persist across Start/Stop like
        // CenterFrequencyHz/AudioMode already do, so re-starting keeps your last settings.
        // Real gain steps for the R820T/R820T2 tuner (the one on every common RTL-SDR dongle),
        // in tenths of dB - taken from a live rtl_test run, not the datasheet, since librtlsdr
        // only accepts one of these exact values for SET_GAIN.
        public static readonly int[] TunerGainStepsTenthsDb =
        {
            0, 9, 14, 27, 37, 77, 87, 125, 144, 157, 166, 197, 207, 229, 254, 280,
            297, 328, 338, 364, 372, 386, 402, 421, 434, 439, 445, 480, 496,
        };

        // Channel filter width (0 = mode default) and squelch (0 = off .. 100) for the built-in demodulator.
        public int BandwidthHz { get; private set; }
        public int SquelchPercent { get; private set; }
        // Signal-to-noise of the tuned channel (dB over the median bin) and whether the squelch lets audio through.
        public double ChannelSnrDb { get; private set; }
        // Absolute power inside the demodulation channel, in dB relative to the ADC's full scale (a full-scale complex tone = 0 dBFS).
        // What the S-meter turns into an (estimated) dBm - the RTL-SDR itself is not calibrated.
        public double ChannelPowerDbfs { get; private set; } = -120;
        /// <summary>Width of the channel (Hz) that <see cref="ChannelPowerDbfs"/> is the power of, and the sample rate it was measured at: the S-meter needs them to take the converter's noise off.</summary>
        public double ChannelBandwidthHz { get; private set; }
        public double ChannelSampleRateHz { get; private set; }
        public bool SquelchIsOpen => _demod.SquelchOpen;

        // CTCSS / DCS of the tuned channel (NFM only), with the same analyser the scanner uses. Fed only while a signal is there;
        // what it finds stays until the signal has been gone for a while or the tuning changes.
        private readonly ToneAnalyzer _tones = new();
        private readonly List<float> _toneBlock = new(4096);
        private ToneReport _toneLatched = ToneReport.Empty;
        private long _toneLastSeen;
        public ToneReport Tones => _toneLatched;
        private void ResetTones() { _tones.Reset(); _toneLatched = ToneReport.Empty; _toneBlock.Clear(); _demod.ToneTap = null; }
        private int _squelchHold;

        public void SetBandwidth(int hz)
        {
            BandwidthHz = Math.Max(0, hz);
            lock (_demodLock) { _demod.BandwidthHz = BandwidthHz; }
        }

        // CW / FSK passband shift (Hz from the tuned frequency) and CW tone pitch; see Demodulator.ShiftHz
        public int ShiftHz { get; private set; }
        public void SetShift(int hz, int pitchHz)
        {
            ShiftHz = hz;
            lock (_demodLock) { _demod.ShiftHz = hz; _demod.CwPitchHz = pitchHz; }
        }

        /// <summary>CW auto-tune: listens for about a second and returns the strongest narrow carrier near the tuned frequency (Hz, positive = above) and its level over the floor; null if nothing came.</summary>
        public async System.Threading.Tasks.Task<(double Hz, double SnrDb)?> MeasureCarrierAsync(double searchHz)
        {
            lock (_demodLock) { _demod.StartProbe(); }
            var end = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < end)
            {
                await System.Threading.Tasks.Task.Delay(100);
                lock (_demodLock) { if (_demod.ProbeReady) return _demod.ProbeResult(searchHz); }
            }
            lock (_demodLock) { _demod.CancelProbe(); }
            return null;
        }

        public void SetSquelch(int percent)
        {
            SquelchPercent = Math.Clamp(percent, 0, 100);
            if (SquelchPercent == 0) _demod.SquelchOpen = true;
            _demod.CarrierMute = SquelchPercent > 0;
        }

        // ----- AF DSP: Notch / Contour / Noise Blanker / DNR (see Demodulator.cs for how each works) -----
        public bool NotchEnabled { get; private set; }
        public double NotchFrequencyHz { get; private set; } = 1_000;
        public bool ContourEnabled { get; private set; }
        public double ContourFrequencyHz { get; private set; } = 1_600;
        public double ContourGainDb { get; private set; } = -12;
        public int NoiseBlankerLevel { get; private set; }
        public int DnrLevel { get; private set; }
        public int NeuralLevel { get; private set; }
        public bool NeuralAvailable => NeuralDenoiser.IsAvailable;

        public void SetNotch(bool enabled, double frequencyHz)
        {
            NotchEnabled = enabled; NotchFrequencyHz = frequencyHz;
            lock (_demodLock) { _demod.NotchEnabled = enabled; _demod.NotchFrequencyHz = frequencyHz; }
        }

        public void SetContour(bool enabled, double frequencyHz, double gainDb)
        {
            ContourEnabled = enabled; ContourFrequencyHz = frequencyHz; ContourGainDb = gainDb;
            lock (_demodLock) { _demod.ContourEnabled = enabled; _demod.ContourFrequencyHz = frequencyHz; _demod.ContourGainDb = gainDb; }
        }

        public void SetNoiseBlanker(int level)
        {
            NoiseBlankerLevel = Math.Clamp(level, 0, 10);
            lock (_demodLock) { _demod.NoiseBlankerLevel = NoiseBlankerLevel; }
        }

        public void SetAgc(bool off, int manualGainDb)
        {
            lock (_demodLock) { _demod.AgcOff = off; _demod.ManualGain = Math.Pow(10, Math.Clamp(manualGainDb, 0, 80) / 20.0); }
        }

        public void SetDnr(int level)
        {
            DnrLevel = Math.Clamp(level, 0, 10);
            lock (_demodLock) { _demod.DnrLevel = DnrLevel; }
        }

        public void SetNeural(int level)
        {
            NeuralLevel = Math.Clamp(level, 0, 10);
            lock (_demodLock) { _demod.NeuralLevel = NeuralLevel; }
        }

        public bool GainAuto { get; private set; } = true;
        public int ManualGainTenthsDb { get; private set; } = 364; // 36.4dB - a reasonable mid/high default
        public bool RtlAgc { get; private set; }
        public bool OffsetTuning { get; private set; }
        public int DirectSamplingMode { get; private set; } // 0=off, 1=direct I, 2=direct Q
        public int FrequencyCorrectionPpm { get; private set; }

        public SpectrumEngine(EventBroadcaster broadcaster)
        {
            _broadcaster = broadcaster;
        }

        public async Task StartAsync(int deviceIndex, long centerFrequencyHz)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Lo spettro è già in esecuzione.", "The spectrum is already running."));

            DeviceIndex = deviceIndex;
            CenterFrequencyHz = centerFrequencyHz;
            lock (_demodLock) { _demod.SetMode(AudioMode); }
            _rds.Reset();
            _smoothedPower = null; _fineSmoothed = null;

            var port = await RtlTcpHub.Instance.EnsureAsync(deviceIndex);

            var client = new TcpClient();
            var attempts = 0;
            while (true)
            {
                attempts++;
                try { await client.ConnectAsync(IPAddress.Loopback, port); break; }
                catch (SocketException)
                {
                    if (!RtlTcpHub.Instance.IsAlive(deviceIndex) || attempts > 30)
                    {
                        client.Dispose();
                        throw new InvalidOperationException(Loc.T("Impossibile connettersi a rtl_tcp: dongle non disponibile o driver non WinUSB (vedi Zadig).", "Cannot connect to rtl_tcp: dongle not available or driver is not WinUSB (see Zadig)."));
                    }
                    await Task.Delay(100);
                }
            }

            _client = client;
            _running = true;
            _cts = new CancellationTokenSource();
            _readLoop = Task.Run(() => ReadLoop(client, _cts.Token));
        }

        public void Stop()
        {
            _recorder.Stop();
            _cts?.Cancel();
            _running = false;
            var client = _client;
            _client = null;
            // Closing the socket is all it takes to hand the dongle back - the hub's rtl_tcp stays
            // alive and open on the USB device for whoever connects next.
            try { client?.Dispose(); } catch { /* best effort */ }
            lock (_controlLock) { _controlStream = null; }
            foreach (var kv in _audioSubscribers) kv.Value.Writer.TryComplete();
            _audioSubscribers.Clear();
            foreach (var kv in _rawSubscribers) kv.Value.Writer.TryComplete();
            _rawSubscribers.Clear();
        }

        // No process restart, not even a live command like Retune() - the demodulator is pure
        // local state, so switching mode just changes what the next IQ block gets run through.
        public void SetAudioMode(DemodMode mode)
        {
            lock (_demodLock)
            {
                AudioMode = mode;
                _demod.SetMode(mode);
                ResetTones();
            }
        }

        public (Guid Id, ChannelReader<byte[]> Reader) SubscribeAudio()
        {
            var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            var id = Guid.NewGuid();
            _audioSubscribers[id] = channel;
            return (id, channel.Reader);
        }

        /// <summary>Like <see cref="SubscribeAudio"/> but the audio as it is before the AI noise suppression (which helps the ear, not a speech recogniser).</summary>
        public (Guid Id, ChannelReader<byte[]> Reader) SubscribeRawAudio()
        {
            var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
            var id = Guid.NewGuid();
            _rawSubscribers[id] = channel;
            return (id, channel.Reader);
        }

        public void UnsubscribeRawAudio(Guid id)
        {
            if (_rawSubscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
        }

        public void UnsubscribeAudio(Guid id)
        {
            if (_audioSubscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
        }

        // rtl_tcp accepts tuning commands at any time over the same connection used for
        // streaming samples - unlike AudioEngine's rtl_fm, no process restart needed here.
        public void Retune(long centerFrequencyHz)
        {
            lock (_demodLock) { ResetTones(); }
            if (_fileMode) { RetuneFile(centerFrequencyHz); return; }
            lock (_controlLock)
            {
                if (!IsRunning || _controlStream == null)
                    throw new InvalidOperationException(Loc.T("Lo spettro non è in esecuzione.", "The spectrum is not running."));
                CenterFrequencyHz = centerFrequencyHz;
                SendCommand(_controlStream, 0x01, (uint)centerFrequencyHz);
            }
            _rds.Reset(); // new station - old PI/PS/RadioText and PLL/sync lock no longer apply
            _smoothedPower = null; _fineSmoothed = null; // don't smear the old frequency's spectrum into the new one
            if (_recorder.IsRecording) _recorder.Restart(CenterFrequencyHz); // a recording has one centre frequency: new file
        }

        // All of these are live rtl_tcp commands too - see AppPaths remarks for why the tuner
        // needs Zadig/WinUSB at all before any of this can work.
        public void SetGain(bool auto, int manualGainTenthsDb)
        {
            GainAuto = auto;
            if (!auto)
            {
                // librtlsdr only accepts one of the tuner's own discrete steps - snap to the
                // closest one rather than silently rejecting an arbitrary value.
                ManualGainTenthsDb = TunerGainStepsTenthsDb
                    .OrderBy(g => Math.Abs(g - manualGainTenthsDb)).First();
            }
            lock (_controlLock)
            {
                if (_controlStream == null) return;
                SendCommand(_controlStream, 0x03, auto ? 0 : 1);
                if (!auto) SendCommand(_controlStream, 0x04, ManualGainTenthsDb);
            }
        }

        // HackRF One: its three gain stages and the antenna supply are set one by one (commands 0x80-0x82 and 0x0E, understood by the Soapy server only).
        public bool HackrfStages { get; private set; }
        public bool HackrfAmp { get; private set; }
        public int HackrfLnaDb { get; private set; } = 16;
        public int HackrfVgaDb { get; private set; } = 16;
        public bool HackrfAntennaPower { get; private set; }

        public void SetHackrf(bool active, bool amp, int lnaDb, int vgaDb, bool antennaPower)
        {
            HackrfStages = active; HackrfAmp = amp; HackrfLnaDb = lnaDb; HackrfVgaDb = vgaDb; HackrfAntennaPower = antennaPower;
            if (!active) return;
            lock (_controlLock)
            {
                if (_controlStream == null) return;
                SendHackrfCommands(_controlStream);
            }
        }

        private void SendHackrfCommands(NetworkStream stream)
        {
            SendCommand(stream, 0x80, HackrfAmp ? 1 : 0);
            SendCommand(stream, 0x81, HackrfLnaDb);
            SendCommand(stream, 0x82, HackrfVgaDb);
            SendCommand(stream, 0x0E, HackrfAntennaPower ? 1 : 0);
        }

        public void SetRtlAgc(bool enabled)
        {
            RtlAgc = enabled;
            SendIfConnected(0x08, enabled ? 1 : 0);
        }

        public void SetOffsetTuning(bool enabled)
        {
            OffsetTuning = enabled;
            SendIfConnected(0x0A, enabled ? 1 : 0);
        }

        // 0=off (normal, via the tuner - the only mode that works above ~24-28.8MHz), 1/2 =
        // direct I/Q-ADC sampling (bypasses the tuner entirely, the only way this dongle can
        // hear anything below the tuner's minimum - down to a few hundred kHz in practice,
        // limited by the dongle's own input filtering, not by this software).
        public void SetDirectSampling(int mode)
        {
            DirectSamplingMode = mode;
            SendIfConnected(0x09, mode);
        }

        public void SetFrequencyCorrection(int ppm)
        {
            FrequencyCorrectionPpm = ppm;
            SendIfConnected(0x05, ppm);
        }

        private void SendIfConnected(byte cmd, long param)
        {
            lock (_controlLock)
            {
                if (_controlStream != null) SendCommand(_controlStream, cmd, param);
            }
        }

        private async Task ReadLoop(TcpClient client, CancellationToken token)
        {
            using (client)
            using (var stream = client.GetStream())
            {
                try
                {
                    // 12-byte dongle info header: magic "RTL0" + tuner type (be32) + gain count (be32).
                    var header = new byte[12];
                    await ReadExact(stream, header, token);

                    // Order matters here: direct sampling mode (and everything else that changes how
                    // the dongle interprets a tuning request) must reach rtl_tcp/librtlsdr BEFORE the
                    // center-frequency command. If the frequency command arrives first, librtlsdr still
                    // thinks it's in normal tuner mode and tries to steer the real R820T PLL to the HF
                    // frequency (well below its ~24MHz floor) - the PLL can't lock, leaving a strong fake
                    // "locked" spike sitting on the requested frequency with the rest of the band flat.
                    // Direct sampling then gets enabled afterward, but the bad tuning state already
                    // latched. A later Retune() call (frequency command only, direct sampling already
                    // active by then) tunes correctly, which is why simply moving frequency "fixes" it.
                    _decim = HackrfStages ? HackrfRateFactor : 1;
                    _rate = HackrfStages ? DefaultSampleRateHz : _requestedRate;
                    lock (_demodLock) { _demod.SetInputRate(_rate); }
                    SendCommand(stream, 0x02, SampleRateHz * _decim);
                    SendCommand(stream, 0x03, GainAuto ? 0 : 1);
                    if (!GainAuto) SendCommand(stream, 0x04, ManualGainTenthsDb);
                    SendCommand(stream, 0x08, RtlAgc ? 1 : 0);
                    SendCommand(stream, 0x0A, OffsetTuning ? 1 : 0);
                    SendCommand(stream, 0x09, DirectSamplingMode);
                    SendCommand(stream, 0x05, FrequencyCorrectionPpm);
                    if (HackrfStages) SendHackrfCommands(stream);
                    SendCommand(stream, 0x01, (uint)CenterFrequencyHz);
                    lock (_controlLock) { _controlStream = stream; }

                    var iq = new byte[FftSize * 2 * _decim];
                    var pipe = new Pipeline(_decim);
                    // a receiver with more than 8 bits (RSP, Perseus, Airspy) is asked for 16-bit samples: the spectrum and the demodulator work on
                    // them as floats, everything else keeps getting the 8-bit copy (see IqWide)
                    var wide = _decim == 1 && RtlTcpHub.Instance.SupportsWide(DeviceIndex);
                    var raw16 = wide ? new byte[FftSize * 4] : Array.Empty<byte>();
                    var wideF = wide ? new float[FftSize * 2] : null;
                    if (wide) SendCommand(stream, IqWide.Command, 1);

                    while (!token.IsCancellationRequested)
                    {
                        if (wide)
                        {
                            await ReadExact(stream, raw16, token);
                            const float k = IqWide.ClientGain / 32768f;
                            for (var i = 0; i < FftSize * 2; i++)
                            {
                                var f = (short)(raw16[2 * i] | (raw16[2 * i + 1] << 8)) * k;
                                wideF![i] = f;
                                iq[i] = (byte)Math.Clamp((int)Math.Round(f * 127.5f + 127.5f), 0, 255);
                            }
                        }
                        else await ReadExact(stream, iq, token);

                        if (_decim > 1) pipe.Decimate(iq);
                        // the recording is always at 2.048 MS/s, like everything else that reads the IQ
                        if (_recorder.IsRecording) { var rec = _decim > 1 ? pipe.Narrow : iq; _recorder.Write(rec, rec.Length); }
                        ProcessBlock(iq, pipe, wideF);
                    }
                }
                catch (OperationCanceledException) { /* Stop() requested */ }
                catch (ObjectDisposedException) { /* Stop() closed the socket under us */ }
                catch (IOException) { /* device unplugged / rtl_tcp exited / stream closed */ }
                finally
                {
                    if (ReferenceEquals(_client, client)) _running = false;
                }
            }
        }

        // One block of FftSize IQ samples (unsigned 8-bit, interleaved): RDS, audio demodulation, and (about 10 times a
        // second) the published spectrum row. Used for the live dongle and for IQ file playback alike.
        // dev aid: SDRCREW_PROF=1 writes to the application log, every 5 s, how much of a second each stage of the block processing takes
        private static readonly bool Prof = Environment.GetEnvironmentVariable("SDRCREW_PROF") == "1";
        private readonly long[] _profTicks = new long[6];
        private long _profSince = System.Diagnostics.Stopwatch.GetTimestamp();

        private void ProfAdd(int stage, long since)
        {
            _profTicks[stage] += System.Diagnostics.Stopwatch.GetTimestamp() - since;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - _profSince < 5 * System.Diagnostics.Stopwatch.Frequency) return;
            var secs = (now - _profSince) / (double)System.Diagnostics.Stopwatch.Frequency;
            string[] names = { "iqBlock", "demod", "audioOut", "push", "fft+squelch", "publish" };
            var parts = new List<string>();
            for (var i = 0; i < _profTicks.Length; i++) parts.Add(names[i] + " " + (100.0 * _profTicks[i] / System.Diagnostics.Stopwatch.Frequency / secs).ToString("0.0") + "%");
            Console.WriteLine("[Prof] " + string.Join(" | ", parts));
            Array.Clear(_profTicks); _profSince = now;
        }

        private void ProcessBlock(byte[] wide, Pipeline pipe, float[]? wideF = null)
        {
            var t0 = Prof ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            // audio, RDS and the decoders always get 2.048 MS/s: the wide block itself only feeds the spectrum below
            var iq = pipe.Decim > 1 ? pipe.Narrow : wide;
            IqBlock?.Invoke(iq, FftSize);
            if (AudioMode == DemodMode.Wfm && _rate == DefaultSampleRateHz) _rds.Process(iq, FftSize);
            if (Prof) { ProfAdd(0, t0); t0 = System.Diagnostics.Stopwatch.GetTimestamp(); }

            if (!_audioSubscribers.IsEmpty || !_rawSubscribers.IsEmpty)
            {
                // ~20ms of audio per push - frequent enough to sound continuous,
                // coarse enough not to flood subscribers with tiny chunks. Rate
                // varies by mode (Wfm needs a higher output rate than the others).
                int audioFlushSamples;
                lock (_demodLock)
                {
                    _demod.RawTap = _rawSubscribers.IsEmpty ? null : pipe.RawPcm;
                    var toneOn = AudioMode == DemodMode.Nfm && ChannelSnrDb >= 6;
                    _demod.ToneTap = toneOn ? _toneBlock : null;
                    var tD = Prof ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    if (wideF != null && pipe.Decim == 1) _demod.ProcessFloat(wideF, FftSize, pipe.Pcm); else _demod.Process(iq, FftSize, pipe.Pcm);
                    if (Prof) ProfAdd(1, tD);
                    if (toneOn && _toneBlock.Count > 0)
                    {
                        _toneLastSeen = Environment.TickCount64;
                        if (_tones.FeedDiscriminator(_toneBlock)) _toneLatched = MergeTones(_toneLatched, _tones.Report);
                        _toneBlock.Clear();
                    }
                    else if (!toneOn && _toneLatched != ToneReport.Empty && Environment.TickCount64 - _toneLastSeen > 2500) ResetTones();
                    audioFlushSamples = _demod.CurrentOutputSampleRateHz / 50;
                }
                if (pipe.Pcm.Count >= audioFlushSamples)
                {
                    var bytes = new byte[pipe.Pcm.Count * 2];
                    Buffer.BlockCopy(pipe.Pcm.ToArray(), 0, bytes, 0, bytes.Length);
                    foreach (var kv in _audioSubscribers) kv.Value.Writer.TryWrite(bytes);
                    pipe.Pcm.Clear();
                }
                if (pipe.RawPcm.Count >= audioFlushSamples)
                {
                    var raw = new byte[pipe.RawPcm.Count * 2];
                    Buffer.BlockCopy(pipe.RawPcm.ToArray(), 0, raw, 0, raw.Length);
                    foreach (var kv in _rawSubscribers) kv.Value.Writer.TryWrite(raw);
                    pipe.RawPcm.Clear();
                }
            }
            else if (pipe.Pcm.Count > 0)
            {
                pipe.Pcm.Clear();
            }

            // The IQ of the last SpecBlocks blocks is kept, and a spectrum is computed every FineInterval (25 a second) over all of it: a
            // longer FFT than a single block (finer bins, and the signal is seen over 8 ms instead of 1 ms, so the shape of the modulation
            // shows in the waterfall). The FFT is still not run on every block - that starved the demodulator of CPU time.
            var tP = Prof ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (wideF != null && pipe.Decim == 1) pipe.PushF(wideF); else pipe.Push(wide);
            if (Prof) ProfAdd(3, tP);
            var now = DateTime.UtcNow;
            if (now - pipe.LastFine < FineInterval || !pipe.Ready) return;
            var tF = Prof ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            pipe.LastFine = now;

            // Remove the DC bias of the window before windowing (done in FillFft): the RTL2832U's actual ADC zero point is never exactly
            // the nominal 127.5, and that fixed offset would show as a permanent spike on the tuned frequency (a real bug reported live).
            pipe.FillFft();
            Fft.Forward(pipe.Fft);
            var rate = SampleRateHz * pipe.Decim;
            UpdateSquelch(pipe.Fft, rate);
            PublishFineRow(pipe.Fft, rate);
            if (Prof) ProfAdd(4, tF);

            if (now - pipe.LastPublish < PublishInterval) return;
            var tR = Prof ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            pipe.LastPublish = now;

            var row = BuildDisplayRow(pipe.Fft);
            RowUpdated?.Invoke(new SpectrumRow(row, CenterFrequencyHz, rate));
            _broadcaster.Publish("spectrum.row", new
            {
                deviceIndex = DeviceIndex,
                centerFrequencyHz = CenterFrequencyHz,
                sampleRateHz = rate,
                bins = row,
                rds = AudioMode == DemodMode.Wfm
                    ? new { piCode = _rds.PiCode, stationName = _rds.StationName, radioText = _rds.RadioText }
                    : null,
            });
            if (Prof) ProfAdd(5, tR);
        }

        // Squelch from the full-resolution spectrum (1 kHz bins): mean power inside the channel passband against the
        // median bin power (the noise floor, robust against a few strong signals). The slider maps to 0..30 dB above the
        // noise; 2 dB of hysteresis and a short hold keep it from chattering.
        private double[] _sqPower = Array.Empty<double>(), _sqScratch = Array.Empty<double>();

        // The median of an array without sorting all of it (quickselect: linear time); the array is rearranged.
        private static double Median(double[] a)
        {
            int lo = 0, hi = a.Length - 1, k = a.Length / 2;
            while (lo < hi)
            {
                var pivot = a[(lo + hi) / 2];
                int i = lo, j = hi;
                while (i <= j)
                {
                    while (a[i] < pivot) i++;
                    while (a[j] > pivot) j--;
                    if (i <= j) { (a[i], a[j]) = (a[j], a[i]); i++; j--; }
                }
                if (k <= j) hi = j;
                else if (k >= i) lo = i;
                else break;
            }
            return a[k];
        }

        private void UpdateSquelch(Complex[] fft, int rateHz)
        {
            var n = fft.Length;
            if (_sqPower.Length != n) { _sqPower = new double[n]; _sqScratch = new double[n]; }
            var power = _sqPower;
            for (var i = 0; i < n; i++) power[i] = fft[i].Real * fft[i].Real + fft[i].Imaginary * fft[i].Imaginary;
            Array.Copy(power, _sqScratch, n);
            var noise = Math.Max(Median(_sqScratch), 1e-15);

            var bw = BandwidthHz > 0 ? BandwidthHz : Demodulator.DefaultBandwidthHz(AudioMode);
            double lowHz, highHz;
            switch (AudioMode)
            {
                case DemodMode.Usb: lowHz = 0; highHz = bw; break;
                case DemodMode.Lsb: lowHz = -bw; highHz = 0; break;
                default: lowHz = -bw / 2.0; highHz = bw / 2.0; break;
            }
            if (AudioMode == DemodMode.Cw || AudioMode == DemodMode.Fsk || AudioMode == DemodMode.Usb) { lowHz += ShiftHz; highHz += ShiftHz; }
            else if (AudioMode == DemodMode.Lsb) { lowHz -= ShiftHz; highHz -= ShiftHz; }
            var binHz = (double)rateHz / n;
            var first = (int)Math.Floor(lowHz / binHz);
            var last = Math.Max(first, (int)Math.Ceiling(highHz / binHz));
            double sum = 0; var count = 0;
            for (var k = first; k <= last; k++) { sum += power[((k % n) + n) % n]; count++; }
            var snr = 10 * Math.Log10(Math.Max(sum / count, 1e-15) / noise);
            ChannelSnrDb = snr;
            // Parseval for a Hann-windowed FFT: mean signal power = sum(|X|^2) / (N * sum(w^2)), and sum(w^2) = 3N/8
            // the servers of the RSP, the Perseus and the Airspy keep the stream at a fixed level with a slow digital gain: what is measured here is
            // then the level after that gain, and the S-meter (which turns it into a signal strength) must have it taken off
            var digitalGain = _fileMode ? 0 : RtlTcpHub.Instance.GetReading(DeviceIndex)?.DigitalGainDb ?? 0;
            ChannelPowerDbfs = 10 * Math.Log10(Math.Max(sum / (n * (0.375 * n)), 1e-15)) - digitalGain;
            ChannelBandwidthHz = count * binHz; ChannelSampleRateHz = rateHz;

            if (SquelchPercent <= 0) { _demod.SquelchOpen = true; return; }
            var threshold = SquelchPercent * 0.30;
            if (snr >= threshold) { _demod.SquelchOpen = true; _squelchHold = 8; }
            else if (snr < threshold - 6) { _demod.SquelchOpen = false; _squelchHold = 0; }   // carrier clearly gone (end of a transmission): close at once, no noise burst
            else if (snr < threshold - 2 && --_squelchHold <= 0) { _demod.SquelchOpen = false; _squelchHold = 0; }
        }

        private static ToneReport MergeTones(ToneReport latched, ToneReport now) => now with
        {
            CtcssHz = now.CtcssHz ?? latched.CtcssHz,
            CtcssConfidence = now.CtcssHz != null ? now.CtcssConfidence : latched.CtcssConfidence,
            CtcssLevelHz = now.CtcssHz != null ? now.CtcssLevelHz : latched.CtcssLevelHz,
            DcsCode = now.DcsCode ?? latched.DcsCode,
            DcsInverted = now.DcsCode != null ? now.DcsInverted : latched.DcsInverted,
            DcsConfidence = now.DcsCode != null ? now.DcsConfidence : latched.DcsConfidence,
            DcsLevelHz = now.DcsCode != null ? now.DcsLevelHz : latched.DcsLevelHz,
            DcsAltCode = now.DcsCode != null ? now.DcsAltCode : latched.DcsAltCode,
            DcsAltInverted = now.DcsCode != null ? now.DcsAltInverted : latched.DcsAltInverted,
        };

        private static double[] BuildHannWindow(int n)
        {
            var w = new double[n];
            for (var i = 0; i < n; i++) w[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (n - 1)));
            return w;
        }

        // The fine row of the display: 8192 bins (two FFT bins each), raw and averaged over a few rows.
        private void PublishFineRow(Complex[] fftOut, int rate)
        {
            var n = fftOut.Length;
            var fb = Math.Min(FineBins, n);
            var per = n / fb;
            var raw = new double[fb];
            var smooth = _fineSmoothed;
            var first = smooth == null || smooth.Length != fb;
            if (first) smooth = _fineSmoothed = new double[fb];
            var half = n / 2;
            for (var d = 0; d < fb; d++)
            {
                var sum = 0.0;
                for (var k = 0; k < per; k++)
                {
                    var idx = d * per + k + half;                         // fftshift: DC in the middle
                    var c = fftOut[idx >= n ? idx - n : idx];
                    sum += c.Real * c.Real + c.Imaginary * c.Imaginary;
                }
                var power = sum / per + 1e-12;
                smooth![d] = first ? power : smooth[d] + (power - smooth[d]) * 0.25;
                raw[d] = 10 * Math.Log10(power);
            }
            var sm = new double[fb];
            for (var d = 0; d < fb; d++) sm[d] = 10 * Math.Log10(smooth![d]);
            if (_fileMode) { MaskOutsideRecording(raw); MaskOutsideRecording(sm); }
            FineRowUpdated?.Invoke(new SpectrumRow(raw, CenterFrequencyHz, rate, sm));
        }

        private double[] BuildDisplayRow(Complex[] fftOut)
        {
            // fftshift so index 0 = lowest frequency, DC lands in the middle.
            var n = fftOut.Length;
            var shifted = new Complex[n];
            Array.Copy(fftOut, n / 2, shifted, 0, n - n / 2);
            Array.Copy(fftOut, 0, shifted, n - n / 2, n / 2);

            var binsPerDisplay = n / DisplayBins;
            var smoothed = _smoothedPower;
            var firstRow = smoothed == null;
            if (smoothed == null) smoothed = _smoothedPower = new double[DisplayBins];

            var result = new double[DisplayBins];
            for (var d = 0; d < DisplayBins; d++)
            {
                var sum = 0.0;
                for (var k = 0; k < binsPerDisplay; k++)
                {
                    var c = shifted[d * binsPerDisplay + k];
                    sum += c.Real * c.Real + c.Imaginary * c.Imaginary;
                }
                var power = sum / binsPerDisplay;
                // ~0.2 -> an effective window of ~5 rows (~half a second): enough to calm the noise-floor
                // speckle further without making a real signal appearing/disappearing (e.g. someone
                // keying up) feel sluggish.
                smoothed[d] = firstRow ? power : smoothed[d] + (power - smoothed[d]) * 0.2;
                result[d] = 10 * Math.Log10(smoothed[d] + 1e-12);
            }
            if (_fileMode) MaskOutsideRecording(result);
            return result;
        }


        // ===================================================================================================
        // IQ file playback
        // ===================================================================================================

        private sealed record IqFileInfo(int Format, int Channels, int Bits, int Rate, long DataStart, long DataLength, long? AuxiCenterHz);

        private static readonly Regex FileFrequencyRx = new(@"(\d{5,10})\s*Hz", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Plays a WAV IQ recording (8/16-bit PCM or 32-bit float, I and Q as the two channels) through the same pipeline as
        // the dongle: waterfall, demodulator, digital decoders. "Tuning" a file moves the tuned frequency inside the
        // recorded band digitally, so the spectrum stays centred on it like with the real tuner.
        public void StartFile(string path, long tuneHz = 0)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Lo spettro è già in esecuzione.", "The spectrum is already running."));
            _rate = DefaultSampleRateHz;                       // recordings are at 2.048 MS/s
            lock (_demodLock) { _demod.SetInputRate(_rate); }
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
            IqFileInfo info;
            try { info = ReadIqFileInfo(fs); }
            catch { fs.Dispose(); throw; }

            string? problem = null;
            if (info.Channels != 2) problem = Loc.T("il file deve avere due canali (I e Q)", "the file must have two channels (I and Q)");
            else if (!(info.Format == 1 && info.Bits is 8 or 16) && !(info.Format == 3 && info.Bits == 32)) problem = Loc.T("formato dei campioni non supportato (servono PCM a 8 o 16 bit, oppure float a 32 bit)", "unsupported sample format (8 or 16 bit PCM, or 32 bit float, required)");
            else if (info.Rate != SampleRateHz) problem = Loc.T($"frequenza di campionamento {info.Rate:N0} Hz non supportata (servono {SampleRateHz:N0} Hz, come le registrazioni di SDRCrew)", $"sample rate {info.Rate:N0} Hz not supported ({SampleRateHz:N0} Hz required, like SDRCrew's own recordings)");
            long center = info.AuxiCenterHz is > 0 ? info.AuxiCenterHz.Value : 0;
            if (problem == null && center <= 0 && FileFrequencyRx.Match(Path.GetFileName(path)) is { Success: true } m)
                center = long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (problem == null && center <= 0) problem = Loc.T("frequenza centrale sconosciuta (il nome del file dovrebbe contenerla, per esempio _100000000Hz_)", "unknown centre frequency (the file name should contain it, for example _100000000Hz_)");
            if (problem != null) { fs.Dispose(); throw new InvalidDataException(problem); }

            var frameBytes = info.Bits / 8 * 2;
            _fileCenterHz = center;
            _fileFrames = info.DataLength / frameBytes;
            Interlocked.Exchange(ref _filePosFrames, 0);
            FilePath = path;
            _filePaused = false;
            _seekSeconds = -1;
            CenterFrequencyHz = tuneHz > 0 && Math.Abs(tuneHz - center) < SampleRateHz / 2 ? tuneHz : center;
            _fileOffsetHz = CenterFrequencyHz - center;
            lock (_demodLock) { _demod.SetMode(AudioMode); }
            _rds.Reset();
            _smoothedPower = null; _fineSmoothed = null;

            _fileMode = true;
            _running = true;
            var cts = _cts = new CancellationTokenSource();
            _readLoop = Task.Run(() => PlayFileAsync(fs, info, cts.Token));
        }

        private void RetuneFile(long hz)
        {
            var offset = hz - _fileCenterHz;
            if (Math.Abs(offset) > SampleRateHz / 2)
                throw new InvalidOperationException(Loc.T("Frequenza fuori dalla banda della registrazione.", "Frequency outside the recording's band."));
            CenterFrequencyHz = hz;
            _fileOffsetHz = offset;
            _rds.Reset();
            _smoothedPower = null; _fineSmoothed = null;
        }

        private static IqFileInfo ReadIqFileInfo(FileStream fs)
        {
            using var r = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);
            if (fs.Length < 44 || new string(r.ReadChars(4)) != "RIFF") throw new InvalidDataException(Loc.T("non è un file WAV", "not a WAV file"));
            r.ReadInt32();
            if (new string(r.ReadChars(4)) != "WAVE") throw new InvalidDataException(Loc.T("non è un file WAV", "not a WAV file"));
            int tag = 0, channels = 0, rate = 0, bits = 0;
            long dataStart = -1, dataLength = 0;
            long? auxi = null;
            while (fs.Position + 8 <= fs.Length)
            {
                var id = new string(r.ReadChars(4));
                var size = r.ReadUInt32();
                var next = fs.Position + size + (size & 1);
                if (id == "fmt ")
                {
                    tag = r.ReadUInt16(); channels = r.ReadUInt16(); rate = r.ReadInt32();
                    r.ReadInt32(); r.ReadUInt16(); bits = r.ReadUInt16();
                    if (tag == 0xFFFE && size >= 40) { r.ReadUInt16(); r.ReadUInt16(); r.ReadUInt32(); tag = r.ReadUInt16(); }
                }
                else if (id == "auxi" && size >= 36)
                {
                    fs.Position += 32; // start and stop time
                    auxi = r.ReadUInt32();
                }
                else if (id == "data")
                {
                    dataStart = fs.Position;
                    // a recording that was cut short (or one being written) has a size of 0 or larger than the file
                    dataLength = size == 0 || dataStart + size > fs.Length ? fs.Length - dataStart : size;
                    break;
                }
                fs.Position = next;
            }
            if (dataStart < 0 || rate <= 0) throw new InvalidDataException("file WAV senza dati");
            return new IqFileInfo(tag, channels, bits, rate, dataStart, dataLength, auxi);
        }

        private async Task PlayFileAsync(FileStream fs, IqFileInfo info, CancellationToken token)
        {
            using (fs)
            {
                try
                {
                    var frameBytes = info.Bits / 8 * 2;
                    var raw = new byte[FftSize * frameBytes];
                    var iq = new byte[FftSize * 2];
                    var pipe = new Pipeline();
                    var clock = Stopwatch.StartNew();
                    double mediaBase = 0;
                    long frames = 0;
                    double pr = 1, pim = 0; // phase of the frequency shift, carried across blocks
                    fs.Position = info.DataStart;

                    while (!token.IsCancellationRequested)
                    {
                        if (_seekSeconds >= 0)
                        {
                            frames = Math.Max(0, Math.Min((long)(_seekSeconds * SampleRateHz), _fileFrames - FftSize)) / FftSize * FftSize;
                            _seekSeconds = -1;
                            fs.Position = info.DataStart + frames * frameBytes;
                            clock.Restart(); mediaBase = frames / (double)SampleRateHz;
                            Interlocked.Exchange(ref _filePosFrames, frames);
                        }
                        if (_filePaused)
                        {
                            await Task.Delay(30, token);
                            clock.Restart(); mediaBase = frames / (double)SampleRateHz;
                            continue;
                        }
                        // play in real time: wait while ahead of the clock, catch up in a burst when behind
                        if (frames / (double)SampleRateHz > mediaBase + clock.Elapsed.TotalSeconds) { await Task.Delay(2, token); continue; }

                        if ((frames + FftSize) * frameBytes > info.DataLength)
                        {
                            if (!FileLoop) break;
                            frames = 0; fs.Position = info.DataStart;
                            clock.Restart(); mediaBase = 0;
                            continue;
                        }
                        var got = 0;
                        while (got < raw.Length)
                        {
                            var n = fs.Read(raw, got, raw.Length - got);
                            if (n <= 0) break;
                            got += n;
                        }
                        if (got < raw.Length) { if (!FileLoop) break; frames = 0; fs.Position = info.DataStart; clock.Restart(); mediaBase = 0; continue; }

                        var offset = _fileOffsetHz;
                        var shift = Math.Abs(offset) > 0.5;
                        var step = -2 * Math.PI * offset / SampleRateHz;
                        double cr = Math.Cos(step), ci = Math.Sin(step);
                        if (!shift && info.Bits == 8)
                        {
                            Buffer.BlockCopy(raw, 0, iq, 0, iq.Length);
                        }
                        else
                        {
                            for (var i = 0; i < FftSize; i++)
                            {
                                double si, sq;
                                switch (info.Bits)
                                {
                                    case 8: si = (raw[2 * i] - 127.5) / 127.5; sq = (raw[2 * i + 1] - 127.5) / 127.5; break;
                                    case 16: si = BitConverter.ToInt16(raw, 4 * i) / 32768.0; sq = BitConverter.ToInt16(raw, 4 * i + 2) / 32768.0; break;
                                    default: si = BitConverter.ToSingle(raw, 8 * i); sq = BitConverter.ToSingle(raw, 8 * i + 4); break;
                                }
                                if (shift)
                                {
                                    var ni = si * pr - sq * pim;
                                    var nq = si * pim + sq * pr;
                                    si = ni; sq = nq;
                                    var t = pr * cr - pim * ci;
                                    pim = pr * ci + pim * cr;
                                    pr = t;
                                }
                                iq[2 * i] = (byte)Math.Clamp((int)Math.Round(si * 127.5 + 127.5), 0, 255);
                                iq[2 * i + 1] = (byte)Math.Clamp((int)Math.Round(sq * 127.5 + 127.5), 0, 255);
                            }
                            var mag = Math.Sqrt(pr * pr + pim * pim);
                            if (mag > 0) { pr /= mag; pim /= mag; }
                        }

                        ProcessBlock(iq, pipe);
                        frames += FftSize;
                        Interlocked.Exchange(ref _filePosFrames, frames);
                    }
                }
                catch (OperationCanceledException) { /* Stop() requested */ }
                catch (IOException) { /* file removed or unreadable mid-playback */ }
                finally
                {
                    _fileMode = false;
                    _running = false;
                    foreach (var kv in _audioSubscribers) kv.Value.Writer.TryComplete();
                    _audioSubscribers.Clear();
                    foreach (var kv in _rawSubscribers) kv.Value.Writer.TryComplete();
                    _rawSubscribers.Clear();
                }
            }
        }

        // The recorded band is narrower than the displayed one when the tuned frequency is not its centre, and the digital
        // shift wraps the missing part around from the other side: show those bins as the quietest level instead.
        private void MaskOutsideRecording(double[] row)
        {
            var offset = _fileOffsetHz;
            var binHz = (double)SampleRateHz / row.Length;
            var limit = SampleRateHz * 0.47;
            var min = double.MaxValue;
            for (var d = 0; d < row.Length; d++)
            {
                var rel = -SampleRateHz / 2.0 + (d + 0.5) * binHz + offset;
                if (Math.Abs(rel) <= limit && row[d] < min) min = row[d];
            }
            if (min == double.MaxValue) return;
            for (var d = 0; d < row.Length; d++)
            {
                var rel = -SampleRateHz / 2.0 + (d + 0.5) * binHz + offset;
                if (Math.Abs(rel) > limit) row[d] = min;
            }
        }

        private static void SendCommand(NetworkStream stream, byte cmd, long param)
        {
            var buf = new byte[5];
            buf[0] = cmd;
            var p = (uint)param;
            buf[1] = (byte)(p >> 24);
            buf[2] = (byte)(p >> 16);
            buf[3] = (byte)(p >> 8);
            buf[4] = (byte)p;
            stream.Write(buf, 0, buf.Length);
        }

        private static async Task ReadExact(NetworkStream stream, byte[] buffer, CancellationToken token)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
        }

        public void Dispose() => Stop();
    }
}
