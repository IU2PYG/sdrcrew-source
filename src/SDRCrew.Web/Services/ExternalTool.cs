using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;

namespace SDRCrew.Web.Services
{
    /// <summary>The bundled program cannot be started on this system (missing file, or a program that exists only for Windows so far).</summary>
    public sealed class ExternalToolUnavailableException : Exception
    {
        public ExternalToolUnavailableException(string message) : base(message) { }
    }

    /// <summary>
    /// The one place that starts the programs SDRCrew still carries with it (rtl_433, dumpvdl2...). It says clearly, in the
    /// user's language, when a program is not there or not available for this operating system, instead of an obscure "file not found"
    /// error, and on Linux and macOS it makes sure the file is executable. Meant to disappear program by program as they are rewritten in
    /// C# (ROADMAP_MP_1_ESTERNI.md); until then every start goes through here (ROADMAP_MP_2_NUCLEO.md, 1.1).
    /// </summary>
    public static class ExternalTool
    {
        public static bool IsAvailable(string path) => File.Exists(path);

        /// <summary>Checks that a start can work; throws <see cref="ExternalToolUnavailableException"/> with a clear message if not.</summary>
        public static void Prepare(ProcessStartInfo psi)
        {
            var file = psi.FileName;
            // a name without a folder is a system program found through the PATH (explorer, powershell...): nothing to check
            if (string.IsNullOrEmpty(file) || !Path.IsPathRooted(file)) return;
            var name = Path.GetFileNameWithoutExtension(file);
            if (!File.Exists(file))
            {
                throw new ExternalToolUnavailableException(OperatingSystem.IsWindows()
                    ? Loc.T($"{name} non trovato ({file}).", $"{name} not found ({file}).")
                    : Loc.T($"{name} non è ancora disponibile su questo sistema ({PlatformPaths.RuntimeId}): per ora esiste solo per Windows.",
                            $"{name} is not available on this system yet ({PlatformPaths.RuntimeId}): for now it only exists for Windows."));
            }
            if (!OperatingSystem.IsWindows()) EnsureExecutable(file);
        }

        /// <summary>Starts the program after <see cref="Prepare"/>. Like <c>Process.Start</c>, it may return null.</summary>
        public static Process? Start(ProcessStartInfo psi)
        {
            Prepare(psi);
            return Process.Start(psi);
        }

        [UnsupportedOSPlatform("windows")]
        private static void EnsureExecutable(string file)
        {
            try
            {
                var mode = File.GetUnixFileMode(file);
                const UnixFileMode x = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                if ((mode & UnixFileMode.UserExecute) == 0) File.SetUnixFileMode(file, mode | x);
            }
            catch (Exception) { /* a read-only place: the start will say it */ }
        }
    }
}
