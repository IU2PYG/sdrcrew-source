using System;
using System.IO;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>Every text decoder of the Modi tab (STANAG, RTTY, PSK, CW, SELCAL, ...) also writes what it shows to a .txt, one file per
    /// listening session, in Documents\SDRCrew\Testi decodificati. Nothing is lost when the window is cleared or the program closes.</summary>
    public sealed class DecodedTextLog : IDisposable
    {
        public static string Folder => SDRCrew.Web.Services.PlatformPaths.Under(SDRCrew.Web.Services.PlatformPaths.Documents, "Testi decodificati");

        private readonly string _name;
        private StreamWriter? _w;
        private bool _failed;
        private readonly object _lock = new();

        public DecodedTextLog(string modeId, string suffix = "")
        {
            _name = modeId.ToUpperInvariant() + suffix + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt";
        }

        public void Write(string s)
        {
            if (_failed || string.IsNullOrEmpty(s)) return;
            lock (_lock)
            {
                try
                {
                    if (_w == null)
                    {
                        Directory.CreateDirectory(Folder);
                        _w = new StreamWriter(Path.Combine(Folder, _name), true, new UTF8Encoding(false)) { AutoFlush = true };
                    }
                    _w.Write(s);
                }
                catch { _failed = true; }
            }
        }

        public void Dispose() { lock (_lock) { try { _w?.Dispose(); } catch { } _w = null; } }

        /// <summary>Deletes every automatic save; returns how many files went.</summary>
        public static int DeleteAll()
        {
            var n = 0;
            try
            {
                if (!Directory.Exists(Folder)) return 0;
                foreach (var f in Directory.GetFiles(Folder, "*.txt")) { try { File.Delete(f); n++; } catch { } }
            }
            catch { }
            return n;
        }
    }
}
