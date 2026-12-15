using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Meteor
{
    public class MeteorSettings
    {
        public int DeviceIndex { get; set; }
        public bool GainAuto { get; set; }
        public int GainTenthsDb { get; set; } = 400;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
        public double FrequencyMHz { get; set; } = 143.050;
        public double ThresholdDb { get; set; } = 10;
        public bool RecordIq { get; set; }      // raw IQ of the whole 240 kS/s stream (WAV, 8-bit I/Q), for later analysis
        public bool RecordAudio { get; set; }   // the baseband as a 16-bit mono WAV with the carrier at 1 kHz: echoes are heard as pings
    }

    /// <summary>Writes the meteor baseband (6 kS/s complex, carrier at 0 Hz) as a mono 16-bit WAV with the carrier shifted to 1 kHz.</summary>
    public sealed class MeteorAudioWriter : IDisposable
    {
        public const int ToneHz = 1000;
        private readonly FileStream _fs;
        private readonly int _rate;
        private double _phase;
        private long _bytes;
        public string Path { get; }

        public MeteorAudioWriter(string path, int sampleRate)
        {
            Path = path; _rate = sampleRate;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            _fs.Write(WavHeader.BuildFixedHeader(sampleRate, 0));
        }

        public void Write(float[] re, float[] im, int count, float gain = 1f)
        {
            var buf = new byte[count * 2]; var step = 2 * Math.PI * ToneHz / _rate;
            for (var i = 0; i < count; i++)
            {
                var v = (re[i] * Math.Cos(_phase) - im[i] * Math.Sin(_phase)) * gain;
                _phase += step; if (_phase > 2 * Math.PI) _phase -= 2 * Math.PI;
                var q = (short)Math.Clamp((int)Math.Round(v * 32767), short.MinValue, short.MaxValue);
                buf[2 * i] = (byte)q; buf[2 * i + 1] = (byte)(q >> 8);
            }
            _fs.Write(buf, 0, buf.Length); _bytes += buf.Length;
        }

        public void Dispose()
        {
            try
            {
                _fs.Position = 0; _fs.Write(WavHeader.BuildFixedHeader(_rate, (int)Math.Min(_bytes, int.MaxValue - 100)));
            }
            catch { }
            _fs.Dispose();
        }
    }

    public class MeteorSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "meteor_settings.json");
        private readonly object _lock = new();
        private MeteorSettings? _cached;

        public MeteorSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<MeteorSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    var d = DongleDefaults.FromSpectrum();
                    _cached = new MeteorSettings { PpmError = d.PpmError, GainAuto = d.GainAuto, GainTenthsDb = d.GainTenthsDb };
                }
                return _cached;
            }
        }

        public void Save(MeteorSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    /// <summary>The main meteor showers of the year, for "what is active now".</summary>
    public static class MeteorShowers
    {
        // name, month, day of the maximum (the dates move by a day or so from year to year)
        private static readonly (string Name, int Month, int Day)[] List =
        {
            ("Quadrantidi", 1, 3), ("Liridi", 4, 22), ("Eta Aquaridi", 5, 6), ("Perseidi", 8, 12), ("Draconidi", 10, 8), ("Orionidi", 10, 21),
            ("Tauridi", 11, 5), ("Leonidi", 11, 17), ("Geminidi", 12, 14), ("Ursidi", 12, 22),
        };

        /// <summary>The shower whose maximum is within `window` days of `date` (the nearest one), or null.</summary>
        public static (string Name, DateTime Peak)? Near(DateTime date, int window = 8)
        {
            (string Name, DateTime Peak)? best = null; var bestDiff = int.MaxValue;
            foreach (var (name, month, day) in List)
                foreach (var year in new[] { date.Year - 1, date.Year, date.Year + 1 })
                {
                    var peak = new DateTime(year, month, day);
                    var diff = Math.Abs((peak - date.Date).Days);
                    if (diff <= window && diff < bestDiff) { best = (name, peak); bestDiff = diff; }
                }
            return best;
        }
    }

    /// <summary>
    /// Meteor scatter receiver: listens to a distant continuous transmitter (the GRAVES radar in France, 143.050 MHz) and counts the echoes
    /// of meteor trails, keeping a log of them (time, duration, strength, frequency) so that the rate per hour and per day can be seen.
    /// </summary>
    public sealed class MeteorEngine : IDisposable
    {
        private const int InputRate = 240_000;
        private const int OffsetHz = 20_000;
        private const int Chunk = InputRate / 10 * 2;
        private static readonly string LogPath = Path.Combine(Rtl433SettingsStore.AppDataDir, "meteor", "pings.csv");

        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private readonly object _lock = new();
        private readonly List<MeteorPing> _pings = new();
        private volatile bool _retune;

        public MeteorSettingsStore SettingsStore { get; } = new();
        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public DateTime? StartedAt { get; private set; }

        public event Action<MeteorPing>? PingAdded;
        public event Action<float[]>? Row;
        public event Action? StatusChanged;

        public MeteorEngine() { LoadLog(); }

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo Meteor scatter è già in esecuzione.", "The Meteor scatter module is already running."));
            DeviceIndex = deviceIndex; LastError = null; RecordingPath = null;
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client; _cts = new CancellationTokenSource(); IsRunning = true; StartedAt = DateTime.UtcNow;
            var token = _cts.Token;
            _ = Task.Run(() => ReadLoopAsync(client, token));
            StatusChanged?.Invoke();
        }

        public void Stop()
        {
            _cts?.Cancel(); IsRunning = false;
            var c = _client; _client = null;
            try { c?.Dispose(); } catch { }
            StatusChanged?.Invoke();
        }

        public void Retune() => _retune = true;

        private async Task ReadLoopAsync(TcpClient client, CancellationToken token)
        {
            var det = new MeteorDetector();
            det.Row += r => Row?.Invoke(r);
            det.Ping += OnPing;
            IqRecorder? iq = null; MeteorAudioWriter? audio = null;
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var s = SettingsStore.Load();
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, InputRate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    // the carrier is tuned 20 kHz off the centre (away from the DC spike) and brought to zero, then 240 kS/s -> 6 kS/s
                    var down = new ChannelDownconverter(InputRate, OffsetHz, boxcar: 5, firDecimation: 8, cutoffHz: 2400, taps: 63);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, (long)Math.Round(s.FrequencyMHz * 1e6) - OffsetHz);
                    if (s.RecordIq)
                    {
                        iq = new IqRecorder();
                        RecordingPath = iq.Start(IqRecorder.DefaultFolder, (long)Math.Round(s.FrequencyMHz * 1e6) - OffsetHz, InputRate);
                    }
                    if (s.RecordAudio)
                    {
                        audio = new MeteorAudioWriter(Path.Combine(IqRecorder.DefaultFolder, $"SDRCrew_Meteor_{DateTime.UtcNow:yyyyMMdd_HHmmss}Z_{(long)Math.Round(s.FrequencyMHz * 1e6)}Hz_audio.wav"), InputRate / 40);
                        RecordingPath ??= audio.Path;
                    }
                    var buffer = new byte[Chunk];
                    var re = new float[Chunk / 2 / 40 + 8]; var im = new float[Chunk / 2 / 40 + 8];
                    while (!token.IsCancellationRequested)
                    {
                        if (_retune)
                        {
                            _retune = false;
                            s = SettingsStore.Load();
                            RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, (long)Math.Round(s.FrequencyMHz * 1e6) - OffsetHz);
                            det.Reset();
                            if (iq is { IsRecording: true }) iq.Restart((long)Math.Round(s.FrequencyMHz * 1e6) - OffsetHz);
                        }
                        det.ThresholdDb = s.ThresholdDb;
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        iq?.Write(buffer, buffer.Length);
                        var n = down.Process(buffer, buffer.Length / 2, re, im);
                        audio?.Write(re, im, n, 4f);
                        det.Process(re, im, n);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (Exception ex) { LastError = ex.Message; AppLog.Write("Meteor", "ERRORE: " + ex); }
            finally
            {
                try { iq?.Stop(); } catch { }
                try { audio?.Dispose(); } catch { }
                IsRunning = false; StatusChanged?.Invoke();
            }
        }

        /// <summary>The file being written by the current/last run (IQ or audio), or null.</summary>
        public string? RecordingPath { get; private set; }

        private void OnPing(MeteorPing p)
        {
            lock (_lock) _pings.Add(p);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var line = string.Create(CultureInfo.InvariantCulture, $"{p.TimeUtc:yyyy-MM-ddTHH:mm:ss.f},{p.DurationSec:0.00},{p.PeakDb:0.0},{p.OffsetHz:0.0},{p.DriftHz:0.0},{(p.IsMeteor ? "meteor" : "other")}\n");
                if (!File.Exists(LogPath)) File.WriteAllText(LogPath, "utc,duration_s,peak_db,offset_hz,drift_hz,type\n");
                File.AppendAllText(LogPath, line);
            }
            catch { /* the log is a convenience */ }
            PingAdded?.Invoke(p);
        }

        private void LoadLog()
        {
            try
            {
                if (!File.Exists(LogPath)) return;
                var cutoff = DateTime.UtcNow.AddDays(-8);
                foreach (var line in File.ReadLines(LogPath).Skip(1))
                {
                    var f = line.Split(',');
                    if (f.Length < 5) continue;
                    if (!DateTime.TryParse(f[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) || t < cutoff) continue;
                    _pings.Add(new MeteorPing
                    {
                        TimeUtc = t, DurationSec = double.Parse(f[1], CultureInfo.InvariantCulture), PeakDb = double.Parse(f[2], CultureInfo.InvariantCulture),
                        OffsetHz = double.Parse(f[3], CultureInfo.InvariantCulture), DriftHz = double.Parse(f[4], CultureInfo.InvariantCulture),
                    });
                }
            }
            catch { /* partial log: use what was read */ }
        }

        // ---- counts
        public MeteorPing[] Recent(int count) { lock (_lock) return _pings.AsEnumerable().Reverse().Take(count).ToArray(); }

        public int CountSince(DateTime sinceUtc, bool meteorsOnly = true)
        {
            lock (_lock) return _pings.Count(p => p.TimeUtc >= sinceUtc && (!meteorsOnly || p.IsMeteor));
        }

        /// <summary>Meteor echoes per hour for the last 24 hours, oldest first (the last value is the hour in progress).</summary>
        public int[] HourlyCounts(DateTime nowUtc)
        {
            var counts = new int[24];
            var top = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc);
            lock (_lock)
                foreach (var p in _pings)
                {
                    if (!p.IsMeteor) continue;
                    var hoursAgo = (int)Math.Floor((top - new DateTime(p.TimeUtc.Year, p.TimeUtc.Month, p.TimeUtc.Day, p.TimeUtc.Hour, 0, 0, DateTimeKind.Utc)).TotalHours);
                    if (hoursAgo is >= 0 and < 24) counts[23 - hoursAgo]++;
                }
            return counts;
        }

        public void ClearLog()
        {
            lock (_lock) _pings.Clear();
            try { if (File.Exists(LogPath)) File.Delete(LogPath); } catch { }
        }

        public void Dispose() => Stop();
    }
}
