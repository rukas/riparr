using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Degraded;

/// <summary>
/// Degraded-mode MakeMKV client: always unavailable. Scan/rip throw because the UI gates them behind
/// <see cref="IsAvailableAsync"/>, which the health banner surfaces.
/// </summary>
public sealed class NullMakeMkvClient : IMakeMkvClient
{
    private const string Unavailable = "MakeMKV is not available on this host (degraded mode).";

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);

    public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
        Task.FromException<MakeMkvScanResult>(new InvalidOperationException(Unavailable));

    public IAsyncEnumerable<RipProgress> RipTitleAsync(
        int driveIndex, int titleIndex, string outDir, int minLengthSec,
        string? selectionRule = null, CancellationToken ct = default) =>
        throw new InvalidOperationException(Unavailable);
}
