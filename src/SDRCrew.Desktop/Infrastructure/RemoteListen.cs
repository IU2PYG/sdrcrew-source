using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using SDRCrew.Desktop.Views.Spectrum;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // "Ascolto da telefono": a small web server inside the app that streams the audio being played to a phone's browser
    // (see ROADMAP_REMOTO.md). Off by default; with it on, a phone opens http://<PC address>:<port>/, types the access code
    // and hears what the PC hears. Every tab's PcmAudioPlayer reports its blocks to Feed(), so no tab needs its own support.
    // While a phone is connected the PC itself can stay silent (SilencePc), as if the radio were only heard remotely.
    public static class RemoteListen
    {
        public const int DefaultPort = 8731;
        private const int MaxRate = 16000;          // fastest rate sent to the phone; faster sources are averaged down
        private const int ChunkSamples = 320;       // 20 ms at 16 kHz

        private sealed class Data
        {
            public bool Enabled { get; set; }
            public int Port { get; set; } = DefaultPort;
            public string Code { get; set; } = "";
            public bool SilencePc { get; set; } = true;
            public bool Tunnel { get; set; }           // also reachable from outside, through a Cloudflare quick tunnel (see RemoteTunnel)
        }

        private sealed class Client
        {
            public readonly Channel<object> Queue = Channel.CreateBounded<object>(new BoundedChannelOptions(60) { FullMode = BoundedChannelFullMode.DropOldest });
            public volatile string LastList = "";
            public volatile string Watch = "";   // which list this phone is looking at: a module id, "dec", or nothing
        }

        private static readonly string FilePath = Path.Combine(Rtl433SettingsStore.AppDataDir, "remote-listen.json");
        private static readonly object Lock = new();
        private static readonly ConcurrentDictionary<Client, byte> Clients = new();
        private static Data? _data;
        private static WebApplication? _app;

        // streaming state (touched by the audio threads under Lock)
        private static object? _activeSource;
        private static long _activeTicks;
        private static int _srcRate, _outRate;
        private static double _ratio, _acc, _w;
        private static readonly short[] Chunk = new short[ChunkSamples * 2];
        private static int _chunkFill;

        private static Data Get()
        {
            lock (Lock)
            {
                if (_data != null) return _data;
                try { if (File.Exists(FilePath)) _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath)); }
                catch { /* corrupt file: defaults */ }
                _data ??= new Data();
                if (_data.Code.Length == 0) _data.Code = NewCode();
                return _data;
            }
        }

        private static void Save()
        {
            lock (Lock)
            {
                try { Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir); File.WriteAllText(FilePath, JsonSerializer.Serialize(_data ?? new Data())); }
                catch { /* best effort */ }
            }
        }

        // 8 characters, no look-alikes (0/O, 1/I/L)
        private static string NewCode()
        {
            const string alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
            var bytes = RandomNumberGenerator.GetBytes(8);
            return new string(bytes.Select(b => alphabet[b % alphabet.Length]).ToArray());
        }

        public static string Code => Get().Code;
        public static int Port => Get().Port;
        public static bool Enabled => Get().Enabled;
        public static int ClientCount => Clients.Count;
        public static bool IsRunning => _app != null;

        public static bool SilencePc
        {
            get => Get().SilencePc;
            set { Get().SilencePc = value; Save(); UpdateSilence(); }
        }

        /// <summary>Reachable from outside the home network too (Cloudflare quick tunnel). Needs the server on; the tunnel follows it.</summary>
        public static bool TunnelWanted => Get().Tunnel;

        public static async Task SetTunnelAsync(bool on)
        {
            Get().Tunnel = on; Save();
            if (on && IsRunning) await RemoteTunnel.StartAsync(Port);
            else if (!on) RemoteTunnel.Stop();
        }

        /// <summary>True while a phone is listening and the PC is set to stay quiet then; read by every PcmAudioPlayer.</summary>
        public static volatile bool LocalSilenced;

        private static void UpdateSilence() => LocalSilenced = IsRunning && Get().SilencePc && !Clients.IsEmpty;

        /// <summary>Turns the feature on or off (starting or stopping the server) and remembers the choice.</summary>
        public static async Task SetEnabledAsync(bool on)
        {
            Get().Enabled = on;
            Save();
            if (on) await StartAsync(); else await StopAsync();
        }

        /// <summary>At app start: brings the server up when the user left it on.</summary>
        public static Task StartIfEnabledAsync() => Get().Enabled ? StartAsync() : Task.CompletedTask;

        public static string[] Addresses()
        {
            var list = new System.Collections.Generic.List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork) list.Add($"http://{ua.Address}:{Port}/");
                }
            }
            catch { /* no network */ }
            return list.ToArray();
        }

        private static async Task StartAsync()
        {
            if (_app != null) return;
            try
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls($"http://0.0.0.0:{Port}");
                var app = builder.Build();
                app.UseWebSockets();
                app.MapGet("/", () => Results.Content(RemoteListenPage.Html, "text/html; charset=utf-8"));
                app.Map("/ws", HandleSocket);
                app.MapGet("/sstv", (Delegate)SstvImage);   // as a Delegate, or the returned picture is thrown away
                await app.StartAsync();
                _app = app;
                StartStatus();
                AppLog.Write("Remoto", $"ascolto da telefono acceso sulla porta {Port}");
                if (Get().Tunnel) _ = RemoteTunnel.StartAsync(Port);
            }
            catch (Exception ex)
            {
                _app = null;
                AppLog.Write("Remoto", "impossibile avviare l'ascolto da telefono: " + ex.Message);
            }
            UpdateSilence();
        }

        private static async Task StopAsync()
        {
            var app = _app;
            _app = null;
            RemoteTunnel.Stop();
            StopStatus();
            foreach (var c in Clients.Keys) c.Queue.Writer.TryComplete();
            UpdateSilence();
            if (app == null) return;
            try { await app.StopAsync(TimeSpan.FromSeconds(2)); await app.DisposeAsync(); } catch { }
            AppLog.Write("Remoto", "ascolto da telefono spento");
        }

        private static bool CodeOk(string? given)
        {
            if (string.IsNullOrEmpty(given)) return false;
            var a = Encoding.UTF8.GetBytes(given.Trim().ToUpperInvariant());
            var b = Encoding.UTF8.GetBytes(Get().Code);
            return CryptographicOperations.FixedTimeEquals(a, b);
        }

        // Wrong codes are rate-limited: 5 failures in 10 minutes from one address lock that address out for the rest of the window, and
        // 40 failures from everyone put together lock the code check altogether (a guesser spread over many addresses). Through the tunnel every
        // request comes from this PC, so the real address is read from Cloudflare's CF-Connecting-IP header - trusted only when the request is local.
        private static readonly object FailLock = new();
        private static readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.Queue<DateTime>> Failures = new();
        private static readonly System.Collections.Generic.Queue<DateTime> AllFailures = new();
        private const int MaxPerAddress = 5, MaxTotal = 40;
        private static readonly TimeSpan FailWindow = TimeSpan.FromMinutes(10);

        private static string ClientKey(HttpContext ctx)
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ip != null && IPAddress.IsLoopback(ip) && ctx.Request.Headers["CF-Connecting-IP"].ToString() is { Length: > 0 } real) return real;
            return ip?.ToString() ?? "?";
        }

        private static void Prune(DateTime now)
        {
            while (AllFailures.Count > 0 && now - AllFailures.Peek() > FailWindow) AllFailures.Dequeue();
            foreach (var k in Failures.Keys.ToList())
            {
                var q = Failures[k];
                while (q.Count > 0 && now - q.Peek() > FailWindow) q.Dequeue();
                if (q.Count == 0) Failures.Remove(k);
            }
        }

        private static bool LockedOut(string key)
        {
            lock (FailLock)
            {
                Prune(DateTime.UtcNow);
                return AllFailures.Count >= MaxTotal || (Failures.TryGetValue(key, out var q) && q.Count >= MaxPerAddress);
            }
        }

        private static void NoteFailure(string key)
        {
            lock (FailLock)
            {
                var now = DateTime.UtcNow; Prune(now);
                if (!Failures.TryGetValue(key, out var q)) Failures[key] = q = new();
                q.Enqueue(now); AllFailures.Enqueue(now);
            }
            AppLog.Write("Remoto", $"codice errato da {key}");
        }

        private static async Task HandleSocket(HttpContext ctx)
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            var key = ClientKey(ctx);
            if (LockedOut(key)) { ctx.Response.StatusCode = 429; return; }
            if (!CodeOk(ctx.Request.Query["code"])) { NoteFailure(key); ctx.Response.StatusCode = 403; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var client = new Client();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            Clients[client] = 0;
            UpdateSilence();
            AppLog.Write("Remoto", $"telefono collegato ({Clients.Count})");
            try
            {
                lock (Lock) { if (_outRate > 0) client.Queue.Writer.TryWrite(RateMessage(_outRate)); }
                var sender = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var item in client.Queue.Reader.ReadAllAsync(cts.Token))
                        {
                            if (ws.State != WebSocketState.Open) break;
                            if (item is string s) await ws.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Text, true, cts.Token);
                            else await ws.SendAsync((byte[])item, WebSocketMessageType.Binary, true, cts.Token);
                        }
                    }
                    catch { /* client gone */ }
                    cts.Cancel();
                });
                var buf = new byte[512];
                while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
                {
                    var r = await ws.ReceiveAsync(buf, cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    if (r.MessageType == WebSocketMessageType.Text && r.EndOfMessage) Command(Encoding.UTF8.GetString(buf, 0, r.Count), client);
                }
                client.Queue.Writer.TryComplete();
                await sender;
            }
            catch { /* disconnect */ }
            finally
            {
                Clients.TryRemove(client, out _);
                UpdateSilence();
                AppLog.Write("Remoto", $"telefono scollegato ({Clients.Count})");
            }
        }

        private static string RateMessage(int rate) => "{\"rate\":" + rate + "}";

        // ----- control from the phone: the SDR (Spettro) tab's receiver, driven the way the on-screen controls do -----

        /// <summary>The Spettro tab's receiver; set when that tab is first opened on the PC. Null until then.</summary>
        public static SpectrumViewModel? Radio { get; set; }

        private static System.Threading.Timer? _statusTimer;
        private static int _rowCount;

        private static long _phoneStartTicks;

        /// <summary>True for a few seconds after the phone asked to start something: a busy dongle is then freed without asking on the PC.</summary>
        public static bool PhoneJustStarted => _phoneStartTicks != 0 && Environment.TickCount64 - _phoneStartTicks < 8000;

        private static async Task<IResult> SstvImage(HttpContext ctx)
        {
            var key = ClientKey(ctx);
            if (LockedOut(key)) return Results.StatusCode(429);
            if (!CodeOk(ctx.Request.Query["code"])) { NoteFailure(key); return Results.StatusCode(403); }
            var name = ctx.Request.Query["n"].ToString();
            var app = Application.Current;
            if (app == null) return Results.NotFound();
            var path = await app.Dispatcher.InvokeAsync(() => PhoneModules.ImagePath(name));
            if (path == null || !System.IO.File.Exists(path)) return Results.NotFound();
            return Results.File(path, path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg");
        }

        private static void Command(string json, Client client)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var cmd = root.GetProperty("cmd").GetString();
                double num = root.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
                var text = root.TryGetProperty("s", out var s) ? s.GetString() : null;
                var key = root.TryGetProperty("k", out var k) ? k.GetString() : null;
                Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (cmd is "start" or "dvstart" or "mstart" or "mact" or "mtune" or "mscan" or "digital") _phoneStartTicks = Environment.TickCount64;
                    if (cmd != null && cmd.StartsWith("dv", StringComparison.Ordinal)) { DvCommand(cmd, num); return; }
                    if (cmd == "device") { PhoneModules.SelectDevice(text ?? "", (int)num); AppLog.Write("Remoto", $"chiavetta scelta dal telefono: {text} #{num}"); return; }
                    if (cmd == "watch")
                    {
                        client.Watch = text ?? "";
                        client.LastList = "";
                        if (client.Watch == "dec") client.Queue.Writer.TryWrite(PhoneModules.DecodeLists());
                        return;
                    }
                    if (cmd != null && cmd.StartsWith("dec", StringComparison.Ordinal)) { PhoneModules.DecodeCommand(cmd, text); AppLog.Write("Remoto", $"decodifica dal telefono: {cmd} {text}"); return; }
                    if (cmd is "mstart" or "mstop" or "mpause" or "mresume" or "mact" or "mtune" or "mscan") { PhoneModules.Command(cmd, text ?? "", key); AppLog.Write("Remoto", $"comando dal telefono: {cmd} {text} {key}"); return; }
                    if (Radio == null && cmd == "start") (Application.Current?.MainWindow as MainWindow)?.ShowTab("spectrum");
                    var r = Radio;
                    if (r == null) return;
                    switch (cmd)
                    {
                        case "start": if (r.StartCommand.CanExecute(null)) r.StartCommand.Execute(null); break;
                        case "stop": if (r.StopCommand.CanExecute(null)) r.StopCommand.Execute(null); break;
                        case "tune": r.TuneTo(Math.Clamp((long)num, 100_000, 6_000_000_000), false); break;
                        case "nudge": r.TuneTo(Math.Clamp(r.FrequencyHz + (long)num, 100_000, 6_000_000_000), false); break;
                        case "mode": if (Enum.TryParse<SDRCrew.Web.Models.DemodMode>(text, true, out var m)) r.Mode = m; break;
                        case "step": r.SelectedStep = SpectrumViewModel.StepOptions.FirstOrDefault(o => o.Hz == (long)num) ?? r.SelectedStep; break;
                        case "squelch": r.SquelchPercent = (int)num; break;
                        case "bw": r.BandwidthSlider = Math.Clamp(num, 0, 1000) / 1000.0; break;
                        case "agc": r.TunerAgc = num != 0; break;
                        case "smode": if (num >= 0 && num <= 2) r.DirectSamplingIndex = (int)num; break;
                        case "offset": r.OffsetTuning = num != 0; break;
                        case "rtlagc": r.RtlAgc = num != 0; break;
                        case "gain": r.GainIndex = (int)num; break;
                        case "nb": r.NoiseBlankerLevel = (int)num; break;
                        case "dnr": r.DnrLevel = (int)num; break;
                        case "ai": if (r.NeuralAvailable) r.NeuralLevel = (int)num; break;
                        case "notch": r.NotchEnabled = num != 0; break;
                        case "nhz": r.NotchFrequencyHz = num; break;
                        case "digital": r.DigitalVoiceOn = num != 0; break;        // not "dv...": those go to the DMR tab
                        case "analogdv": r.AnalogWithDv = num != 0; break;
                    }
                    AppLog.Write("Remoto", $"comando dal telefono: {cmd} {text} {num}");
                }));
            }
            catch { /* malformed message: ignore */ }
        }

        /// <summary>The DMR / digital voice tab's receiver; set when that tab is first opened (the phone's first DMR command opens it).</summary>
        public static Views.Dv.DvViewModel? Dv { get; set; }

        private static void DvCommand(string cmd, double num)
        {
            var d = Dv;
            if (d == null) { (Application.Current?.MainWindow as MainWindow)?.EnsureDvTab(); d = Dv; }
            if (d == null) return;
            switch (cmd)
            {
                case "dvstart": if (d.StartCommand.CanExecute(null)) d.StartCommand.Execute(null); break;
                case "dvstop": if (d.StopCommand.CanExecute(null)) d.StopCommand.Execute(null); break;
                case "dvtune": if (num >= 30_000_000 && num <= 1_800_000_000) { d.FrequencyHz = (long)num; d.OnVfoChanged(); } break;
                case "dvnudge": { var hz = d.FrequencyHz + (long)num; if (hz >= 30_000_000 && hz <= 1_800_000_000) { d.FrequencyHz = hz; d.OnVfoChanged(); } break; }
                case "dvagc": d.TunerAgc = num != 0; break;
                case "dvgain": d.GainIndex = (int)num; break;
            }
            AppLog.Write("Remoto", $"comando DMR dal telefono: {cmd} {num}");
        }

        private static void StartStatus()
        {
            _rowCount = 0;
            try { App.Services.GetRequiredService<ModuleManager>().Spectrum.RowUpdated += OnRow; } catch { }
            _statusTimer = new System.Threading.Timer(_ => SendStatus(), null, 500, 500);
        }

        private static void StopStatus()
        {
            _statusTimer?.Dispose(); _statusTimer = null;
            try { App.Services.GetRequiredService<ModuleManager>().Spectrum.RowUpdated -= OnRow; } catch { }
        }

        private static int _statusCount;

        private static void SendStatus()
        {
            if (Clients.IsEmpty) return;
            try
            {
                string msg = "", dvMsg = "";
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    var r = Radio;
                    msg = r == null
                        ? "{\"st\":{\"radio\":false}}"
                        : JsonSerializer.Serialize(new
                        {
                            st = new
                            {
                                radio = true,
                                running = r.IsRunning,
                                dev = PhoneModules.Devices(r),
                                hz = r.FrequencyHz,
                                mode = r.Mode.ToString(),
                                step = r.SelectedStep.Hz,
                                squelch = r.SquelchPercent,
                                snr = r.SnrText,
                                s = r.SMeterReadingText,
                                open = r.SquelchOpen,
                                bw = r.BandwidthHz,
                                bws = (int)Math.Round(r.BandwidthSlider * 1000),
                                agc = r.TunerAgc,
                                smok = r.IsNotHackrf,
                                sm = r.DirectSamplingIndex,
                                smodes = r.SamplingModes,
                                offset = r.OffsetTuning,
                                rtlagc = r.RtlAgc,
                                gi = r.GainIndex,
                                gm = r.GainMax,
                                gl = r.GainLabel,
                                nb = r.NoiseBlankerLevel,
                                dnr = r.DnrLevel,
                                ai = r.NeuralLevel,
                                aiok = r.NeuralAvailable,
                                notch = r.NotchEnabled,
                                nhz = (int)r.NotchFrequencyHz,
                                dvon = r.DigitalVoiceOn,
                                dvst = r.DigitalVoiceOn ? r.DvStatus : "",
                                adv = r.AnalogWithDv,
                                rds = r.RdsVisible ? r.RdsStation : "",
                                rdst = r.RdsVisible ? r.RdsText : "",
                            }
                        });
                    var d = Dv;
                    dvMsg = d == null
                        ? "{\"dv\":{\"ready\":false}}"
                        : JsonSerializer.Serialize(new
                        {
                            dv = new
                            {
                                ready = true,
                                running = d.IsRunning,
                                dev = PhoneModules.Devices(d),
                                hz = d.FrequencyHz,
                                ev = d.LastEventText,
                                evt = d.LastEventTime,
                                agc = d.TunerAgc,
                                gi = d.GainIndex,
                                gm = d.GainMax,
                                gl = d.GainLabel,
                                calls = d.Calls.Take(6).Select(c => new
                                {
                                    t = c.StartText,
                                    who = string.Join(" · ", new[] { c.Callsign, c.Name, c.City }.Where(x => !string.IsNullOrWhiteSpace(x))),
                                    id = c.OperatorIdText,
                                    tg = c.TgName.Length > 0 ? c.TgName : c.TgId,
                                    d = c.DurationText,
                                    live = c.Live,
                                }).ToList(),
                            }
                        });
                });
                Broadcast(msg);
                Broadcast(dvMsg);

                if (++_statusCount % 2 != 0) return;   // the lists once a second
                var watched = Clients.Keys.Select(c => c.Watch).Where(w => w.Length > 0).Distinct().ToList();
                var lists = new System.Collections.Generic.Dictionary<string, string>();
                var running = "";
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    running = PhoneModules.RunningMessage();
                    foreach (var w in watched) lists[w] = w == "dec" ? PhoneModules.DecodeMessage() : PhoneModules.Ids.Contains(w) ? PhoneModules.Message(w) : "";
                });
                Broadcast(running);
                foreach (var c in Clients.Keys)
                    // a long list that has not changed is not sent again (mobile data)
                    if (lists.TryGetValue(c.Watch, out var list) && list.Length > 0 && list != c.LastList) { c.LastList = list; c.Queue.Writer.TryWrite(list); }
            }
            catch { /* app closing */ }
        }

        // waterfall row: 5 per second is plenty on a phone. Frame = [1][centre Hz int64][rate int32][512 bins as bytes]
        private static void OnRow(SpectrumRow row)
        {
            if (Clients.IsEmpty || ++_rowCount % 2 != 0) return;
            var bins = row.Bins;
            var frame = new byte[13 + bins.Length];
            frame[0] = 1;
            BitConverter.TryWriteBytes(frame.AsSpan(1, 8), row.CenterFrequencyHz);
            BitConverter.TryWriteBytes(frame.AsSpan(9, 4), row.SampleRateHz);
            // The engine's bins are not absolute dB (its scale is arbitrary), so each row is sent relative to its own noise floor (the median bin):
            // byte = (dB over the median + 20) * 3, i.e. the floor sits at 60 and 65 dB over it is the top of the scale.
            var sorted = (double[])bins.Clone(); Array.Sort(sorted);
            var median = sorted[sorted.Length / 2];
            for (var i = 0; i < bins.Length; i++) frame[13 + i] = (byte)Math.Clamp((bins[i] - median + 20) * 3, 0, 255);
            Broadcast(frame);
        }

        /// <summary>Called by every PcmAudioPlayer for each block it plays (16-bit little-endian PCM). Cheap when nobody listens.</summary>
        public static void Feed(object source, byte[] pcm16, int count, int sampleRate, int channels)
        {
            if (Clients.IsEmpty || count < 2) return;
            lock (Lock)
            {
                // follow one source at a time: the one that last played; another takes over only after 1 s of silence from it
                var now = Environment.TickCount64;
                if (_activeSource != source)
                {
                    if (_activeSource != null && now - _activeTicks < 1000) return;
                    _activeSource = source;
                    StartSource(sampleRate);
                }
                _activeTicks = now;
                if (sampleRate != _srcRate) StartSource(sampleRate);

                var frames = count / (2 * channels);
                for (var i = 0; i < frames; i++)
                {
                    var acc = 0;
                    for (var c = 0; c < channels; c++) acc += BitConverter.ToInt16(pcm16, (i * channels + c) * 2);
                    Push((double)acc / channels);
                }
            }
        }

        private static void StartSource(int srcRate)
        {
            _srcRate = srcRate;
            var outRate = Math.Min(srcRate, MaxRate);
            _ratio = (double)srcRate / outRate;
            _acc = 0; _w = 0; _chunkFill = 0;
            if (outRate != _outRate)
            {
                _outRate = outRate;
                Broadcast(RateMessage(outRate));
            }
        }

        // box-filter average down to the output rate (a no-op ratio of 1 when the source is already <= 16 kHz)
        private static void Push(double x)
        {
            var take = Math.Min(1.0, _ratio - _w);
            _acc += x * take; _w += take;
            if (_w < _ratio - 1e-9) return;
            Emit((short)Math.Clamp(Math.Round(_acc / _ratio), short.MinValue, short.MaxValue));
            var rest = 1.0 - take;
            _acc = x * rest; _w = rest;
        }

        private static void Emit(short s)
        {
            Chunk[_chunkFill++] = s;
            if (_chunkFill < ChunkSamples) return;
            var bytes = new byte[ChunkSamples + 1];   // first byte = frame type: 0 audio, 1 waterfall row
            for (var i = 0; i < ChunkSamples; i++) bytes[i + 1] = MuLaw(Chunk[i]);
            _chunkFill = 0;
            Broadcast(bytes);
        }

        private static void Broadcast(object msg)
        {
            foreach (var c in Clients.Keys) c.Queue.Writer.TryWrite(msg);
        }

        private static byte MuLaw(short sample)
        {
            const int Bias = 0x84, Clip = 32635;
            int pcm = sample;
            var sign = (pcm >> 8) & 0x80;
            if (sign != 0) pcm = -pcm;
            if (pcm > Clip) pcm = Clip;
            pcm += Bias;
            var exp = 7;
            for (var mask = 0x4000; (pcm & mask) == 0 && exp > 0; exp--, mask >>= 1) { }
            var man = (pcm >> (exp + 3)) & 0x0F;
            return (byte)~(sign | (exp << 4) | man);
        }
    }
}
