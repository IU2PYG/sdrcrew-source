using System;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Pager
{
    public class PagerSettings
    {
        /// <summary>Pager channel in MHz (466.075 = Germany/France 466 MHz networks).</summary>
        public double FrequencyMHz { get; set; } = 466.075;
        public int DeviceIndex { get; set; }
        public bool GainAuto { get; set; } = true;
        public int GainTenthsDb { get; set; } = 400;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
    }

    public class PagerSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "pager_settings.json");
        private readonly object _lock = new();
        private PagerSettings? _cached;

        public PagerSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<PagerSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    var d = DongleDefaults.FromSpectrum();
                    _cached = new PagerSettings { PpmError = d.PpmError, GainAuto = d.GainAuto, GainTenthsDb = d.GainTenthsDb };
                }
                return _cached;
            }
        }

        public void Save(PagerSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    /// <summary>One pager message as decoded.</summary>
    public sealed class PagerMessage
    {
        public DateTime Time { get; init; } = DateTime.Now;
        public double FrequencyMHz { get; init; }
        /// <summary>"POCSAG512", "POCSAG1200", "POCSAG2400" or "FLEX".</summary>
        public string Protocol { get; init; } = "";
        /// <summary>The capcode (the pager's address).</summary>
        public long Address { get; init; }
        public int? Function { get; init; }
        public string Text { get; init; } = "";
        public bool IsNumeric { get; init; }
    }

    /// <summary>IQ at 1,058,400 S/s (u8, channel 100 kHz below the centre) -> FM audio at 22,050 Hz for the pager decoders.</summary>
    public sealed class PagerDemod
    {
        public const int Frames = 16464;                       // a multiple of 48, so every block gives whole audio samples
        public const int MaxPcmBytes = (Frames / 48 + 4) * 2;
        private const int SampleRate = PagerEngine.AudioRate * 48;
        private const double TuneOffsetHz = 100_000;

        // 1,058,400 -> /24 -> 44,100 -> /2 -> 22,050 ; channel filter 8 kHz (POCSAG/FLEX deviation is +-4.5 kHz)
        private readonly ChannelDownconverter _down = new(SampleRate, TuneOffsetHz, boxcar: 24, firDecimation: 2, cutoffHz: 8_000, taps: 63);
        private readonly float[] _re = new float[Frames / 48 + 4];
        private readonly float[] _im = new float[Frames / 48 + 4];
        private double _pr, _pi;

        /// <summary>Demodulates one block of <see cref="Frames"/> IQ frames into float audio (about -1..+1); returns how many samples were written.</summary>
        public int ProcessFloat(byte[] iq, float[] audio, out float peak)
        {
            var n = _down.Process(iq, Frames, _re, _im);
            peak = 0;
            for (var i = 0; i < n; i++)
            {
                var d = Math.Atan2(_im[i] * _pr - _re[i] * _pi, _re[i] * _pr + _im[i] * _pi);
                _pr = _re[i]; _pi = _im[i];
                var a = (float)(d / 1.4);
                audio[i] = a;
                var m = Math.Abs(a);
                if (m > peak) peak = Math.Min(m, 1f);
            }
            return n;
        }

        /// <summary>Demodulates one block of <see cref="Frames"/> IQ frames; returns how many bytes of PCM were written.</summary>
        public int Process(byte[] iq, byte[] pcm, out float peak)
        {
            var n = _down.Process(iq, Frames, _re, _im);
            peak = 0;
            for (var i = 0; i < n; i++)
            {
                // FM discriminator: phase step between samples, scaled so +-4.5 kHz deviation is about +-0.9
                var d = Math.Atan2(_im[i] * _pr - _re[i] * _pi, _re[i] * _pr + _im[i] * _pi);
                _pr = _re[i]; _pi = _im[i];
                var a = (float)(d / 1.4);
                var m = Math.Abs(a);
                if (m > peak) peak = Math.Min(m, 1f);
                var v = (short)Math.Clamp(a * 30000f, -32767f, 32767f);
                pcm[2 * i] = (byte)(v & 0xFF);
                pcm[2 * i + 1] = (byte)((v >> 8) & 0xFF);
            }
            return n * 2;
        }
    }

    /// <summary>
    /// Pager receiver (POCSAG and FLEX): the dongle (shared through the hub) is tuned 100 kHz away from the channel, which is
    /// filtered and FM-demodulated to 22.05 kHz audio; the audio goes to the native POCSAG (512, 1200, 2400) and FLEX decoders of this program.
    /// </summary>
    public class PagerEngine : IDisposable
    {
        public const int AudioRate = 22050;
        private const int SampleRate = AudioRate * 48;      // 1,058,400 S/s
        private const double TuneOffsetHz = 100_000;

        private TcpClient? _client;
        private readonly object _decLock = new();
        private PocsagDecoder[] _pocsag = Array.Empty<PocsagDecoder>();
        private FlexDecoder? _flex;
        private CancellationTokenSource? _cts;
        private long _messages;
        private volatile float _level;

        public PagerSettingsStore SettingsStore { get; } = new();

        public event Action<PagerMessage>? MessageDecoded;
        public event Action? StatusChanged;

        public static bool IsAvailable => true;
        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public long MessageCount => Interlocked.Read(ref _messages);
        /// <summary>Recent audio level 0..1 (peak of the last block): shows that the channel carries something.</summary>
        public float AudioLevel => _level;

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo pager è già in esecuzione.", "The pager module is already running."));
            DeviceIndex = deviceIndex;
            LastError = null;
            _messages = 0;
            _level = 0;
            var s = SettingsStore.Load();
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client;

            _pocsag = new[] { 512, 1200, 2400 }.Select(b => new PocsagDecoder(b, AudioRate) { FrequencyMHz = s.FrequencyMHz }).ToArray();
            foreach (var d in _pocsag) d.Message += OnDecoded;
            _flex = new FlexDecoder(AudioRate) { FrequencyMHz = s.FrequencyMHz }; _flex.Message += OnDecoded;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            IsRunning = true;
            _ = Task.Run(() => ReadLoopAsync(client, s, token));
            StatusChanged?.Invoke();
        }

        public void Stop()
        {
            _cts?.Cancel();
            IsRunning = false;
            var client = _client; _client = null;
            try { client?.Dispose(); } catch { }
            StatusChanged?.Invoke();
        }

        private async Task ReadLoopAsync(TcpClient client, PagerSettings s, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var tune = (long)Math.Round(s.FrequencyMHz * 1e6 - TuneOffsetHz);
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, SampleRate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, tune);

                    var demod = new PagerDemod();
                    var buffer = new byte[PagerDemod.Frames * 2];
                    var audio = new float[PagerDemod.Frames / 48 + 4];
                    while (!token.IsCancellationRequested)
                    {
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        var n = demod.ProcessFloat(buffer, audio, out var peak);
                        _level = peak;
                        lock (_decLock) { foreach (var d in _pocsag) d.Process(audio.AsSpan(0, n)); _flex?.Process(audio.AsSpan(0, n)); }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (Exception ex) { LastError = ex.Message; }
            finally
            {
                IsRunning = false;
                StatusChanged?.Invoke();
            }
        }

        private void OnDecoded(PagerMessage m)
        {
            Interlocked.Increment(ref _messages);
            MessageDecoded?.Invoke(m);
        }

        public void InjectLine(string json, double frequencyMHz = 466.075) { if (Parse(json, frequencyMHz) is { } m) MessageDecoded?.Invoke(m); }

        /// <summary>One line of JSON (the format of the old external decoder, kept for the demo lines) -> message (null for anything else).</summary>
        public static PagerMessage? Parse(string line, double frequencyMHz)
        {
            if (string.IsNullOrWhiteSpace(line) || line[0] != '{') return null;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                string Str(string name) => r.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "";
                var demod = Str("demod_name");
                if (demod.StartsWith("POCSAG", StringComparison.OrdinalIgnoreCase))
                {
                    if (!r.TryGetProperty("address", out var a) || !a.TryGetInt64(out var address)) return null;
                    var numeric = Str("numeric");
                    var text = Str("alpha");
                    return new PagerMessage
                    {
                        FrequencyMHz = frequencyMHz,
                        Protocol = demod.ToUpperInvariant(),
                        Address = address,
                        Function = r.TryGetProperty("function", out var f) && f.TryGetInt32(out var fn) ? fn : null,
                        Text = Clean(text.Length > 0 ? text : numeric),
                        IsNumeric = text.Length == 0 && numeric.Length > 0,
                    };
                }
                if (demod.StartsWith("flex", StringComparison.OrdinalIgnoreCase))
                {
                    if (!r.TryGetProperty("capcode", out var c) || !c.TryGetInt64(out var capcode)) return null;
                    return new PagerMessage
                    {
                        FrequencyMHz = frequencyMHz,
                        Protocol = "FLEX",
                        Address = capcode,
                        Text = Clean(Str("message")),
                        IsNumeric = demod.Contains("numeric", StringComparison.OrdinalIgnoreCase) && !demod.Contains("alphanumeric", StringComparison.OrdinalIgnoreCase),
                    };
                }
            }
            catch (JsonException) { }
            return null;
        }

        // control characters written as <NUL>, <CR> ... in the JSON lines: drop the padding, keep line breaks as spaces
        private static string Clean(string t) => t.Replace("<NUL>", "").Replace("<CR>", " ").Replace("<LF>", " ").Trim();

        public void Dispose() => Stop();
    }
}
