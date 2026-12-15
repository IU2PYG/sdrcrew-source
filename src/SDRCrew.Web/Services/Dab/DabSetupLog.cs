using System;
using System.IO;
using System.Text;

namespace SDRCrew.Web.Services.Dab
{
    // Diagnostic log of the last "Prima sintonizzazione" run, so a user for whom it went wrong can send it for analysis.
    //
    // The scanner, the DAB engine and the dongle hub already report what they do with Console.WriteLine (nobody sees
    // that in the desktop app). For the duration of a run Console.Out and Console.Error are teed into an in-memory
    // buffer with a timestamp per line, so the whole story of the run is kept without touching every call site. The
    // buffer lives until the next run starts.
    public static class DabSetupLog
    {
        private const int MaxChars = 400_000;   // a full 38-channel run is ~15 KB; this only guards against a runaway loop
        private static readonly object Gate = new();
        private static readonly object SwapGate = new();
        private static readonly StringBuilder Buffer = new();
        private static TextWriter? _originalOut, _originalErr;

        public static bool HasLog { get { lock (Gate) return Buffer.Length > 0; } }
        public static DateTime? StartedAtUtc { get; private set; }

        /// <summary>Starts a new log (the previous one is dropped) and begins capturing console output.</summary>
        public static void Begin(string header)
        {
            lock (Gate)
            {
                Buffer.Clear();
                StartedAtUtc = DateTime.UtcNow;
            }
            // Swapping the console writers happens outside Gate: a thread printing holds the console's own lock and then
            // takes Gate in Append, so taking them in the opposite order here could deadlock.
            lock (SwapGate)
            {
                if (_originalOut == null)
                {
                    _originalOut = Console.Out;
                    _originalErr = Console.Error;
                    Console.SetOut(new TeeWriter(_originalOut, "", Append));
                    Console.SetError(new TeeWriter(_originalErr!, "[err] ", Append));
                }
            }
            Write(header);
        }

        /// <summary>Stops capturing; the text stays available for <see cref="GetText"/>.</summary>
        public static void End()
        {
            lock (SwapGate)
            {
                if (_originalOut == null) return;
                Console.SetOut(_originalOut);
                Console.SetError(_originalErr!);
                _originalOut = _originalErr = null;
            }
            Write("--- fine del log ---");
            // also kept on disk, so what happened in the last setup can be read without sending it anywhere
            try { File.WriteAllText(Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "dab_setup_last.log"), GetText(), Encoding.UTF8); } catch { }
        }

        public static void Write(string line) => Append(line);

        public static string GetText()
        {
            lock (Gate) return Buffer.ToString();
        }

        private static void Append(string line)
        {
            // the per-frame lines (10 a second) and the null-search retries would fill the log long before a 40-channel run ends
            if (line.StartsWith("[DAB live] frame", StringComparison.Ordinal) || line.StartsWith("[DAB null-search-precise] attempt", StringComparison.Ordinal)) return;
            lock (Gate)
            {
                if (Buffer.Length > MaxChars) return;
                Buffer.Append('[').Append(DateTime.Now.ToString("HH:mm:ss.f")).Append("] ").Append(line).Append("\r\n");
            }
        }

        // Forwards everything to the original writer and hands each completed line to the log.
        private sealed class TeeWriter : TextWriter
        {
            private readonly TextWriter _inner;
            private readonly string _prefix;
            private readonly Action<string> _sink;
            private readonly StringBuilder _line = new();

            public TeeWriter(TextWriter inner, string prefix, Action<string> sink) { _inner = inner; _prefix = prefix; _sink = sink; }

            public override Encoding Encoding => _inner.Encoding;

            public override void Write(char value)
            {
                try { _inner.Write(value); } catch { }
                lock (_line)
                {
                    if (value == '\n')
                    {
                        var text = _line.ToString().TrimEnd('\r');
                        _line.Clear();
                        if (text.Length > 0) _sink(_prefix + text);
                    }
                    else _line.Append(value);
                }
            }

            public override void Write(string? value)
            {
                if (value == null) return;
                foreach (var c in value) Write(c);
            }

            public override void WriteLine(string? value) => Write((value ?? "") + "\n");
        }
    }
}
