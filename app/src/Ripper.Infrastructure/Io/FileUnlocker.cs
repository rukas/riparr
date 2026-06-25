namespace Ripper.Infrastructure.Io;

/// <summary>
/// Polls until a file can be opened with no sharing (no other process holds a handle), so a rename
/// doesn't hit a sharing violation from antivirus / indexer / cloud-sync. Port of
/// <c>Wait-FileUnlock</c> (Rip-Disc.ps1 885-905).
/// </summary>
public static class FileUnlocker
{
    public static async Task<bool> WaitForUnlockAsync(
        string path, int attempts = 10, int delayMs = 500, CancellationToken ct = default)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                using var fs = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                await Task.Delay(delayMs, ct);
            }
        }
        return false;
    }
}
