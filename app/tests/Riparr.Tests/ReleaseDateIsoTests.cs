using Riparr.Infrastructure.DiscDb;

namespace Riparr.Tests;

// Covers DiscDbContributionClient.ReleaseDateIso: the createContribution releaseDate is a non-null
// server DateTime!, so this must always produce a value, must carry the user's actual date when set
// (the reported "always 1/1/YEAR" bug), and must not shift the calendar day across time zones.
public class ReleaseDateIsoTests
{
    [Theory]
    [InlineData("2020-03-24", "2020-03-24T00:00:00Z")]                 // date-only (the date picker's value)
    [InlineData("2020-03-24T00:00:00-07:00", "2020-03-24T00:00:00Z")]  // DiscDB's full ISO, wall-clock date kept
    [InlineData("2020-03-24T00:00:00+10:00", "2020-03-24T00:00:00Z")]  // +offset must NOT roll back to the 23rd
    public void UsesTheActualDateWithoutTimeZoneDayShift(string input, string expected) =>
        Assert.Equal(expected, DiscDbContributionClient.ReleaseDateIso(input, 1999));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a date")]
    public void FallsBackToJanuaryFirstOfYearWhenDateIsMissing(string? input) =>
        Assert.Equal("2016-01-01T00:00:00Z", DiscDbContributionClient.ReleaseDateIso(input, 2016));

    [Fact]
    public void FallsBackToUnixEpochWhenNeitherDateNorYearIsKnown() =>
        Assert.Equal("1970-01-01T00:00:00Z", DiscDbContributionClient.ReleaseDateIso(null, null));
}
