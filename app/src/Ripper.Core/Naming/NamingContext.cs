namespace Ripper.Core.Naming;

/// <summary>
/// The resolved, sanitized values for one title, projected to the token dictionary the
/// <see cref="NamingTemplateEngine"/> consumes. Titles are pre-sanitized via
/// <see cref="FileNameSanitizer.SanitizeName"/>; the <c>{Edition}</c> token expands to the full
/// Plex edition tag (<c>{edition-X}</c>) when present so the format string stays brace-free.
/// </summary>
public sealed record NamingContext
{
    public string? MovieTitle { get; init; }
    public int? ReleaseYear { get; init; }
    public string? SeriesTitle { get; init; }
    public int? SeriesYear { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public string? EpisodeTitle { get; init; }

    /// <summary>Raw edition label (already <see cref="FileNameSanitizer.SanitizeEdition"/>'d); expands to <c>{edition-X}</c>.</summary>
    public string? Edition { get; init; }

    /// <summary>Optional quality/resolution label (e.g. "1080p"); empty unless known.</summary>
    public string? Quality { get; init; }

    public IReadOnlyDictionary<string, string?> ToTokens() => new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        ["Movie Title"] = MovieTitle,
        ["Release Year"] = ReleaseYear?.ToString(),
        ["Series Title"] = SeriesTitle,
        ["Series Year"] = SeriesYear?.ToString(),
        ["Season"] = Season?.ToString(),
        ["Episode"] = Episode?.ToString(),
        ["Episode Title"] = EpisodeTitle,
        ["Edition"] = string.IsNullOrEmpty(Edition) ? "" : $"{{edition-{Edition}}}",
        ["Quality"] = Quality,
    };
}
