using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Sonde
{
    /// <summary>
    /// Sends the packets this receiver decodes to SondeHub (PUT api.v2.sondehub.org/sondes/telemetry), like radiosonde_auto_rx does, so the
    /// sonde shows on the public map under the user's callsign. Off by default; it needs a callsign and the user's explicit choice.
    /// The fields are the ones of the API's "telemetry_format" (required: software_name, software_version, uploader_callsign, time_received,
    /// manufacturer, type, serial, frame, datetime, lat, lon, alt). Packets are sent in batches every 15 s; what cannot be sent for 5 minutes is dropped.
    /// </summary>
    public sealed class SondeHubUploader : IDisposable
    {
        public const string Url = "https://api.v2.sondehub.org/sondes/telemetry";
        private static readonly HttpClient Http = CreateHttp();
        private readonly SondeSettingsStore _store;
        private readonly object _lock = new();
        private readonly List<(DateTime Queued, JsonObject Item)> _pending = new();
        private readonly Timer _timer;
        private int _flushing;

        public int Sent { get; private set; }
        public int Failed { get; private set; }
        public string Status { get; private set; } = "";
        public event Action? StatusChanged;

        public SondeHubUploader(SondeSettingsStore store)
        {
            _store = store;
            _timer = new Timer(_ => _ = FlushAsync(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        }

        private static HttpClient CreateHttp()
        {
            var h = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            h.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew (radio amateur software; https://codeberg.org/IU2PYG/sdrcrew-releases)");
            return h;
        }

        public static bool ValidCallsign(string? c) => !string.IsNullOrWhiteSpace(c) && c.Trim().Length is >= 3 and <= 14 && c.Trim().All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '/' or '_');

        /// <summary>Manufacturer, type and subtype in the words of the SondeHub API, from what a decoder calls the sonde; null when it is not one of the known ones.</summary>
        public static (string Manufacturer, string Type, string? Subtype)? Classify(string decoderType)
        {
            var t = (decoderType ?? "").Trim().ToUpperInvariant().Replace(" ", "");
            if (t.StartsWith("RS41", StringComparison.Ordinal)) return ("Vaisala", "RS41", t is "RS41-SG" or "RS41-SGP" or "RS41-SGM" ? t : null);
            if (t.StartsWith("DFM", StringComparison.Ordinal))
            {
                var sub = t.Replace("-", "");
                return ("Graw", "DFM", sub is "DFM06" or "DFM09" or "DFM09P" or "DFM17" ? sub : null);
            }
            if (t.StartsWith("M10", StringComparison.Ordinal)) return ("Meteomodem", "M10", t == "M10" ? "M10" : null);
            if (t.StartsWith("M20", StringComparison.Ordinal)) return ("Meteomodem", "M20", t == "M20" ? "M20" : null);
            if (t.StartsWith("IMET", StringComparison.Ordinal)) return ("Intermet Systems", t.Contains("54") ? "iMet-54" : t.Contains("50") ? "iMet-50" : "iMet-4", null);
            if (t.StartsWith("LMS6", StringComparison.Ordinal)) return ("Lockheed Martin", "LMS6-400", null);
            if (t.Contains("RS11") || t.Contains("11G")) return ("Meisei", "RS-11G", null);
            if (t.StartsWith("IMS", StringComparison.Ordinal) || t.StartsWith("MEISEI", StringComparison.Ordinal)) return ("Meisei", "iMS-100", null);
            return null;
        }

        /// <summary>The API's telemetry object for a packet, or null when it must not be sent (no usable position, unknown sonde type).</summary>
        public static JsonObject? ToTelemetry(SondeFrame f, string callsign, string? antenna, DateTime nowUtc)
        {
            if (!f.HasPosition || f.AltitudeM is not double alt) return null;
            if (f.Sats is int sats && sats < 4) return null;
            if (Classify(f.Type) is not { } c) return null;
            var inv = CultureInfo.InvariantCulture;
            var o = new JsonObject
            {
                ["software_name"] = "SDRCrew",
                ["software_version"] = (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(SondeHubUploader).Assembly).GetName().Version?.ToString(3) ?? "0",
                ["uploader_callsign"] = callsign,
                ["time_received"] = nowUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", inv),
                ["manufacturer"] = c.Manufacturer,
                ["type"] = c.Type,
                ["serial"] = f.Id,
                ["frame"] = f.Frame,
                ["datetime"] = f.TimeUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", inv),
                ["lat"] = f.Latitude!.Value,
                ["lon"] = f.Longitude!.Value,
                ["alt"] = alt,
            };
            if (c.Subtype != null) o["subtype"] = c.Subtype;
            if (f.FrequencyMHz > 0) o["frequency"] = Math.Round(f.FrequencyMHz, 3);
            if (f.VelH is double vh) o["vel_h"] = vh;
            if (f.VelV is double vv) o["vel_v"] = vv;
            if (f.Heading is double hd) o["heading"] = hd;
            if (f.TempC is double tc) o["temp"] = tc;
            if (f.Humidity is double hu) o["humidity"] = hu;
            if (f.PressureHpa is double pr) o["pressure"] = pr;
            if (f.Battery is double b && b > 0 && b < 20) o["batt"] = b;
            if (f.Sats is int sa) o["sats"] = sa;
            if (!string.IsNullOrWhiteSpace(antenna)) o["uploader_antenna"] = antenna!.Trim();
            return o;
        }

        public void Enqueue(SondeFrame f)
        {
            var s = _store.Load();
            if (!s.UploadToSondeHub || !ValidCallsign(s.UploadCallsign)) return;
            var o = ToTelemetry(f, s.UploadCallsign!.Trim(), s.UploadAntenna, DateTime.UtcNow);
            if (o == null) return;
            lock (_lock) { _pending.Add((DateTime.UtcNow, o)); if (_pending.Count > 2000) _pending.RemoveRange(0, _pending.Count - 2000); }
        }

        public async Task FlushAsync()
        {
            if (Interlocked.Exchange(ref _flushing, 1) == 1) return;
            try
            {
                List<(DateTime Queued, JsonObject Item)> batch;
                lock (_lock)
                {
                    _pending.RemoveAll(p => DateTime.UtcNow - p.Queued > TimeSpan.FromMinutes(5));
                    if (_pending.Count == 0) return;
                    batch = new List<(DateTime, JsonObject)>(_pending);
                }
                var arr = new JsonArray();
                foreach (var p in batch) arr.Add(JsonNode.Parse(p.Item.ToJsonString()));
                using var req = new HttpRequestMessage(HttpMethod.Put, Url) { Content = new StringContent(arr.ToJsonString(), Encoding.UTF8, "application/json") };
                using var resp = await Http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    lock (_lock) _pending.RemoveAll(p => batch.Exists(b => ReferenceEquals(b.Item, p.Item)));
                    Sent += batch.Count;
                    Status = Loc.T($"Inviati a SondeHub: {Sent}", $"Sent to SondeHub: {Sent}");
                }
                else if ((int)resp.StatusCode is >= 400 and < 500)
                {
                    // refused for good (bad data): do not send the same batch again
                    lock (_lock) _pending.RemoveAll(p => batch.Exists(b => ReferenceEquals(b.Item, p.Item)));
                    Failed += batch.Count;
                    Status = Loc.T($"SondeHub ha rifiutato i dati ({(int)resp.StatusCode})", $"SondeHub refused the data ({(int)resp.StatusCode})");
                }
                else Status = Loc.T($"SondeHub non risponde ({(int)resp.StatusCode}), riprovo", $"SondeHub is not answering ({(int)resp.StatusCode}), will retry");
            }
            catch (Exception ex) { Status = Loc.T("Invio a SondeHub non riuscito: ", "Upload to SondeHub failed: ") + ex.Message; }
            finally { Interlocked.Exchange(ref _flushing, 0); StatusChanged?.Invoke(); }
        }

        public void Dispose() { _timer.Dispose(); }
    }
}

