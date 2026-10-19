using Riparr.Core.Library;

namespace Riparr.Core.Abstractions;

/// <summary>
/// Read-only access to a Plex Media Server's libraries (movie and TV sections only). Every call returns a
/// friendly error instead of throwing, like the TMDB client; with no address or token set nothing is sent.
/// </summary>
public interface IPlexClient
{
    /// <summary>Both an address and a token are set.</summary>
    bool IsConfigured { get; }

    /// <summary>Every movie and show in the server's movie and TV libraries, with the ids Plex matched them to.</summary>
    Task<PlexResult<IReadOnlyList<PlexItem>>> GetLibraryAsync(CancellationToken ct = default);

    /// <summary>A show's seasons and episode resolutions, or null when Plex can't be reached.</summary>
    Task<PlexShowDetail?> GetShowDetailAsync(string ratingKey, CancellationToken ct = default);

    /// <summary>An item's poster, scaled down by Plex, or null.</summary>
    Task<PlexImage?> GetThumbAsync(string ratingKey, CancellationToken ct = default);
}
