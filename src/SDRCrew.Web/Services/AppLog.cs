using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SDRCrew.Web.Services
{
    // Rolling diagnostic log of the whole app, kept in memory since startup so that "Segnala un problema" can send what
    // happened without the user having to know which module misbehaved.
    //
    // Two sources feed it: the modules that call Write("AIS", "...") and everything that is already printed with
    // Console.WriteLine (the DAB engine, the dongle hub), which Install() tees into the same buffer. Nothing is written to
    // disk and nothing leaves the PC unless the user presses the send button.
    public static class AppLog
    {
        private const int MaxLines = 4000;       // ~ the last several minutes of a busy session
        private const int MaxLineChars = 600;     // a runaway message must not eat the buffer
        private static readonly object Gate = new();
        private static readonly LinkedList<string> Lines = new();
        private static bool _installed;

        /// <summary>Starts capturing Console output into the log. Call once at startup; later calls do nothing.</summary>
        public static void Install()
        {
            lock (Gate)
            {
                if (_installed) return;
                _installed = true;
            }
            // Outside Gate: the console's own lock is taken first by whoever prints, then Gate in Append.
            Console.SetOut(new TeeWriter(Console.Out, "", Append));
            Console.SetError(new TeeWriter(Console.Error, "[err] ", Append));
            Write("App", "log avviato");
        }

        public static void Write(string module, string message) => Append($"[{module}] {message}");

        public static string GetText()
        {
            lock (Gate) return string.Join("\r\n", Lines);
        }

        private static void Append(string text)
        {
            if (text.Length > MaxLineChars) text = text[..MaxLineChars] + "…";
            var line = DateTime.Now.ToString("HH:mm:ss.f") + " " + text;
            lock (Gate)
            {
                Lines.AddLast(line);
                while (Lines.Count > MaxLines) Lines.RemoveFirst();
            }
        }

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
