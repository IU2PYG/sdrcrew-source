using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests;

public class AircraftKnowledgeTests
{
    [Fact]
    public void Known_type_airline_and_maker_have_notes()
    {
        Assert.Contains("A320", AircraftKnowledge.TypeNotes("a320") + "A320");
        Assert.NotEmpty(AircraftKnowledge.TypeNotes("A320"));
        Assert.NotEmpty(AircraftKnowledge.MakerNotes("A320"));
        Assert.Contains("Ryanair", AircraftKnowledge.AirlineNotes(null, "RYR1234"));
        Assert.Contains("Ryanair", AircraftKnowledge.AirlineNotes("RYR", null));
    }

    [Fact]
    public void Unknown_gives_empty()
    {
        Assert.Equal("", AircraftKnowledge.TypeNotes("ZZZZ"));
        Assert.Equal("", AircraftKnowledge.AirlineNotes("", "AB"));
        Assert.Equal("", AircraftKnowledge.TypeNotes(null));
    }
}
