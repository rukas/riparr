using Riparr.Core.Evidence;

namespace Riparr.Core.Identify;

/// <summary>Everything known about one ripped title, for the AI. <see cref="ContactSheet"/> is the JPEG
/// (null when there's none — the title is then judged on metadata only).</summary>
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
    byte[]? ContactSheet)
{
    /// <summary>"d1t07" — how prompts and responses refer to a title.</summary>
    public string Key => $"d{DiscNumber}t{TitleIndex:00}";
}

/// <summary>A release's evidence: its titles plus disc-level hints and TMDB candidates.</summary>
public sealed record ReleaseEvidence(
    string ReleaseTitle,
    int? Year,
    string? MediaType,
    IReadOnlyList<string> DiscNames,
    IReadOnlyList<TitleEvidence> Titles,
    IReadOnlyList<string> DiscHints,
    IReadOnlyList<string> TmdbCandidates)
{
    /// <summary>Titles worth a look on their own: everything but play-alls and duplicates, whose content
    /// another title already shows.</summary>
    public IEnumerable<TitleEvidence> TitlesToLookAt =>
        Titles.Where(t => t.Role?.Kind is not (TitleRoleKind.PlayAll or TitleRoleKind.Duplicate));

    /// <summary>What a request will send: image count and bytes (shown to the user before sending).</summary>
    public (int Images, long Bytes) Payload =>
        (TitlesToLookAt.Count(t => t.ContactSheet is not null), TitlesToLookAt.Sum(t => (long)(t.ContactSheet?.Length ?? 0)));
}

/// <summary>Stage A: what's on screen in one title, from its contact sheet.</summary>
public sealed record TitleObservation(
    string Key,
    string Kind,
    string OnScreenText,
    string Description,
    string SuggestedName,
    double Confidence);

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
    string Reason);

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
    int Requests)
{
    public static IdentificationResult Fail(string error, string model = "", string promptVersion = "") =>
        new(false, error, [], model, promptVersion, 0, 0, 0, 0);
}

/// <summary>Proposes names for a release's titles from its evidence.</summary>
public interface IDiscIdentifier
{
    Task<IdentificationResult> IdentifyAsync(ReleaseEvidence evidence, IProgress<string>? progress = null, CancellationToken ct = default);
}
