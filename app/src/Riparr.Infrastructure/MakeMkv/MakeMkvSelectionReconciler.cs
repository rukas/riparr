using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.MakeMkv;

/// <summary>
/// On startup, undo a MakeMKV selection rule left stranded by a rip that was hard-killed mid-process
/// (OOM, <c>docker kill</c>, power loss) - the case where <see cref="MakeMkvCliClient"/>'s
/// <c>finally</c> restore never ran. The rip path writes a sidecar backup before touching MakeMKV's
/// global <c>app_DefaultSelectionString</c>; if that sidecar is still present at boot, a rip did not
/// finish cleanly, so restore the snapshotted value and clear the marker. No sidecar → nothing to do,
/// and a rule the user set themselves in the MakeMKV GUI is never touched.
/// </summary>
public sealed class MakeMkvSelectionReconciler(
    IOptionsMonitor<RiparrOptions> options,
    ILogger<MakeMkvSelectionReconciler> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var backupPath = MakeMkvSelectionSettings.BackupPath(options.CurrentValue.DataPath);
        try
        {
            if (File.Exists(backupPath))
            {
                MakeMkvSelectionSettings.RestoreAndClearBackup(backupPath);
                logger.LogWarning(
                    "Restored a MakeMKV selection rule left stranded by an interrupted rip (recovered from {BackupPath}).",
                    backupPath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to reconcile a stranded MakeMKV selection rule at startup.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
