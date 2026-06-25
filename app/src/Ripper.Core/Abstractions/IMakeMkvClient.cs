using Ripper.Core.Models;

namespace Ripper.Core.Abstractions;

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

    /// <summary>Rip a single title, streaming progress as it runs.</summary>
    IAsyncEnumerable<RipProgress> RipTitleAsync(
        int driveIndex, int titleIndex, string outDir, int minLengthSec, CancellationToken ct = default);
}
