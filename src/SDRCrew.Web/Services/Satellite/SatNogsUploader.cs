using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Optional sharing of received AX.25 frames with the SatNOGS DB telemetry API (off unless the user turns it on and gives a station name).
    /// The form fields are the ones used by SatNOGS' own clients (noradID, source, timestamp, locator, longitude, latitude, frame as upper-case hex).
    /// Not tested against the live server: a failure is only logged.
    /// </summary>
    public static class SatNogsUploader
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
        public const string Endpoint = "https://db.satnogs.org/api/telemetry/";

        public static async Task<string> SendAsync(int norad, string source, string? token, double lat, double lon, DateTime timeUtc, byte[] frame)
        {
            var form = new Dictionary<string, string>
            {
                ["noradID"] = norad.ToString(CultureInfo.InvariantCulture),
                ["source"] = source,
                ["timestamp"] = timeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                ["locator"] = "longLat",
                ["longitude"] = lon.ToString("0.000", CultureInfo.InvariantCulture),
                ["latitude"] = lat.ToString("0.000", CultureInfo.InvariantCulture),
                ["frame"] = Convert.ToHexString(frame),
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = new FormUrlEncodedContent(form) };
            if (!string.IsNullOrWhiteSpace(token)) req.Headers.TryAddWithoutValidation("Authorization", "Token " + token.Trim());
            using var resp = await Http.SendAsync(req);
            return ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture);
        }
    }
}
