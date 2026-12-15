using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    /// <summary>One upcoming launch of the Launch Library 2 (The Space Devs, free tier, attribution required).</summary>
    public sealed record LaunchInfo(string Name, DateTime NetUtc, string Status, string Provider, string Mission, string MissionType, string Pad, string Location);

    public static class LaunchSchedule
    {
        private static (DateTime At, List<LaunchInfo> Data)? _cache;

        /// <summary>The "results" of a Launch Library 2 list (mode=list) as launches; entries without a name or a time are skipped.</summary>
        public static List<LaunchInfo> Parse(string json)
        {
            var res = new List<LaunchInfo>();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array) return res;
            string S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            foreach (var e in arr.EnumerateArray())
            {
                if (!DateTime.TryParse(S(e, "net"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var net)) continue;
                var name = S(e, "name"); if (name.Length == 0) continue;
                var status = e.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object ? S(st, "name") : "";
                res.Add(new LaunchInfo(name, net, status, S(e, "lsp_name"), S(e, "mission"), S(e, "mission_type"), S(e, "pad"), S(e, "location")));
            }
            return res;
        }

        /// <summary>Upcoming launches, nearest first. The free API allows about 15 calls an hour, so a result is kept for ten minutes. Null when the service cannot be reached.</summary>
        public static async Task<List<LaunchInfo>?> FetchAsync(int limit = 15, CancellationToken ct = default)
        {
            if (_cache is { } c && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(10)) return c.Data;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew-launches");
                var json = await http.GetStringAsync($"https://ll.thespacedevs.com/2.2.0/launch/upcoming/?limit={limit}&mode=list", ct);
                var list = Parse(json); list.Sort((a, b) => a.NetUtc.CompareTo(b.NetUtc));
                _cache = (DateTime.UtcNow, list); return list;
            }
            catch (Exception) { return null; }
        }
    }
}
