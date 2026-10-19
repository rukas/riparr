using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Metadata;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Covers;

/// <summary>
/// <see cref="ICoverStore"/> on disk: <c>{DataPath}/covers/{releaseId}/front.jpg</c> and <c>back.jpg</c>. Every
/// image is turned upright (phone photos carry their rotation as EXIF), scaled so its long edge is at most
/// <see cref="MaxEdge"/> pixels, and re-encoded as JPEG with SkiaSharp — which also drops the photo's location
/// metadata.
/// </summary>
public sealed class FileCoverStore(IOptionsMonitor<RiparrOptions> options) : ICoverStore
{
    /// <summary>Long-edge cap: plenty for reading a box's small print, a few hundred KB as JPEG.</summary>
    public const int MaxEdge = 2000;

    public event Action<Guid>? Changed;

    private string Root => Path.Combine(Path.GetFullPath(options.CurrentValue.DataPath), "covers");

    private string FolderOf(Guid releaseId) => Path.Combine(Root, releaseId.ToString());

    private string PathOf(Guid releaseId, CoverSide side) => Path.Combine(FolderOf(releaseId), CoverUrls.FileName(side));

    public async Task<string> SaveAsync(Guid releaseId, CoverSide side, Stream image, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        await image.CopyToAsync(buffer, ct);

        using var upright = SkiaImages.LoadUpright(buffer.ToArray())
            ?? throw new InvalidDataException("That file isn't an image Riparr can read — use a JPG or PNG.");
        using var fitted = SkiaImages.FitWithin(upright, MaxEdge);
        var jpeg = SkiaImages.EncodeJpeg(fitted, 85);

        Directory.CreateDirectory(FolderOf(releaseId));
        var path = PathOf(releaseId, side);
        // Write beside, then swap in, so a reader never sees half a file.
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, jpeg, ct);
        File.Move(temp, path, overwrite: true);
        return CoverUrls.Local(releaseId, side, DateTimeOffset.UtcNow);
    }

    public string? GetPath(Guid releaseId, CoverSide side)
    {
        var path = PathOf(releaseId, side);
        return File.Exists(path) ? path : null;
    }

    public async Task<byte[]?> ReadAsync(string? coverUrl, CancellationToken ct = default)
    {
        if (CoverUrls.TryParseLocal(coverUrl, out var id, out var side))
            return GetPath(id, side) is { } path ? await File.ReadAllBytesAsync(path, ct) : null;
        if (DataUri.TryDecodeBase64(coverUrl, out var bytes) && bytes.Length > 0)
            return bytes;
        return null;
    }

    public void Delete(Guid releaseId, CoverSide side)
    {
        var path = PathOf(releaseId, side);
        if (!File.Exists(path)) return;
        File.Delete(path);
    }

    public void DeleteAll(Guid releaseId)
    {
        var folder = FolderOf(releaseId);
        if (!Directory.Exists(folder)) return;
        Directory.Delete(folder, recursive: true);
    }

    public void Announce(Guid releaseId) => Changed?.Invoke(releaseId);

    public IReadOnlyList<Guid> ListReleases() =>
        Directory.Exists(Root)
            ? Directory.EnumerateDirectories(Root)
                .Select(Path.GetFileName)
                .Select(n => Guid.TryParse(n, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .ToList()
            : [];
}
