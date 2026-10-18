using Riparr.Infrastructure.Io;

namespace Riparr.Tests;

// DiskSpace: volume resolution + free-space lookup backing the pre-rip disk-space check. Exercised against
// the host's temp volume, which always exists and is ready on any machine running the suite.
public class DiskSpaceTests
{
    private static readonly string Temp = Path.GetTempPath();

    [Fact]
    public void VolumeFor_ResolvesTheVolumeBackingAnExistingPath()
    {
        var vol = DiskSpace.VolumeFor(Temp);
        Assert.NotNull(vol);
        // The resolved volume's root must be a prefix of the full path it backs.
        var full = Path.GetFullPath(Temp);
        Assert.StartsWith(vol!.RootDirectory.FullName, full, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VolumeFor_ResolvesEvenWhenThePathDoesNotExistYet()
    {
        // Identify staging / a not-yet-created media folder must still resolve to their backing volume.
        var missing = Path.Combine(Temp, "Riparr-tests", Guid.NewGuid().ToString("N"), "not", "created");
        Assert.NotNull(DiskSpace.VolumeFor(missing));
    }

    [Fact]
    public void FreeBytes_IsPositiveForARealVolume()
    {
        var free = DiskSpace.FreeBytes(Temp);
        Assert.NotNull(free);
        Assert.True(free > 0);
    }

    [Fact]
    public void SameVolume_TrueForTwoPathsUnderTheSameRoot()
    {
        var a = Path.Combine(Temp, "a", Guid.NewGuid().ToString("N"));
        var b = Path.Combine(Temp, "b", "deeper", Guid.NewGuid().ToString("N"));
        Assert.True(DiskSpace.SameVolume(a, b));
    }

    // Network shares aren't drives: they're told apart by \\server\share.
    [Fact]
    public void UncShareRoot_IsTheServerAndShare()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(@"\\nas\media", DiskSpace.UncShareRoot(@"\\nas\media\Movies\Heat (1995)"));
        Assert.Equal(@"\\192.168.1.125\makemkv", DiskSpace.UncShareRoot(@"\\192.168.1.125\makemkv\riparr\Movies\"));
        Assert.Null(DiskSpace.UncShareRoot(@"C:\Movies"));
        Assert.Null(DiskSpace.UncShareRoot(@"\\?\C:\Movies"));
        Assert.Null(DiskSpace.UncShareRoot(@"\\nas"));
    }

    [Fact]
    public void SameVolume_ComparesNetworkSharesByShare()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(DiskSpace.SameVolume(@"\\nas\media\Movies", @"\\NAS\Media\TV\Show"));
        Assert.False(DiskSpace.SameVolume(@"\\nas\media\Movies", @"\\nas\backup\Movies"));
        Assert.False(DiskSpace.SameVolume(@"\\nas\media\Movies", Temp));
    }
}
