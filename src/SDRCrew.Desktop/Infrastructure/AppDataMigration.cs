using System;
using System.IO;

namespace SDRCrew.Desktop.Infrastructure
{
    // One-time migration for anyone who ran the app before the SdrHub -> SDRCrew rename: copies the
    // old %AppData%/%LocalAppData%\SdrHub folders (settings, scanner memories, map tile cache, ...)
    // to their new \SDRCrew location, so the rename doesn't look like the app forgot everything.
    // Best-effort and non-destructive - the old folder is left untouched, never deleted, and any
    // failure just falls back to a fresh start under the new name.
    public static class AppDataMigration
    {
        // Call once, before anything (LanguageSettings, the settings stores, ...) has a chance to
        // create the new "SDRCrew" folder - once it exists this becomes a no-op.
        public static void RunIfNeeded()
        {
            TryMigrate(Environment.SpecialFolder.ApplicationData);
            TryMigrate(Environment.SpecialFolder.LocalApplicationData);
        }

        private static void TryMigrate(Environment.SpecialFolder folder)
        {
            try
            {
                var root = Environment.GetFolderPath(folder);
                var oldDir = Path.Combine(root, "SdrHub");
                var newDir = Path.Combine(root, "SDRCrew");
                if (!Directory.Exists(oldDir) || Directory.Exists(newDir)) return;
                CopyDirectory(oldDir, newDir);
            }
            catch { /* best effort - a fresh start under the new name is an acceptable fallback */ }
        }

        private static void CopyDirectory(string source, string dest)
        {
            Directory.CreateDirectory(dest);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: false);
            foreach (var dir in Directory.GetDirectories(source))
                CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)));
        }
    }
}
