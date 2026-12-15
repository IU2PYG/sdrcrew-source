using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Client-side helpers for talking to RtlTcpHub's always-open dongle server (standard rtl_tcp
    // protocol: 12-byte "RTL0" header from the server, then 5-byte big-endian commands to it).
    internal static class RtlTcp
    {
        public const byte CmdCenterFreq = 0x01;
        public const byte CmdSampleRate = 0x02;
        public const byte CmdGainMode = 0x03;
        public const byte CmdGain = 0x04;
        public const byte CmdFreqCorrection = 0x05;
        public const byte CmdAgcMode = 0x08;
        public const byte CmdDirectSampling = 0x09;
        public const byte CmdOffsetTuning = 0x0A;

        // Connects to the hub's server for this dongle (opening the dongle first if it isn't
        // already) and consumes the 12-byte header, so the caller starts with commands.
        public static async Task<TcpClient> ConnectAsync(int deviceIndex, CancellationToken token = default)
        {
            var port = await RtlTcpHub.Instance.EnsureAsync(deviceIndex);
            var client = new TcpClient();
            for (var attempt = 1; ; attempt++)
            {
                try { await client.ConnectAsync(IPAddress.Loopback, port); break; }
                catch (SocketException)
                {
                    if (!RtlTcpHub.Instance.IsAlive(deviceIndex) || attempt > 30)
                    {
                        client.Dispose();
                        throw new InvalidOperationException(Loc.T("Impossibile connettersi a rtl_tcp: dongle non disponibile o driver non WinUSB (vedi Zadig).", "Cannot connect to rtl_tcp: dongle not available or driver is not WinUSB (see Zadig)."));
                    }
                    await Task.Delay(100, token);
                }
            }
            client.NoDelay = true;
            var header = new byte[12];
            await ReadExactAsync(client.GetStream(), header, token);
            return client;
        }

        public static void Send(NetworkStream stream, byte cmd, long param)
        {
            var buf = new byte[5];
            buf[0] = cmd;
            var p = (uint)param;
            buf[1] = (byte)(p >> 24);
            buf[2] = (byte)(p >> 16);
            buf[3] = (byte)(p >> 8);
            buf[4] = (byte)p;
            stream.Write(buf, 0, buf.Length);
        }

        public static Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token) =>
            ReadExactAsync(stream, buffer, buffer.Length, token);

        public static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken token)
        {
            var offset = 0;
            while (offset < count)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), token);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
        }
    }
}
