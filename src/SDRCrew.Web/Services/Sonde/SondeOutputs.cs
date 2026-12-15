using System;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Sonde
{
    /// <summary>
    /// What the followed sonde is sent to besides the screen: an antenna rotator (hamlib rotctld, "P az el") and a "pseudo GPS" NMEA feed over UDP
    /// ($GPGGA + $GPRMC with the sonde's position) for chase and mapping programs. Both are off by default (settings).
    /// </summary>
    public sealed class SondeOutputs : IDisposable
    {
        private readonly SondeSettingsStore _store;
        private DateTime _lastRotator = DateTime.MinValue, _lastNmea = DateTime.MinValue;
        private TcpClient? _rot;
        private UdpClient? _udp;
        private int _rotBusy;

        public string RotatorStatus { get; private set; } = "";
        public event Action? StatusChanged;

        public SondeOutputs(SondeSettingsStore store) { _store = store; }

        /// <summary>Called with the packets of the sonde being followed (the selected one). <paramref name="home"/> is the receiver's position.</summary>
        public void Publish(SondeFrame f, (double Lat, double Lon, double Alt)? home)
        {
            if (!f.HasPosition) return;
            var s = _store.Load();
            var now = DateTime.UtcNow;
            if (s.NmeaEnabled && (now - _lastNmea).TotalSeconds >= 1) { _lastNmea = now; SendNmea(f, s); }
            if (s.RotatorEnabled && home is { } h && (now - _lastRotator).TotalSeconds >= 1)
            {
                _lastRotator = now;
                var r = SondeFinder.Compute(h.Lat, h.Lon, h.Alt, f.Latitude!.Value, f.Longitude!.Value, f.AltitudeM ?? 0);
                if (r.ElevationDeg < 0) { SetStatus(Loc.T("sotto l'orizzonte", "below the horizon")); return; }
                _ = SendRotatorAsync(s.RotatorHost, s.RotatorPort, r.BearingDeg, r.ElevationDeg);
            }
        }

        private void SetStatus(string text) { if (RotatorStatus != text) { RotatorStatus = text; StatusChanged?.Invoke(); } }

        private async Task SendRotatorAsync(string host, int port, double az, double el)
        {
            if (Interlocked.Exchange(ref _rotBusy, 1) == 1) return;
            try
            {
                if (_rot is not { Connected: true })
                {
                    _rot?.Dispose(); _rot = new TcpClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    await _rot.ConnectAsync(host, port, cts.Token);
                }
                var stream = _rot.GetStream();
                var cmd = Encoding.ASCII.GetBytes($"P {az.ToString("0.0", CultureInfo.InvariantCulture)} {el.ToString("0.0", CultureInfo.InvariantCulture)}\n");
                await stream.WriteAsync(cmd);
                var buf = new byte[256];
                using var rd = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                _ = await stream.ReadAsync(buf, rd.Token);                       // "RPRT 0"
                SetStatus($"Az {az:0}° El {el:0}°");
            }
            catch (Exception ex) { try { _rot?.Dispose(); } catch { } _rot = null; SetStatus(Loc.T("rotore: ", "rotator: ") + ex.Message); }
            finally { Interlocked.Exchange(ref _rotBusy, 0); }
        }

        private static string Checksum(string body) { var x = 0; foreach (var c in body) x ^= c; return x.ToString("X2", CultureInfo.InvariantCulture); }

        public static string[] NmeaSentences(SondeFrame f)
        {
            var inv = CultureInfo.InvariantCulture;
            var t = f.TimeUtc;
            var lat = Math.Abs(f.Latitude!.Value); var lon = Math.Abs(f.Longitude!.Value);
            var latS = ((int)lat).ToString("00", inv) + ((lat - (int)lat) * 60).ToString("00.0000", inv);
            var lonS = ((int)lon).ToString("000", inv) + ((lon - (int)lon) * 60).ToString("00.0000", inv);
            var ns = f.Latitude >= 0 ? "N" : "S"; var ew = f.Longitude >= 0 ? "E" : "W";
            var time = t.ToString("HHmmss", inv) + ".00";
            var gga = $"GPGGA,{time},{latS},{ns},{lonS},{ew},1,{(f.Sats ?? 8):00},1.0,{(f.AltitudeM ?? 0).ToString("0.0", inv)},M,0.0,M,,";
            var knots = (f.VelH ?? 0) * 1.943844;
            var rmc = $"GPRMC,{time},A,{latS},{ns},{lonS},{ew},{knots.ToString("0.0", inv)},{(f.Heading ?? 0).ToString("0.0", inv)},{t.ToString("ddMMyy", inv)},,,A";
            return new[] { $"${gga}*{Checksum(gga)}\r\n", $"${rmc}*{Checksum(rmc)}\r\n" };
        }

        private void SendNmea(SondeFrame f, SondeSettings s)
        {
            try
            {
                _udp ??= new UdpClient();
                foreach (var line in NmeaSentences(f))
                {
                    var b = Encoding.ASCII.GetBytes(line);
                    _udp.Send(b, b.Length, s.NmeaHost, s.NmeaPort);
                }
            }
            catch { }
        }

        public void Dispose() { try { _rot?.Dispose(); } catch { } try { _udp?.Dispose(); } catch { } }
    }
}
