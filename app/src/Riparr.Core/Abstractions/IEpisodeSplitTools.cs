using Riparr.Core.Splitting;

namespace Riparr.Core.Abstractions;

/// <summary>What episode splitting needs from ffmpeg: a ripped title's chapters, how each chapter mark
/// looks and sounds, a picture of it, and a lossless cut. Only ever reads finished MKVs.</summary>
public interface IEpisodeSplitTools
{
    /// <summary>Chapter start times in seconds, chapter 1 first; null when the file can't be read.</summary>
    Task<IReadOnlyList<double>?> ReadChapterStartsAsync(string videoPath, CancellationToken ct = default);

    /// <summary>The black and silent runs at the mark that starts <paramref name="chapter"/>, or null when
    /// the file can't be read there.</summary>
    Task<BoundarySignal?> MeasureMarkAsync(string videoPath, int chapter, double at, CancellationToken ct = default);

    /// <summary>Write a 3×2 JPEG of the frames either side of a mark (see <see cref="SplitCommands.BoundarySheetArgs"/>).</summary>
    Task<bool> CreateBoundarySheetAsync(string videoPath, double at, double duration, string outputPath, CancellationToken ct = default);

    /// <summary>Copy <paramref name="start"/>..<paramref name="end"/> (null: to the end, at
    /// <paramref name="duration"/>) into <paramref name="outputPath"/>, with <paramref name="chapterStarts"/>
    /// rebased as its chapters. Returns false (and leaves no file) on failure.</summary>
    Task<bool> CutAsync(string videoPath, double start, double? end, double duration, IReadOnlyList<double> chapterStarts,
        string outputPath, CancellationToken ct = default);
}
