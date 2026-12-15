using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Sources
{
    /// <summary>
    /// An rtl_tcp server somewhere on the network (a Raspberry Pi next to the antenna, another PC) offered to the modules like a local dongle:
    /// a local port that relays every client, byte for byte in both directions, to the remote one (the rtl_tcp protocol is the same).
    /// The remote server keeps its own rate, gain and frequency commands; the dongle's level meter is not available through it.
    /// </summary>
    internal sealed class RemoteRtlServer : IRtlServer
    {
        private readonly string _host; private readonly int _port; private readonly string _label;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _lifetime = new();
        private Task _acceptLoop = Task.CompletedTask;
        private volatile bool _disposed;
        private volatile bool _failed;
        public int Port { get; }
        public bool IsAlive => !_disposed && !_failed;
        public HubReading? Reading => null;
        public string? LastError { get; private set; }

        private RemoteRtlServer(string host, int port, string label)
        {
            _host = host; _port = port; _label = label;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(4);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        /// <summary>Checks that the remote server answers (a connection and the 12-byte "RTL0" header) before offering it.</summary>
        public static async Task<RemoteRtlServer> OpenAsync(string host, int port, string label)
        {
            using (var probe = new TcpClient())
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    await probe.ConnectAsync(host, port, cts.Token);
                    var header = new byte[12]; var got = 0;
                    var stream = probe.GetStream();
                    while (got < 12) { var n = await stream.ReadAsync(header.AsMemory(got, 12 - got), cts.Token); if (n == 0) break; got += n; }
                    if (got < 4 || header[0] != 'R' || header[1] != 'T' || header[2] != 'L' || header[3] != '0')
                        throw new InvalidOperationException(Loc.T("il server non risponde come rtl_tcp (manca l'intestazione RTL0)", "the server does not answer like rtl_tcp (the RTL0 header is missing)"));
                }
                catch (OperationCanceledException) { throw new InvalidOperationException(Loc.T($"{host}:{port} non risponde (6 s). Controlla l'indirizzo, la porta, che rtl_tcp sia acceso e il firewall.", $"{host}:{port} does not answer (6 s). Check the address, the port, that rtl_tcp is running and the firewall.")); }
                catch (SocketException ex) { throw new InvalidOperationException(Loc.T($"{host}:{port} non raggiungibile: {ex.Message}", $"{host}:{port} not reachable: {ex.Message}")); }
            }
            var s = new RemoteRtlServer(host, port, label);
            s._acceptLoop = Task.Run(s.AcceptLoopAsync);
            AppLog.Write("Rete", $"{label}: rtl_tcp {host}:{port} raggiunto, relay locale su 127.0.0.1:{s.Port}");
            return s;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_lifetime.IsCancellationRequested)
            {
                TcpClient local;
                try { local = await _listener.AcceptTcpClientAsync(); }
                catch { break; }
                _ = Task.Run(() => RelayAsync(local));
            }
        }

        private async Task RelayAsync(TcpClient local)
        {
            using var remote = new TcpClient();
            try
            {
                local.NoDelay = true;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                await remote.ConnectAsync(_host, _port, cts.Token);
                remote.NoDelay = true; remote.ReceiveBufferSize = 1 << 20;
                var a = local.GetStream(); var b = remote.GetStream();
                var down = Pump(b, a);                                       // remote -> module: the IQ
                var up = Pump(a, b);                                         // module -> remote: the 5-byte commands
                await Task.WhenAny(down, up);
            }
            catch (Exception ex) { LastError = ex.Message; AppLog.Write("Rete", $"{_label}: {ex.Message}"); }
            finally { try { local.Dispose(); } catch { } try { remote.Dispose(); } catch { } }
        }

        private static async Task Pump(NetworkStream from, NetworkStream to)
        {
            var buf = new byte[1 << 16];
            try
            {
                while (true)
                {
                    var n = await from.ReadAsync(buf);
                    if (n == 0) break;
                    await to.WriteAsync(buf.AsMemory(0, n));
                }
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true; _lifetime.Cancel();
            try { _listener.Stop(); } catch { }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }
}
