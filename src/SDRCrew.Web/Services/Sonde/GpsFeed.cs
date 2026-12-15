using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.IO.Ports;
using System.Text;
using System.Threading;

namespace SDRCrew.Web.Services.Sonde
{
    /// <summary>The receiver's own position from a GPS: where it is, and (when moving) which way it is going.</summary>
    public sealed record GpsFix(double Lat, double Lon, double? AltM, double? SpeedKmh, double? CourseDeg, DateTime AtUtc);

    /// <summary>
    /// Reads NMEA sentences (GGA and RMC) from a GPS on a serial port (a USB puck: COM3 at 9600 baud...) or sent over UDP (the phone apps that
    /// share the GPS on the network, or gpsd/NMEA multiplexers). The position replaces the locator as "where I am" in the radiosonde tab, and the
    /// course (when moving) gives the arrow that points to the sonde relative to the direction of travel.
    /// Mode 0 = off, 1 = serial port, 2 = UDP.
    /// </summary>
    public sealed class GpsFeed : IDisposable
    {
        public const int Off = 0, Serial = 1, Udp = 2;

        public event Action<GpsFix>? FixReceived;
        public event Action? StatusChanged;
        public string Status { get; private set; } = "";
        public GpsFix? Last { get; private set; }

        private CancellationTokenSource? _cts;
        private Thread? _thread;
        private double? _alt, _speed, _course;
        private readonly object _lock = new();

        public void Start(int mode, string port, int baud, int udpPort)
        {
            Stop();
            if (mode == Off) { SetStatus(""); return; }
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _thread = new Thread(() => { try { if (mode == Serial) RunSerial(port, baud, token); else RunUdp(udpPort, token); } catch (Exception ex) { SetStatus(Loc.T("GPS: errore ", "GPS: error ") + ex.Message); } })
            { IsBackground = true, Name = "gps-feed" };
            _thread.Start();
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            _cts = null;
            lock (_lock) { _alt = _speed = _course = null; }
        }

        public void Dispose() => Stop();

        private void SetStatus(string s) { Status = s; StatusChanged?.Invoke(); }

        // ------------------------------------------------------------------ transports
        private void RunUdp(int port, CancellationToken token)
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            SetStatus(Loc.T($"GPS: in attesa di NMEA sulla porta UDP {port}…", $"GPS: waiting for NMEA on UDP port {port}…"));
            using var reg = token.Register(() => { try { udp.Close(); } catch { } });
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (!token.IsCancellationRequested)
            {
                byte[] data;
                try { data = udp.Receive(ref ep); } catch { break; }
                foreach (var line in Encoding.ASCII.GetString(data).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) Feed(line);
            }
        }

        private void RunSerial(string port, int baud, CancellationToken token)
        {
            var name = port.Trim(); if (name.StartsWith(@"\\.\")) name = name[4..];   // the old way of writing it (backslash-backslash-dot-backslash, then COM3) -> "COM3"
            while (!token.IsCancellationRequested)
            {
                SerialPort? sp = null;
                try
                {
                    sp = new SerialPort(name, baud, Parity.None, 8, StopBits.One) { ReadTimeout = 1000 };   // the same on Windows (COM3), Linux (/dev/ttyUSB0) and macOS (/dev/cu.usbserial-…)
                    try { sp.Open(); }
                    catch (Exception ex) { sp.Dispose(); sp = null; SetStatus(Loc.T($"GPS: impossibile aprire {port} ({ex.Message}); riprovo…", $"GPS: cannot open {port} ({ex.Message}); retrying…")); }
                    if (sp != null)
                    {
                        SetStatus(Loc.T($"GPS: collegato a {port} a {baud} baud, aspetto la posizione…", $"GPS: connected to {port} at {baud} baud, waiting for a fix…"));
                        var buf = new byte[512]; var line = new StringBuilder();
                        while (!token.IsCancellationRequested)
                        {
                            int n;
                            try { n = sp.Read(buf, 0, buf.Length); }                 // waits at most 1 s: no data in that time is not an error
                            catch (TimeoutException) { continue; }
                            for (var i = 0; i < n; i++)
                            {
                                var c = (char)buf[i];
                                if (c == '\n') { Feed(line.ToString().Trim()); line.Clear(); }
                                else if (line.Length < 200) line.Append(c);
                            }
                        }
                    }
                }
                catch (Exception ex) { SetStatus(Loc.T("GPS: collegamento perso (", "GPS: connection lost (") + ex.Message + Loc.T("); riprovo…", "); retrying…")); }
                finally { try { sp?.Dispose(); } catch { } }
                for (var i = 0; i < 50 && !token.IsCancellationRequested; i++) Thread.Sleep(100);
            }
        }

        // ------------------------------------------------------------------ NMEA
        private void Feed(string line)
        {
            if (!TryParse(line, out var kind, out var lat, out var lon, out var alt, out var speedKmh, out var course)) return;
            GpsFix fix;
            lock (_lock)
            {
                if (kind == 'G') _alt = alt;
                else { _speed = speedKmh; _course = course; }
                fix = new GpsFix(lat, lon, _alt, _speed, _course, DateTime.UtcNow);
            }
            Last = fix;
            SetStatus(Loc.T($"GPS: posizione {lat:0.0000}, {lon:0.0000}", $"GPS: position {lat:0.0000}, {lon:0.0000}") + (fix.SpeedKmh is double sp && sp >= 1 ? $" · {sp:0} km/h" : ""));
            FixReceived?.Invoke(fix);
        }

        /// <summary>
        /// Reads one NMEA sentence: GGA (kind 'G': position, height) or RMC (kind 'R': position, speed, course) of any talker (GP, GN, GL...).
        /// False for another sentence, a bad checksum or no fix.
        /// </summary>
        public static bool TryParse(string line, out char kind, out double lat, out double lon, out double? alt, out double? speedKmh, out double? course)
        {
            kind = ' '; lat = lon = 0; alt = speedKmh = course = null;
            if (string.IsNullOrEmpty(line) || line[0] != '$') return false;
            var star = line.IndexOf('*');
            var body = star > 0 ? line.Substring(1, star - 1) : line.Substring(1);
            if (star > 0 && line.Length >= star + 3)
            {
                var x = 0; foreach (var ch in body) x ^= ch;
                if (!int.TryParse(line.AsSpan(star + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var given) || given != x) return false;
            }
            var f = body.Split(',');
            if (f.Length < 7 || f[0].Length < 5) return false;
            var type = f[0].Substring(f[0].Length - 3);
            var inv = CultureInfo.InvariantCulture;
            if (type == "GGA")
            {
                if (f.Length < 10 || !int.TryParse(f[6], out var q) || q <= 0) return false;
                if (!Coord(f[2], f[3], out lat) || !Coord(f[4], f[5], out lon)) return false;
                if (double.TryParse(f[9], NumberStyles.Float, inv, out var a)) alt = a;
                kind = 'G'; return true;
            }
            if (type == "RMC")
            {
                if (f.Length < 9 || f[2] != "A") return false;
                if (!Coord(f[3], f[4], out lat) || !Coord(f[5], f[6], out lon)) return false;
                if (double.TryParse(f[7], NumberStyles.Float, inv, out var kn)) speedKmh = kn * 1.852;
                if (double.TryParse(f[8], NumberStyles.Float, inv, out var c)) course = c;
                kind = 'R'; return true;
            }
            return false;
        }

        // ddmm.mmmm (latitude) or dddmm.mmmm (longitude) plus the hemisphere
        private static bool Coord(string v, string hemi, out double deg)
        {
            deg = 0;
            if (v.Length < 4 || hemi.Length != 1 || !double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var raw)) return false;
            var d = Math.Floor(raw / 100); var m = raw - d * 100;
            if (m >= 60) return false;
            deg = d + m / 60;
            if (hemi == "S" || hemi == "W") deg = -deg; else if (hemi != "N" && hemi != "E") return false;
            return true;
        }
    }
}
