namespace Riparr.Core.Abstractions;

/// <summary>Pulls still frames out of ripped files (ffmpeg). Only ever reads finished MKVs, never the disc.</summary>
public interface IFrameExtractor
{
    /// <summary>The ffmpeg version line, or null when ffmpeg can't be run.</summary>
    Task<string?> GetVersionAsync(CancellationToken ct = default);

    /// <summary>Write a 3×3 contact sheet JPEG of <paramref name="videoPath"/> to <paramref name="outputPath"/>.
    /// Returns false (and leaves no file) when the video can't be read.</summary>
    Task<bool> CreateContactSheetAsync(string videoPath, string outputPath, CancellationToken ct = default);

    /// <summary>Sample a title's dialogue from its subtitles: bitmap subtitles are rendered into a JPEG at
    /// <paramref name="imagePath"/>, text subtitles come back as <see cref="SubtitleSample.Text"/>. Null when
    /// the title has no usable subtitle track.</summary>
    Task<SubtitleSample?> SampleSubtitlesAsync(
        string videoPath, string imagePath, IReadOnlyCollection<string> preferredLanguages, CancellationToken ct = default) =>
        Task.FromResult<SubtitleSample?>(null);
}

/// <summary>A sampled subtitle track: either an image was written (<see cref="ImageWritten"/>) or the
/// dialogue <see cref="Text"/> was read directly.</summary>
public sealed record SubtitleSample(string Language, bool ImageWritten, string? Text);
