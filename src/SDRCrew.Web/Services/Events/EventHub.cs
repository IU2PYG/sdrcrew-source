using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Events
{
    public sealed class EventSettings
    {
        public bool WebhookEnabled { get; set; }
        public string WebhookUrl { get; set; } = "";
        public bool MqttEnabled { get; set; }
        public string MqttHost { get; set; } = "127.0.0.1";
        public int MqttPort { get; set; } = 1883;
        public string MqttTopicPrefix { get; set; } = "sdrcrew";
        public string MqttUser { get; set; } = "";
        public string MqttPassword { get; set; } = "";
        public bool CsvEnabled { get; set; }
        public string CsvPath { get; set; } = "";
    }

    /// <summary>
    /// Events of the program (an aircraft squawking an emergency code, a radiosonde coming down near you, a satellite pass starting) sent where the user
    /// wants them: a web address (webhook, JSON POST), an MQTT broker (topic prefix/topic, JSON payload; plain TCP, no TLS) and/or a CSV file.
    /// All off until the user turns them on in the Sources tab; sending never blocks the program and a failure is only reported in the status line.
    /// </summary>
    public static class EventHub
    {
        private static readonly string PathOf = Path.Combine(Rtl433SettingsStore.AppDataDir, "events_settings.json");
        private static readonly object Lock = new();
        private static EventSettings? _cached;
        private static readonly Channel<JsonObject> Queue = Channel.CreateBounded<JsonObject>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
        private static readonly Dictionary<string, DateTime> LastSent = new();
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
        private static bool _started;

        public static string Status { get; private set; } = "";
        public static long Sent { get; private set; }
        public static event Action? StatusChanged;

        public static EventSettings Load()
        {
            lock (Lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(PathOf)) _cached = JsonSerializer.Deserialize<EventSettings>(File.ReadAllText(PathOf)); } catch { }
                return _cached ??= new EventSettings();
            }
        }

        public static void Save(EventSettings s)
        {
            lock (Lock) { _cached = s; try { File.WriteAllText(PathOf, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { } }
        }

        public static bool AnythingOn { get { var s = Load(); return s.WebhookEnabled || s.MqttEnabled || s.CsvEnabled; } }

        /// <summary>The same event (same <paramref name="key"/>) is sent again only after <paramref name="quiet"/>.</summary>
        public static void PublishOnce(string key, TimeSpan quiet, string topic, string title, string text, JsonObject? data = null)
        {
            lock (LastSent)
            {
                if (LastSent.TryGetValue(key, out var t) && DateTime.UtcNow - t < quiet) return;
                LastSent[key] = DateTime.UtcNow;
            }
            Publish(topic, title, text, data);
        }

        public static void Publish(string topic, string title, string text, JsonObject? data = null)
        {
            if (topic != "test") SDRCrew.Web.Services.Diary.Diary.Add(SDRCrew.Web.Services.Diary.DiaryKind.FromTopic(topic), title, text);   // the local diary records every event, sent out or not
            if (!AnythingOn) return;
            var o = new JsonObject
            {
                ["time"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                ["topic"] = topic, ["title"] = title, ["text"] = text,
            };
            if (data != null) o["data"] = data;
            lock (Lock) { if (!_started) { _started = true; _ = Task.Run(Loop); } }
            Queue.Writer.TryWrite(o);
        }

        private static async Task Loop()
        {
            await foreach (var ev in Queue.Reader.ReadAllAsync())
            {
                var s = Load(); var json = ev.ToJsonString(); var topic = ev["topic"]!.GetValue<string>(); var errors = new List<string>(); var ok = 0;
                if (s.CsvEnabled)
                {
                    try
                    {
                        var path = string.IsNullOrWhiteSpace(s.CsvPath) ? Path.Combine(Rtl433SettingsStore.AppDataDir, "events.csv") : s.CsvPath;
                        var header = !File.Exists(path);
                        string Q(string v) => "\"" + v.Replace("\"", "\"\"") + "\"";
                        File.AppendAllText(path, (header ? "time_utc,topic,title,text\r\n" : "") + string.Join(",", Q(ev["time"]!.GetValue<string>()), Q(topic), Q(ev["title"]!.GetValue<string>()), Q(ev["text"]!.GetValue<string>())) + "\r\n", new UTF8Encoding(false));
                        ok++;
                    }
                    catch (Exception ex) { errors.Add("CSV: " + ex.Message); }
                }
                if (s.WebhookEnabled && s.WebhookUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    try { using var resp = await Http.PostAsync(s.WebhookUrl, new StringContent(json, Encoding.UTF8, "application/json")); if (resp.IsSuccessStatusCode) ok++; else errors.Add("webhook: " + (int)resp.StatusCode); }
                    catch (Exception ex) { errors.Add("webhook: " + ex.Message); }
                }
                if (s.MqttEnabled)
                {
                    try { await MqttPublish(s, (s.MqttTopicPrefix.Trim('/') + "/" + topic).Trim('/'), json); ok++; }
                    catch (Exception ex) { errors.Add("MQTT: " + ex.Message); }
                }
                Sent += ok;
                Status = errors.Count == 0 ? Loc.T($"Eventi inviati: {Sent}", $"Events sent: {Sent}") : Loc.T("Evento non inviato: ", "Event not sent: ") + string.Join("; ", errors);
                StatusChanged?.Invoke();
            }
        }

        // ---------------------------------------------------------------- MQTT 3.1.1, QoS 0, one short connection per event

        private static void PutString(List<byte> b, string s) { var u = Encoding.UTF8.GetBytes(s); b.Add((byte)(u.Length >> 8)); b.Add((byte)u.Length); b.AddRange(u); }
        private static void PutLength(List<byte> b, int n) { do { var d = n % 128; n /= 128; if (n > 0) d |= 0x80; b.Add((byte)d); } while (n > 0); }

        /// <summary>The bytes of an MQTT CONNECT packet (clean session, 30 s keep-alive; user and password when given).</summary>
        public static byte[] MqttConnectPacket(string clientId, string user, string password)
        {
            var body = new List<byte>();
            PutString(body, "MQTT"); body.Add(4);
            var flags = 0x02; if (user.Length > 0) { flags |= 0x80; if (password.Length > 0) flags |= 0x40; }
            body.Add((byte)flags); body.Add(0); body.Add(30);
            PutString(body, clientId); if (user.Length > 0) { PutString(body, user); if (password.Length > 0) PutString(body, password); }
            var p = new List<byte> { 0x10 }; PutLength(p, body.Count); p.AddRange(body); return p.ToArray();
        }

        public static byte[] MqttPublishPacket(string topic, string payload)
        {
            var body = new List<byte>(); PutString(body, topic); body.AddRange(Encoding.UTF8.GetBytes(payload));
            var p = new List<byte> { 0x30 }; PutLength(p, body.Count); p.AddRange(body); return p.ToArray();
        }

        private static async Task MqttPublish(EventSettings s, string topic, string payload)
        {
            using var c = new TcpClient();
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
            await c.ConnectAsync(s.MqttHost, s.MqttPort, cts.Token);
            var st = c.GetStream();
            var connect = MqttConnectPacket("sdrcrew-" + Guid.NewGuid().ToString("N")[..8], s.MqttUser, s.MqttPassword);
            await st.WriteAsync(connect, cts.Token);
            var ack = new byte[4]; var got = 0;
            while (got < 4) { var n = await st.ReadAsync(ack.AsMemory(got, 4 - got), cts.Token); if (n == 0) throw new IOException("the broker closed the connection"); got += n; }
            if (ack[0] != 0x20 || ack[3] != 0) throw new IOException("the broker refused the connection (code " + ack[3] + ")");
            await st.WriteAsync(MqttPublishPacket(topic, payload), cts.Token);
            await st.WriteAsync(new byte[] { 0xE0, 0x00 }, cts.Token);
        }
    }
}
