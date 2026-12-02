using Riparr.Core.Releases;

namespace Riparr.Core.Abstractions;

/// <summary>
/// Cover photos (front and back of the box) stored as files under the data folder, one folder per release.
/// Images are turned upright, scaled down and saved as JPEG on the way in, so a 12-megapixel phone photo
/// becomes a few hundred KB.
/// </summary>
public interface ICoverStore
{
    /// <summary>Store an image as this release's cover, replacing any earlier one; returns its
    /// <see cref="CoverUrls.Local"/> address. Throws <see cref="InvalidDataException"/> when it isn't an image.</summary>
    Task<string> SaveAsync(Guid releaseId, CoverSide side, Stream image, CancellationToken ct = default);

    /// <summary>The stored file, or null when there's none.</summary>
    string? GetPath(Guid releaseId, CoverSide side);

    /// <summary>The bytes behind a cover value Riparr holds itself - a stored file or an inline <c>data:</c>
    /// image; null for a remote URL (download those) or a missing file.</summary>
    Task<byte[]?> ReadAsync(string? coverUrl, CancellationToken ct = default);

    void Delete(Guid releaseId, CoverSide side);

    /// <summary>Remove every stored cover of a release.</summary>
    void DeleteAll(Guid releaseId);

    /// <summary>The releases that have a cover folder.</summary>
    IReadOnlyList<Guid> ListReleases();

    /// <summary>Tell open pages a release's covers changed. Called once the new address is on the release row
    /// (not from <see cref="SaveAsync"/>, which runs before it), so a page that reloads on the event sees it.</summary>
    void Announce(Guid releaseId);

    /// <summary>Raised by <see cref="Announce"/>, with the release id - so an open editor shows a photo taken on a
    /// phone straight away.</summary>
    event Action<Guid>? Changed;
}
