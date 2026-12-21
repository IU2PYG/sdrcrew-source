using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SatStationExtrasTests
    {
        [Fact]
        public void AdifRecordArrivesByUdp()
        {
            using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Client.ReceiveTimeout = 3000;
            var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
            var o = new SatObservation(new DateTime(2026, 12, 20, 10, 30, 5, DateTimeKind.Utc), new DateTime(2026, 12, 20, 10, 41, 0, DateTimeKind.Utc), "ISS (ZARYA)", 25544, 145.8, "sstv", 42, 0, "JN45QK", "");
            SatObservationLog.SendAdif(o, "127.0.0.1", port);
            var ep = new IPEndPoint(IPAddress.Any, 0);
            var text = Encoding.UTF8.GetString(listener.Receive(ref ep));
            Assert.Contains("<SAT_NAME:11>ISS (ZARYA)", text);
            Assert.Contains("<QSO_DATE:8>20261220", text);
            Assert.Contains("<PROP_MODE:3>SAT", text);
            Assert.EndsWith("<EOR>\n", text);
            Assert.DoesNotContain("<EOH>", text);            // a record only: the header belongs to files
        }

        [Fact]
        public void AdifFileStillHasHeaderAndRecord()
        {
            var o = new SatObservation(DateTime.UtcNow, DateTime.UtcNow, "NO-84", 40908, 437.5, "afsk", 20, 3, "", "");
            var adif = SatObservationLog.ToAdif(new[] { o });
            Assert.Contains("<EOH>", adif);
            Assert.Contains("<EOR>", adif);
        }

        [Theory]
        [InlineData(0L, 0)]
        [InlineData(1000L, 1000)]
        [InlineData(int.MaxValue + 10L, int.MinValue + 9)]       // 2^31 + 9 as unsigned bits
        [InlineData(uint.MaxValue, -1)]
        [InlineData(uint.MaxValue + 1L, -1)]                     // longer than 4 GiB: the field stays at its maximum
        [InlineData(6_000_000_000L, -1)]
        public void RiffSizeFieldStaysAtMaximumPast4Gib(long size, int expected) => Assert.Equal(expected, IqRecorder.Size32(size));
    }
}
