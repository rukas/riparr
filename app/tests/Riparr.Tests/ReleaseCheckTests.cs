using System.Text.Json;
using Riparr.Core.Contribution;
using Riparr.Core.Identify;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Identify;

namespace Riparr.Tests;

public class ReleaseCheckTests
{
    private static Release Smallville() => new()
    {
        MediaTitle = "Smallville",
        Year = 2001,
        MediaType = "Series",
        TmdbId = "4604",
        ReleaseDate = "2004-11-16",
        Upc = "085393972127",
        ReleaseSlug = "2004-season-3-dvd",
        Discs =
        [
            new ReleaseDisc
            {
                DiscNumber = 1, DiscName = "SMALLVILLE SEASON 3 DISC 2", Format = "DVD", Slug = "dvd-2",
                DiscInfo = new DiscInfo
                {
                    Name = "SMALLVILLE_S3_D2",
                    Titles = [new LocalTitle { Index = 1, Tracks = [new LocalTrack { Type = TrackType.Video, VideoSize = "720x480" }] }],
                },
                Titles =
                [
                    new ReleaseTitle { Index = 1, Included = true, Type = "Episode", Season = 3, Episode = 5, DiscDbName = "Perry" },
                    new ReleaseTitle { Index = 2, Included = true, Type = "Episode", Season = 3, Episode = 8, DiscDbName = "Shattered" },
                ],
            },
        ],
    };

    [Theory]
    [InlineData("085393972127", true)]   // Smallville Season 3 (UPC-A)
    [InlineData("085393972128", false)]  // last digit mistyped
    [InlineData("032429244482", true)]
    [InlineData("4006381333931", true)]  // EAN-13
    [InlineData("12345", false)]
    [InlineData("08539397212X", false)]
    public void Upc_check_digit(string upc, bool valid) => Assert.Equal(valid, Upc.IsValid(upc));

    [Fact]
    public void A_missing_upc_is_unknown_not_invalid() => Assert.Null(Upc.IsValid(" "));

    [Fact]
    public void The_input_carries_the_release_each_disc_and_the_worked_out_facts()
    {
        using var doc = JsonDocument.Parse(ReleaseCheckInput.Build(Smallville()));
        var release = doc.RootElement.GetProperty("release");
        var disc = doc.RootElement.GetProperty("discs")[0];

        Assert.Equal("TV series", release.GetProperty("type").GetString());
        Assert.True(release.GetProperty("upc_check_digit_valid").GetBoolean());
        Assert.Equal("missing", release.GetProperty("cover").GetString());
        Assert.Equal("dvd-2", disc.GetProperty("slug_submitted").GetString());
        Assert.Equal("720x480", disc.GetProperty("video_size").GetString());
        Assert.Equal("disc-2", disc.GetProperty("suggested").GetProperty("slug").GetString());
        Assert.Equal("S03E05–S03E08 (2)", disc.GetProperty("episodes").GetString());
    }

    [Fact]
    public void Findings_keep_known_fields_and_real_discs_errors_first()
    {
        var result = ReleaseDetailsChecker.Parse("""
            {"summary":"Mostly fine.","findings":[
              {"field":"disc_slug","disc":1,"problem":"TV discs go by place.","suggestion":"disc-2","severity":"warning"},
              {"field":"cover","disc":0,"problem":"No cover image.","suggestion":"","severity":"error"},
              {"field":"disc_name","disc":7,"problem":"No such disc.","suggestion":"Disc 7","severity":"warning"},
              {"field":"made_up","disc":0,"problem":"?","suggestion":"","severity":"warning"}
            ]}
            """, Smallville())!;

        Assert.Equal(["cover", "disc_slug"], result.Findings.Select(f => f.Field));
        Assert.Null(result.Findings[0].Suggestion);
        Assert.Equal(1, result.Findings[1].Disc);
        Assert.Equal("Mostly fine.", result.Summary);
    }

    [Fact]
    public void A_label_placeholder_release_title_reads_as_untyped()
    {
        var release = Smallville();
        release.ReleaseTitle = "SMALLVILLE SEASON 3 DISC 2 (Label)";
        using var doc = JsonDocument.Parse(ReleaseCheckInput.Build(release));
        var r = doc.RootElement.GetProperty("release");

        Assert.False(r.TryGetProperty("release_title_typed", out _));
        // Untyped, so what's submitted is the format-derived suggestion.
        Assert.Equal(ContributionPlanBuilder.DefaultReleaseTitle(release), r.GetProperty("release_title_submitted").GetString());

        release.ReleaseTitle = "Season 3";
        using var typed = JsonDocument.Parse(ReleaseCheckInput.Build(release));
        Assert.Equal("Season 3", typed.RootElement.GetProperty("release").GetProperty("release_title_typed").GetString());
    }

    [Fact]
    public void The_prompt_is_embedded() => Assert.Contains("TheDiscDB's rules", ReleaseDetailsChecker.Prompt);
}
