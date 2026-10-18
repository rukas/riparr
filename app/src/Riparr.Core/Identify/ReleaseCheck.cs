using System.Text.Json;
using Riparr.Core.Abstractions;
using Riparr.Core.Contribution;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Core.Identify;

/// <summary>One thing the AI found wrong (or doubtful) in a release's details.</summary>
/// <param name="Field">Which field: title, year, type, tmdb_id, release_date, upc, asin, release_title, release_slug, cover,
/// disc_name, disc_slug or disc_format; or <see cref="EpisodeNumberingCheck.Field"/> (worked out by Riparr, never by the model).</param>
/// <param name="Disc">For a disc field, the disc's number in the release; null for a release field.</param>
/// <param name="Suggestion">The value it proposes, when it has one (applied with one click).</param>
/// <param name="Severity">"error" (TheDiscDB will reject or misfile it) or "warning" (against convention, or doubtful).</param>
public sealed record ReleaseCheckFinding(string Field, int? Disc, string Problem, string? Suggestion, string Severity);

/// <summary>Outcome of a release details check.</summary>
public sealed record ReleaseCheckResult(
    bool Ok, string? Error, IReadOnlyList<ReleaseCheckFinding> Findings, string Summary, string Model, DateTimeOffset At)
{
    public static ReleaseCheckResult Fail(string error, string model = "") =>
        new(false, error, [], "", model, DateTimeOffset.UtcNow);
}

/// <summary>Checks a release's details against TheDiscDB's rules (an AI provider, text only).</summary>
public interface IReleaseDetailsChecker
{
    bool Enabled { get; }

    Task<ReleaseCheckResult> CheckAsync(Release release, CancellationToken ct = default);
}

/// <summary>What TMDB says about a release, given to the model so it checks the id against facts rather than
/// recalling (or inventing) one.</summary>
/// <param name="Current">The release's own TMDB id looked up: the hit, or null when TMDB has no such id.</param>
/// <param name="CurrentLookedUp">False when the release has no id or TMDB couldn't be asked.</param>
/// <param name="Candidates">TMDB's search results for the release's title, most relevant first.</param>
public sealed record ReleaseTmdbFacts(TmdbHit? Current, bool CurrentLookedUp, IReadOnlyList<TmdbHit> Candidates);

/// <summary>What a release details check sends: the release fields, each disc as it will be submitted, and the
/// facts Riparr can work out itself (UPC check digit, slug conventions, the video size each disc holds), so the
/// model judges what needs judgement rather than re-deriving arithmetic.</summary>
public static class ReleaseCheckInput
{
    public static readonly string[] Fields =
        ["title", "year", "type", "tmdb_id", "release_date", "upc", "asin", "release_title", "release_slug", "cover", "disc_name", "disc_slug", "disc_format"];

    public static string Build(Release release, ReleaseTmdbFacts? tmdb = null)
    {
        var discs = release.Discs.OrderBy(d => d.DiscNumber).Select(d =>
        {
            var plan = ContributionPlanBuilder.BuildFromRelease(release, d, "https://thediscdb.com");
            var video = d.DiscInfo.Titles.SelectMany(t => t.Tracks).FirstOrDefault(t => t.Type == TrackType.Video);
            var kept = d.Titles.Where(t => t.Included).ToList();
            var episodes = kept.Where(t => t.Type == "Episode" && t.Season is not null && t.Episode is not null)
                .Select(t => $"S{t.Season:00}E{t.Episode:00}").ToList();
            return new
            {
                disc = d.DiscNumber,
                volume_label = d.DiscInfo.Name is { Length: > 0 } label ? label : null,
                name = d.DiscName,
                slug_typed = string.IsNullOrWhiteSpace(d.Slug) ? null : d.Slug,
                slug_submitted = plan.DiscSlug,
                slug_is_conventional = ContributionPlanBuilder.IsConventionDiscSlug(d.Slug),
                format = d.Format,
                video_size = video?.VideoSize is { Length: > 0 } size ? size : null,
                suggested = DiscNaming.Suggest(release, d) is { } s ? new { name = s.Name, slug = s.Slug } : null,
                titles_kept = kept.Count,
                episodes = episodes.Count > 0 ? $"{episodes.First()}–{episodes.Last()} ({episodes.Count})" : null,
                main_features = kept.Where(t => t.Type == "MainMovie").Select(t => t.DiscDbName).ToList(),
            };
        }).ToList();

        var firstDisc = release.Discs.OrderBy(d => d.DiscNumber).FirstOrDefault();
        var payload = new
        {
            release = new
            {
                title = release.MediaTitle,
                year = release.Year,
                type = release.IsSeries ? "TV series" : "Movie",
                tmdb_id = release.TmdbId,
                tmdb_id_is = tmdb is { CurrentLookedUp: true }
                    ? tmdb.Current is { } hit ? $"{hit.Title} ({hit.Year?.ToString() ?? "no year"})" : "not found on TMDB"
                    : null,
                tmdb_search = tmdb is { Candidates.Count: > 0 }
                    ? tmdb.Candidates.Select(h => new { id = h.Id, title = h.Title, year = h.Year }).ToList()
                    : null,
                release_date = release.ReleaseDate,
                upc = release.Upc,
                upc_check_digit_valid = Upc.IsValid(release.Upc),
                asin = LabelRelease.IsSyntheticAsin(release.Asin) ? null : release.Asin,
                release_title_typed = LabelRelease.IsSyntheticTitle(release.ReleaseTitle) || string.IsNullOrWhiteSpace(release.ReleaseTitle) ? null : release.ReleaseTitle,
                release_title_submitted = firstDisc is null ? null : ContributionPlanBuilder.BuildFromRelease(release, firstDisc, "https://thediscdb.com").ReleaseTitle,
                release_slug_typed = string.IsNullOrWhiteSpace(release.ReleaseSlug) ? null : release.ReleaseSlug,
                release_slug_submitted = firstDisc is null ? null : ContributionPlanBuilder.BuildFromRelease(release, firstDisc, "https://thediscdb.com").ReleaseSlug,
                release_slug_is_conventional = ContributionPlanBuilder.IsConventionReleaseSlug(release.ReleaseSlug),
                cover = string.IsNullOrWhiteSpace(release.CoverUrl) ? "missing" : "set",
                // Locale and region come from Settings, which this check doesn't see: leave them to the submit gate.
                missing_for_submit = ContributionRequirements.Missing(release, ContributionDefaults.None)
                    .Where(m => m is not ("Locale" or "Region code")).ToList(),
                box_set = release.IsBoxset,
            },
            discs,
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
    }
}

/// <summary>UPC-A (12 digits) / EAN-13 (13 digits) check-digit validation.</summary>
public static class Upc
{
    public static bool? IsValid(string? upc)
    {
        if (string.IsNullOrWhiteSpace(upc)) return null;
        var digits = upc.Trim();
        if (digits.Length is not (12 or 13) || !digits.All(char.IsAsciiDigit)) return false;
        // Weights alternate 3,1 from the digit left of the check digit, for both lengths.
        var sum = 0;
        var weight = 3;
        for (var i = digits.Length - 2; i >= 0; i--)
        {
            sum += (digits[i] - '0') * weight;
            weight = weight == 3 ? 1 : 3;
        }
        return (10 - sum % 10) % 10 == digits[^1] - '0';
    }
}
