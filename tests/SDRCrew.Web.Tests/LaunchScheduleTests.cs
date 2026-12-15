using System;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class LaunchScheduleTests
    {
        [Fact]
        public void Launch_library_list_is_parsed()
        {
            var json = "{\"count\":2,\"results\":[{\"name\":\"Falcon 9 Block 5 | OneWeb 21\",\"net\":\"2026-12-07T15:50:00Z\",\"status\":{\"name\":\"Go for Launch\"},\"lsp_name\":\"SpaceX\",\"mission\":\"OneWeb 21\",\"mission_type\":\"Communications\",\"pad\":\"Space Launch Complex 4E\",\"location\":\"Vandenberg SFB, CA, USA\"},{\"name\":\"\",\"net\":\"2026-12-08T00:00:00Z\"},{\"name\":\"No time\",\"net\":null}]}";
            var l = LaunchSchedule.Parse(json);
            var one = Assert.Single(l);
            Assert.Equal(new DateTime(2026, 12, 7, 15, 50, 0, DateTimeKind.Utc), one.NetUtc);
            Assert.Equal("SpaceX", one.Provider); Assert.Equal("Go for Launch", one.Status); Assert.Equal("Vandenberg SFB, CA, USA", one.Location);
            Assert.Empty(LaunchSchedule.Parse("{}"));
        }
    }
}
