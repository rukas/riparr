namespace Riparr.Core.Abstractions;

/// <summary>Pulls still frames out of ripped files (ffmpeg). Only ever reads finished MKVs, never the disc.</summary>
public interface IFrameExtractor
{
    /// <summary>The ffmpeg version line, or null when ffmpeg can't be run.</summary>
    Task<string?> GetVersionAsync(CancellationToken ct = default);

    /// <summary>Write a 3×3 contact sheet JPEG of <paramref name="videoPath"/> to <paramref name="outputPath"/>.
    /// Returns false (and leaves no file) when the video can't be read.</summary>
    Task<bool> CreateContactSheetAsync(string videoPath, string outputPath, CancellationToken ct = default);
}
