using System;
using System.Collections.Generic;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class TleAutoRefreshTests
    {
        private static SatelliteEngine.TleEntry Entry(DateTime fetched) => new() { Name = "X", L1 = "1", L2 = "2", FetchedUtc = fetched };

        [Fact]
        public void NothingStoredMeansDownloadEverything()
            => Assert.True(SatelliteEngine.AllTlesStale(new Dictionary<int, SatelliteEngine.TleEntry>(), new[] { 25544, 33591 }, DateTime.UtcNow));

        [Fact]
        public void FreshOrbitsAreLeftAlone()
        {
            var now = DateTime.UtcNow;
            var cache = new Dictionary<int, SatelliteEngine.TleEntry> { [25544] = Entry(now.AddHours(-3)), [33591] = Entry(now.AddHours(-20)) };
            Assert.False(SatelliteEngine.AllTlesStale(cache, new[] { 25544, 33591 }, now));
        }

        [Fact]
        public void OneOrbitOlderThanADayStartsTheRefresh()
        {
            var now = DateTime.UtcNow;
            var cache = new Dictionary<int, SatelliteEngine.TleEntry> { [25544] = Entry(now.AddHours(-3)), [33591] = Entry(now.AddHours(-30)) };
            Assert.True(SatelliteEngine.AllTlesStale(cache, new[] { 25544, 33591 }, now));
        }

        [Fact]
        public void AnObjectThatWasNeverFetchedDoesNotKeepRetrying()
        {
            var now = DateTime.UtcNow;
            var cache = new Dictionary<int, SatelliteEngine.TleEntry> { [25544] = Entry(now.AddHours(-1)) };
            Assert.False(SatelliteEngine.AllTlesStale(cache, new[] { 25544, 99999 }, now));
        }
    }
}
