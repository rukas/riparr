using Riparr.Core.Models;

namespace Riparr.Core.Abstractions;

/// <summary>
/// Abstraction over the MakeMKV command-line tool. The real implementation shells out to
/// <c>makemkvcon</c>; a Null implementation reports unavailable for degraded mode. This boundary is
/// what lets one build run native-Windows, Linux-Docker, or degraded without code changes.
/// </summary>
public interface IMakeMkvClient
{
    /// <summary>True when the MakeMKV executable is present and runnable.</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    /// <summary>Scan a disc and return its parsed titles plus the raw robot output.</summary>
    Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default);

    /// <summary>Rip a single title, streaming progress as it runs. <paramref name="selectionRule"/> is
    /// an optional MakeMKV selection string that controls which tracks the MKV keeps (null/empty ⇒
    /// MakeMKV's own defaults, exactly as if no rule were configured).</summary>
    IAsyncEnumerable<RipProgress> RipTitleAsync(
        int driveIndex, int titleIndex, string outDir, int minLengthSec,
        string? selectionRule = null, CancellationToken ct = default);

    /// <summary>Whether <see cref="RipAllAsync"/> is supported.</summary>
    bool SupportsRipAll => false;

    /// <summary>Whether <see cref="RipAllAsync"/> is supported for the drive at <paramref name="driveIndex"/>.
    /// Only differs from <see cref="SupportsRipAll"/> when drives are on different machines.</summary>
    bool SupportsRipAllFor(int driveIndex) => SupportsRipAll;

    /// <summary>Rip every title (at <paramref name="minLengthSec"/>, so the same numbering as the scan) in one
    /// run. Files are named by MakeMKV with a <c>_tNN</c> title-number suffix.</summary>
    IAsyncEnumerable<RipProgress> RipAllAsync(
        int driveIndex, string outDir, int minLengthSec, string? selectionRule = null, CancellationToken ct = default) =>
        throw new NotSupportedException();
}
