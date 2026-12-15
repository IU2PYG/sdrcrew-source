using System;
using System.IO;
using System.Threading.Tasks;
using SDRCrew.Web.Services;
using Velopack;
using Velopack.Sources;

namespace SDRCrew.Desktop.Infrastructure
{
    // Live update, via Velopack (github.com/velopack/velopack) pulling from a small public Codeberg
    // repository that holds only the packaged releases - the actual source code repo stays private.
    // Startup calls CheckAsync() once; a positive result is shown to the user (see UpdateDialog), who
    // decides whether to install now. Nothing here runs unless the app was actually installed by
    // Velopack's own installer (UpdateManager.IsInstalled is false for a plain `dotnet build` run,
    // which is the normal case on the dev machine) - update checks are a silent no-op in that case.
    //
    // Alpha channel for the testers: alpha builds (versions like 3.4.0-alpha.2) live in a PRIVATE repository; the program reads it with the tester key
    // (a read-only access token the author gives to each tester, stored encrypted in the user's data folder). Without the key nothing of the alpha is ever
    // visible. A tester follows both repositories and gets whichever version is newer: an alpha, or the normal release that replaces it.
    public static class UpdateService
    {
        // Public repo (release packages only, no source) - see README "Aggiornamento automatico".
        private const string ReleasesRepoUrl = "https://codeberg.org/IU2PYG/sdrcrew-releases";
        // Private repo for the alpha builds (needs the tester key).
        private const string AlphaRepoUrl = "https://codeberg.org/IU2PYG/sdrcrew-alpha";

        private static UpdateManager? _stable;
        private static UpdateManager? _alphaMgr; private static string _alphaMgrKey = "";
        private static UpdateManager? _active;     // the manager that found the update being offered: it must also download and apply it

        private static string ChannelFile => Path.Combine(PlatformPaths.UserDataDir, "update_channel.txt");
        private static string KeyFile => Path.Combine(PlatformPaths.UserDataDir, "alpha_key.dat");

        /// <summary>True when this installation also looks for alpha builds (the user's choice; an alpha build running follows alpha until told otherwise).</summary>
        public static bool AlphaChannel
        {
            get
            {
                try { if (File.Exists(ChannelFile)) return File.ReadAllText(ChannelFile).Trim().Equals("alpha", StringComparison.OrdinalIgnoreCase); } catch { }
                try { return Stable?.CurrentVersion is { IsPrerelease: true }; } catch { return false; }
            }
            set { try { File.WriteAllText(ChannelFile, value ? "alpha" : "stable"); } catch { } }
        }

        /// <summary>The tester key (read-only access token of the private alpha repository): the one typed in Settings (kept encrypted), or else the one built into an alpha installer; empty when none.</summary>
        public static string AlphaKey
        {
            get
            {
                try { if (File.Exists(KeyFile)) { var typed = SecretStore.Unprotect(File.ReadAllText(KeyFile).Trim()) ?? ""; if (typed.Length > 0) return typed; } } catch { }
                return TesterKeyCodec.Decode(AlphaBuildKey.Encoded);
            }
            set
            {
                try
                {
                    var v = (value ?? "").Trim();
                    if (v.Length == 0) { if (File.Exists(KeyFile)) File.Delete(KeyFile); }
                    else File.WriteAllText(KeyFile, SecretStore.Protect(v) ?? "");
                }
                catch { }
            }
        }

        private static UpdateManager? Stable => ReleasesRepoUrl.Length == 0 ? null : _stable ??= new UpdateManager(new GiteaSource(ReleasesRepoUrl, accessToken: null, prerelease: false));

        private static UpdateManager? Alpha
        {
            get
            {
                var key = AlphaKey;
                if (!AlphaChannel || key.Length == 0) return null;
                if (_alphaMgr == null || _alphaMgrKey != key) { _alphaMgr = new UpdateManager(new GiteaSource(AlphaRepoUrl, accessToken: key, prerelease: true)); _alphaMgrKey = key; }
                return _alphaMgr;
            }
        }

        /// <summary>Checked once at startup and from the manual "Controlla aggiornamenti" action. Never throws.</summary>
        public static async Task<UpdateInfo?> CheckAsync()
        {
            var stable = Stable;
            if (stable == null || !stable.IsInstalled) return null;
            UpdateInfo? best = null; UpdateManager? bestMgr = null;
            try { var i = await stable.CheckForUpdatesAsync(); if (i != null) { best = i; bestMgr = stable; } }
            catch { }       // offline, Codeberg unreachable, ...: fail quiet, this is a background check
            var alpha = Alpha;
            if (alpha != null)
            {
                try
                {
                    var i = await alpha.CheckForUpdatesAsync();
                    if (i != null && (best == null || i.TargetFullRelease.Version > best.TargetFullRelease.Version)) { best = i; bestMgr = alpha; }
                }
                catch { }   // wrong key or no network: the alpha is simply not seen
            }
            _active = bestMgr;
            return best;
        }

        /// <summary>Downloads the update already found by <see cref="CheckAsync"/>, reporting 0-100.</summary>
        public static Task DownloadAsync(UpdateInfo info, Action<int> onProgress) => (_active ?? Stable)!.DownloadUpdatesAsync(info, onProgress);

        /// <summary>Applies the downloaded update and restarts the app. Does not return.</summary>
        public static void ApplyAndRestart(UpdateInfo info) => (_active ?? Stable)!.ApplyUpdatesAndRestart(info);

        /// <summary>The version currently running, or null when not installed via Velopack (dev builds).</summary>
        public static SemanticVersion? CurrentVersion => Stable?.CurrentVersion;
    }
}
