using Riparr.Core.Evidence;

namespace Riparr.Core.Identify;

/// <summary>Everything known about one ripped title, for the AI. <see cref="ContactSheet"/> is the JPEG
/// (null when there's none - the title is then judged on metadata only). <see cref="SubtitleSheet"/> is a
/// stack of rendered subtitle lines and <see cref="Dialogue"/> text read from text subtitles or speech -
/// gathered for episode-length titles, where frames alone can't tell episodes apart.</summary>
public sealed record TitleEvidence(
    int DiscNumber,
    int TitleIndex,
    string Duration,
    int? Seconds,
    string DisplaySize,
    int Chapters,
    string? SourceFile,
    string? AuthoringLabel,
    TitleRole? Role,
    string? MenuHint,
    IReadOnlyList<string> AudioLanguages,
    byte[]? ContactSheet,
    byte[]? SubtitleSheet = null,
    string? Dialogue = null,
    int? Part = null)
{
    /// <summary>"d1t07" - how prompts and responses refer to a title; "d1t00p2" for the second episode
    /// cut out of a split title (<see cref="Part"/>).</summary>
    public string Key => KeyOf(DiscNumber, TitleIndex, Part);

    public static string KeyOf(int discNumber, int titleIndex, int? part) =>
        part is int p ? $"d{discNumber}t{titleIndex:00}p{p}" : $"d{discNumber}t{titleIndex:00}";
}

/// <summary>A release's evidence: its titles plus disc-level hints and TMDB candidates.</summary>
public sealed record ReleaseEvidence(
    string ReleaseTitle,
    int? Year,
    string? MediaType,
    IReadOnlyList<string> DiscNames,
    IReadOnlyList<TitleEvidence> Titles,
    IReadOnlyList<string> DiscHints,
    IReadOnlyList<string> TmdbCandidates,
    IReadOnlyList<string>? Episodes = null)
{
    /// <summary>Titles worth a look on their own: everything but play-alls and duplicates, whose content
    /// another title already shows.</summary>
    public IEnumerable<TitleEvidence> TitlesToLookAt =>
        Titles.Where(t => t.Role?.Kind is not (TitleRoleKind.PlayAll or TitleRoleKind.Duplicate));

    /// <summary>What a request will send: image count and bytes (shown to the user before sending).</summary>
    public (int Images, long Bytes) Payload =>
        (TitlesToLookAt.Where(t => t.ContactSheet is not null).Sum(t => t.SubtitleSheet is null ? 1 : 2),
         TitlesToLookAt.Where(t => t.ContactSheet is not null).Sum(t => (long)t.ContactSheet!.Length + (t.SubtitleSheet?.Length ?? 0)));

    /// <summary>Two or more distinct titles of episode length (18-70 min): worth sampling dialogue for.</summary>
    public static bool LooksEpisodic(IEnumerable<int?> distinctTitleSeconds) =>
        distinctTitleSeconds.Count(s => s is >= 18 * 60 and <= 70 * 60) >= 2;
}

/// <summary>Stage A: what's on screen in one title, from its contact sheet.</summary>
public sealed record TitleObservation(
    string Key,
    string Kind,
    string OnScreenText,
    string Description,
    string SuggestedName,
    double Confidence,
    string Dialogue = "");

/// <summary>The AI's proposal for one title, in Riparr's own vocabulary (<see cref="Type"/> is a
/// <c>ReleaseTitle.Type</c>: MainMovie, Episode, Trailer, Featurette, DeletedScene, Interview, Short,
/// Scene, Music, Extra, Other). <see cref="Keep"/> false means "not worth a library slot" (menus,
/// logos, ads, play-alls).</summary>
public sealed record TitleProposal(
    int DiscNumber,
    int TitleIndex,
    string Type,
    string Name,
    int? Season,
    int? Episode,
    bool Keep,
    double Confidence,
    string Reason,
    bool Contribute = true,
    int? Part = null)
{
    /// <summary>The key of the title (or split-off episode) this proposal is for.</summary>
    public string Key => TitleEvidence.KeyOf(DiscNumber, TitleIndex, Part);
}

/// <summary>Outcome of one identify run.</summary>
public sealed record IdentificationResult(
    bool Ok,
    string? Error,
    IReadOnlyList<TitleProposal> Proposals,
    string Model,
    string PromptVersion,
    long InputTokens,
    long OutputTokens,
    long TotalTokens,
    int Requests,
    IReadOnlyList<TitleObservation>? Observations = null,
    string? DiscInput = null)
{
    public static IdentificationResult Fail(string error, string model = "", string promptVersion = "") =>
        new(false, error, [], model, promptVersion, 0, 0, 0, 0);
}

/// <summary>Proposes names for a release's titles from its evidence.</summary>
public interface IDiscIdentifier
{
    Task<IdentificationResult> IdentifyAsync(ReleaseEvidence evidence, IProgress<string>? progress = null, CancellationToken ct = default);
}
