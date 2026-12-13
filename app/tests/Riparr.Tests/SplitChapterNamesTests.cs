using System.Net;
using System.Text.Json;
using Riparr.Core.Configuration;
using Riparr.Core.Contribution;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Core.Splitting;
using Riparr.Infrastructure.DiscDb;

namespace Riparr.Tests;

// A title split into episodes is submitted with every chapter named, so the next person ripping the
// disc can see where each episode starts (TheDiscDB has no split field of its own).
public class SplitChapterNamesTests
{
    // Three ~22-minute episodes over 9 chapters, starting at chapters 1, 4 and 7.
    private static readonly double[] Starts = [0, 400, 900, 1320, 1700, 2200, 2640, 3000, 3500];
    private const double Duration = 3960;

    private static ReleaseTitle SplitTitle(int chapters = 9, List<double>? chapterStarts = null)
    {
        var title = new ReleaseTitle
        {
            Index = 2, Chapters = chapters, Season = 1, Episode = 5, Type = "Episode",
            RipStatus = RipJobStatus.Completed, Included = true, ChapterStarts = chapterStarts,
        };
        title.Parts = TitleSplit.CreateParts(title, EpisodeSplitPlanner.FromStarts([1, 4, 7], Starts, Duration)!);
        title.Parts[0].Name = "Pikachu's Goodbye";
        title.Parts[1].Name = "The Battle of the Badge";
        title.Parts[2].Name = "It's Mr. Mime Time";
        TitleSplit.SyncTitle(title);
        return title;
    }

    [Fact]
    public void Every_chapter_is_named_and_each_episode_start_carries_the_bare_name()
    {
        var names = TitleSplit.ChapterNames(SplitTitle())!;

        Assert.Equal(
        [
            "S01E05 Pikachu's Goodbye", "S01E05 Pikachu's Goodbye (continued)", "S01E05 Pikachu's Goodbye (continued)",
            "S01E06 The Battle of the Badge", "S01E06 The Battle of the Badge (continued)", "S01E06 The Battle of the Badge (continued)",
            "S01E07 It's Mr. Mime Time", "S01E07 It's Mr. Mime Time (continued)", "S01E07 It's Mr. Mime Time (continued)",
        ], names);
    }

    [Fact]
    public void Chapters_the_split_dropped_are_placed_by_time()
    {
        // The disc counts 11 chapters: a near-duplicate mark just after chapter 2 and a zero-length one at
        // the very end, both of which the split's cleaned list left out.
        List<double> raw = [0, 400, 400.3, 900, 1320, 1700, 2200, 2640, 3000, 3500, Duration];
        var names = TitleSplit.ChapterNames(SplitTitle(chapters: 11, chapterStarts: raw))!;

        Assert.Equal(11, names.Count);
        Assert.Equal("S01E06 The Battle of the Badge", names[4]); // 1320 s, chapter 5 on the disc
        Assert.Equal("S01E07 It's Mr. Mime Time", names[7]);
        Assert.Equal("S01E07 It's Mr. Mime Time (continued)", names[10]);
    }

    [Fact]
    public void Short_chapters_after_the_last_episode_run_on_from_it_when_the_segment_map_shows_them()
    {
        // Like Pokémon Season 7 disc 1: the disc counts two tiny chapters after the last episode that the
        // ripped file doesn't (so there are no starts to place by), and the segment map shows them apart.
        var title = SplitTitle(chapters: 11, chapterStarts: [.. Starts]);
        title.SegmentMap = "1-3,4-6,7-9,10,11";

        var names = TitleSplit.ChapterNames(title)!;

        Assert.Equal(11, names.Count);
        Assert.Equal("S01E06 The Battle of the Badge", names[3]);
        Assert.Equal("S01E07 It's Mr. Mime Time", names[6]);
        Assert.Equal("S01E07 It's Mr. Mime Time (continued)", names[9]);
        Assert.Equal("S01E07 It's Mr. Mime Time (continued)", names[10]);
    }

    [Theory]
    [InlineData("")]                   // no map: the extra chapters could be anywhere
    [InlineData("1-11")]               // one segment: nothing shows an episode starts where the split says
    [InlineData("1-3,4-7,8-9,10,11")]  // the third episode doesn't start a segment
    [InlineData("1-3,4-6,7-10,11")]    // the last episode runs into the extra chapters
    [InlineData("1-3,4-6,7-9,10")]     // the map doesn't count every chapter
    public void Extra_chapters_get_no_names_unless_the_segment_map_puts_them_after_the_last_episode(string segmentMap)
    {
        var title = SplitTitle(chapters: 11);
        title.SegmentMap = segmentMap;

        Assert.Null(TitleSplit.ChapterNames(title));
    }

    [Fact]
    public void Unnamed_episodes_still_mark_their_start()
    {
        var title = SplitTitle();
        title.Parts[1].Name = null;
        title.Parts[2].Season = null;
        title.Parts[2].Episode = null;
        title.Parts[2].Name = null;

        var names = TitleSplit.ChapterNames(title)!;

        Assert.Equal("S01E06", names[3]);
        Assert.Equal("Episode 3", names[6]);
    }

    [Fact]
    public void No_names_when_the_chapters_cannot_be_lined_up_or_the_title_is_whole()
    {
        Assert.Null(TitleSplit.ChapterNames(SplitTitle(chapters: 12))); // parts end at 9, no starts to place by
        Assert.Null(TitleSplit.ChapterNames(new ReleaseTitle { Chapters = 9 }));
    }

    [Fact]
    public void Only_split_titles_carry_chapter_names_into_the_plan()
    {
        var whole = new ReleaseTitle { Index = 0, Chapters = 6, Type = "Extra", DiscDbName = "Trailer" };
        var disc = new ReleaseDisc { DiscNumber = 1, Format = "DVD", Titles = [whole, SplitTitle()] };
        var release = new Release { MediaTitle = "Pokémon", MediaType = "Series", Discs = [disc] };

        var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, "https://thediscdb.com");

        Assert.Null(plan.Items[0].ChapterNames);
        Assert.Equal(9, plan.Items[1].ChapterNames!.Count);
    }

    [Fact]
    public async Task Submit_names_the_chapters_of_a_split_title_by_index()
    {
        var handler = new FakeDiscDb(serverChapterCount: 9);
        var plan = Plan(TitleSplit.ChapterNames(SplitTitle()));

        var result = await Client(handler).SubmitContributionAsync(plan, "raw log", "C1", "D1");

        Assert.True(result.Success, result.Error);
        Assert.Equal(9, handler.Chapters.Count);
        Assert.All(handler.Chapters, c => Assert.Equal("ITEM1", c.ItemId));
        Assert.Equal(Enumerable.Range(1, 9), handler.Chapters.Select(c => c.Index));
        Assert.Equal("S01E06 The Battle of the Badge", handler.Chapters[3].Name);
    }

    [Fact]
    public async Task Submit_sends_no_chapter_names_when_the_server_counts_chapters_differently()
    {
        var handler = new FakeDiscDb(serverChapterCount: 10);

        var result = await Client(handler).SubmitContributionAsync(Plan(TitleSplit.ChapterNames(SplitTitle())), "raw log", "C1", "D1");

        Assert.True(result.Success, result.Error);
        Assert.Empty(handler.Chapters);
    }

    private static ContributionPlan Plan(IReadOnlyList<string>? chapterNames) => new(
        "https://thediscdb.com/contribute", "Pokémon", 1997, null, null, null, null, null, null, null, null,
        "Disc 1", "DVD", "dvd", "HASH", [new ContributionItem(2, "A / B / C", "Episode", "", "1:06:00", "2.0 GB", 0, 9, 1, "1", 1, 5, chapterNames)],
        "", "12345", "TMDB", "Series");

    private static DiscDbContributionClient Client(FakeDiscDb handler) =>
        new(new HttpClient(handler), TestOptionsMonitor.Of(new RiparrOptions
        {
            Contribution = new ContributionOptions { BaseUrl = "https://discdb.test", AuthCookie = "cookie" },
        }));

    private sealed record ChapterCall(string ItemId, int Index, string Name);

    // Answers the contribution GraphQL mutations and the log upload the submit makes.
    private sealed class FakeDiscDb(int serverChapterCount) : HttpMessageHandler
    {
        public List<ChapterCall> Chapters { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/graphql/contributions"))
                return Json("{}"); // the log upload

            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var query = doc.RootElement.GetProperty("query").GetString()!;
            var input = doc.RootElement.GetProperty("variables").GetProperty("input");

            if (query.Contains("discLogs"))
                return Json("""{"data":{"discLogs":{"discLogs":{"info":{"titles":[{"index":2,"chapterCount":"""
                    + serverChapterCount
                    + ""","length":"1:06:00","displaySize":"2.0 GB","playlist":"","segmentMap":"1","segments":[{"type":"Video"}]}]}}}}}""");
            if (query.Contains("addItemToDisc"))
                return Json("""{"data":{"addItemToDisc":{"userContributionDiscItem":{"encodedId":"ITEM1"},"errors":[]}}}""");
            if (query.Contains("addChapterToItem"))
            {
                Chapters.Add(new(input.GetProperty("itemId").GetString()!, input.GetProperty("chapterIndex").GetInt32(), input.GetProperty("chapterName").GetString()!));
                return Json("""{"data":{"addChapterToItem":{"userContributionChapter":{"encodedId":"CH"},"errors":[]}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}
