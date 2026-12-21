using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// The right time even when the PC clock is wrong: FT8, FT4 and the other timed modes decode nothing with a clock a few seconds off.
    /// The error is measured against a time server (SNTP) and only used by the decoders; the PC clock is not touched.
    /// Until a measurement succeeds the offset is zero.
    /// </summary>
    public static class ClockSync
    {
        private static long _offsetTicks;
        private static long _measuredAt;

        public static TimeSpan Offset => new(Interlocked.Read(ref _offsetTicks));
        public static DateTime UtcNow => DateTime.UtcNow + Offset;

        /// <summary>Measures the offset, at most once every ten minutes. Without Internet it stays as it was.</summary>
        public static async Task RefreshAsync()
        {
            var last = Interlocked.Read(ref _measuredAt);
            if (last != 0 && Environment.TickCount64 - last < 600_000) return;
            foreach (var server in new[] { "time.windows.com", "pool.ntp.org" })
            {
                try
                {
                    var offset = await QueryAsync(server).ConfigureAwait(false);
                    if (offset == null) continue;
                    // under a few tenths of a second the decoders do not care, and the network delay is of that order
                    var useful = Math.Abs(offset.Value.TotalSeconds) > 0.5 ? offset.Value : TimeSpan.Zero;
                    Interlocked.Exchange(ref _offsetTicks, useful.Ticks);
                    Interlocked.Exchange(ref _measuredAt, Math.Max(1, Environment.TickCount64));
                    AppLog.Write("Digitale", $"orologio del PC: scarto {offset.Value.TotalSeconds:+0.00;-0.00} s rispetto a {server}");
                    return;
                }
                catch { /* try the next server */ }
            }
        }

        private static async Task<TimeSpan?> QueryAsync(string server)
        {
            var packet = new byte[48];
            packet[0] = 0x23;   // version 4, client
            using var udp = new UdpClient();
            udp.Connect(server, 123);
            using var timeout = new CancellationTokenSource(3000);
            var sent = DateTime.UtcNow;
            var watch = Stopwatch.StartNew();
            await udp.SendAsync(packet, timeout.Token).ConfigureAwait(false);
            var reply = (await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false)).Buffer;
            var received = sent + watch.Elapsed;
            if (reply.Length < 48 || reply[1] == 0) return null;   // stratum 0: the server refuses to answer
            var t2 = Stamp(reply.AsSpan(32));
            var t3 = Stamp(reply.AsSpan(40));
            return TimeSpan.FromTicks(((t2 - sent).Ticks + (t3 - received).Ticks) / 2);
        }

        private static DateTime Stamp(ReadOnlySpan<byte> b)
        {
            var seconds = BinaryPrimitives.ReadUInt32BigEndian(b);
            var fraction = BinaryPrimitives.ReadUInt32BigEndian(b[4..]);
            var epoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            if (seconds < 0x80000000u) epoch = epoch.AddSeconds(4294967296.0);   // the 32-bit count wraps in 2036
            return epoch.AddSeconds(seconds + fraction / 4294967296.0);
        }
    }
}
