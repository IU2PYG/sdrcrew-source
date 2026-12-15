using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // "Da fuori casa": a free Cloudflare quick tunnel (cloudflared, Apache-2.0) makes the phone page reachable from anywhere over https without
    // opening a port on the router, and works behind CGNAT. cloudflared is not part of the installer (55 MB): it is downloaded on the user's yes from
    // the official Cloudflare release, the SHA-256 GitHub publishes for the file is checked, and it runs as a child of SDRCrew (stops with it).
    // The address (https://<random>.trycloudflare.com) is new every time the tunnel starts. Access still needs the code; failed codes are rate-limited
    // in RemoteListen. Traffic passes through Cloudflare's network (they can in principle see it): say so wherever the switch is shown.
    public static class RemoteTunnel
    {
        private const string LatestApi = "https://api.github.com/repos/cloudflare/cloudflared/releases/latest";
        private static readonly Regex UrlRx = new(@"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.Compiled);

        public static string Folder => Path.Combine(Rtl433SettingsStore.AppDataDir, "cloudflared");
        public static string ExePath => Path.Combine(Folder, "cloudflared.exe");
        public static bool Installed => File.Exists(ExePath);

        /// <summary>The public address once the tunnel is up, else "".</summary>
        public static string Url { get; private set; } = "";
        /// <summary>What is happening, for the Settings page ("scarico…", "avvio…", an error).</summary>
        public static string Status { get; private set; } = "";
        public static bool IsRunning => _proc is { HasExited: false };
        public static event Action? Changed;

        private static Process? _proc;
        private static CancellationTokenSource? _cts;

        private static void Set(string status, string url = "") { Status = status; Url = url; Changed?.Invoke(); }

        /// <summary>Downloads cloudflared if it is not there yet. Throws with a readable message on failure; nothing is kept when the hash differs.</summary>
        public static async Task EnsureInstalledAsync(CancellationToken ct = default)
        {
            if (Installed) return;
            Set(Loc.T("Scarico cloudflared…", "Downloading cloudflared…"));
            Directory.CreateDirectory(Folder);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            using var doc = JsonDocument.Parse(await http.GetStringAsync(LatestApi, ct));
            string? url = null, digest = null;
            foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
                if (a.GetProperty("name").GetString() == "cloudflared-windows-amd64.exe")
                {
                    url = a.GetProperty("browser_download_url").GetString();
                    digest = a.TryGetProperty("digest", out var d) ? d.GetString() : null;
                }
            if (url == null || digest == null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Loc.T("La release di cloudflared non indica lo SHA-256: scaricamento annullato.", "The cloudflared release gives no SHA-256: download cancelled."));
            var tmp = ExePath + ".part";
            try
            {
                using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    resp.EnsureSuccessStatusCode();
                    await using var src = await resp.Content.ReadAsStreamAsync(ct);
                    await using var dst = File.Create(tmp);
                    await src.CopyToAsync(dst, ct);
                }
                string hash;
                await using (var fs = File.OpenRead(tmp)) hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
                if (hash != digest[7..].ToLowerInvariant()) throw new InvalidDataException(Loc.T("Lo SHA-256 di cloudflared non corrisponde: file scartato.", "The cloudflared SHA-256 does not match: file discarded."));
                File.Move(tmp, ExePath, true);
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        /// <summary>Starts the tunnel to the local phone page (downloading cloudflared first if needed). Safe to call again: does nothing when it already runs.</summary>
        public static async Task StartAsync(int port)
        {
            if (IsRunning) return;
            _cts?.Cancel(); _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            try
            {
                await EnsureInstalledAsync(ct);
                Set(Loc.T("Avvio il tunnel…", "Starting the tunnel…"));
                var psi = new ProcessStartInfo(ExePath)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                };
                foreach (var a in new[] { "tunnel", "--url", $"http://127.0.0.1:{port}", "--no-autoupdate" }) psi.ArgumentList.Add(a);
                var p = SDRCrew.Web.Services.ExternalTool.Start(psi) ?? throw new InvalidOperationException("cloudflared non parte");
                _proc = p;
                void OnLine(string? line)
                {
                    if (line == null) return;
                    var m = UrlRx.Match(line);
                    if (m.Success && Url.Length == 0) { AppLog.Write("Remoto", "tunnel pronto: " + m.Value); Set(Loc.T("Tunnel attivo", "Tunnel active"), m.Value); }
                }
                p.ErrorDataReceived += (_, e) => OnLine(e.Data);
                p.OutputDataReceived += (_, e) => OnLine(e.Data);
                p.BeginErrorReadLine(); p.BeginOutputReadLine();
                _ = Task.Run(async () =>
                {
                    await p.WaitForExitAsync();
                    if (ct.IsCancellationRequested || !ReferenceEquals(_proc, p)) return;
                    _proc = null;
                    Set(Loc.T("Il tunnel si è fermato, riprovo tra poco…", "The tunnel stopped, retrying shortly…"));
                    try { await Task.Delay(5000, ct); await StartAsync(port); } catch { }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Write("Remoto", "tunnel: " + ex.Message);
                Set(Loc.T("Tunnel non avviato: ", "Tunnel not started: ") + ex.Message);
            }
        }

        public static void Stop()
        {
            _cts?.Cancel();
            var p = _proc; _proc = null;
            try { if (p is { HasExited: false }) p.Kill(true); } catch { }
            Set("");
        }
    }
}
