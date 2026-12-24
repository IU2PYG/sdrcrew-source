using System;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class EibiUpdaterTests
    {
        private static readonly DateTime Nov = new(2026, 11, 12, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Dec = new(2026, 12, 20, 13, 21, 14, DateTimeKind.Utc);

        [Fact]
        public void ACorrectionWithinTheSeasonIsNewer()
        {
            Assert.True(EibiUpdater.IsNewer(Dec, Nov));
            Assert.False(EibiUpdater.IsNewer(Dec, Dec));
            Assert.False(EibiUpdater.IsNewer(Nov, Dec));
            Assert.False(EibiUpdater.IsNewer(null, Nov));
        }

        [Fact]
        public void TheMoreRecentCopyIsRead()
        {
            Assert.True(EibiUpdater.PreferUser("b26", Dec, "b26", Nov));
            Assert.False(EibiUpdater.PreferUser("b26", Nov, "b26", Dec));   // an old download must not hide a newer installer
            Assert.True(EibiUpdater.PreferUser("a27", Nov, "b26", Dec));
            Assert.False(EibiUpdater.PreferUser("a26", Dec, "b26", Nov));
            Assert.False(EibiUpdater.PreferUser(null, Dec, "b26", Nov));
        }

        [Fact]
        public void ARefusedCorrectionDoesNotSilenceTheNextOne()
        {
            var first = new EibiUpdater.Offer("b26", Dec, false);
            var second = new EibiUpdater.Offer("b26", Dec.AddDays(10), false);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal("a27", new EibiUpdater.Offer("a27", null, true).Id);
        }
    }
}
