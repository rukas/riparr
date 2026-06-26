using Riparr.Core.Models;
using Riparr.Infrastructure.Drives;

namespace Riparr.Tests;

// Pure helpers behind LinuxDriveService: the /proc/mounts parser and the shared disc-structure
// reader. The service's /dev enumeration + ioctl eject need a real Linux host (Docker session).
public class LinuxDriveTests
{
    [Fact]
    public void FindMountPointReturnsMountForDevice()
    {
        const string mounts =
            "proc /proc proc rw,nosuid,nodev,noexec,relatime 0 0\n" +
            "/dev/sda1 / ext4 rw,relatime 0 0\n" +
            "/dev/sr0 /media/cdrom udf ro,nosuid,nodev,relatime 0 0\n";

        Assert.Equal("/media/cdrom", LinuxMountTable.FindMountPoint(mounts, "/dev/sr0"));
    }

    [Fact]
    public void FindMountPointReturnsNullWhenDeviceNotMounted()
    {
        const string mounts = "/dev/sda1 / ext4 rw,relatime 0 0\n";

        Assert.Null(LinuxMountTable.FindMountPoint(mounts, "/dev/sr0"));
    }

    [Fact]
    public void FindMountPointDecodesOctalEscapedSpaces()
    {
        // /proc/mounts encodes a space in a path as \040.
        const string mounts = "/dev/sr0 /media/My\\040Disc udf ro 0 0\n";

        Assert.Equal("/media/My Disc", LinuxMountTable.FindMountPoint(mounts, "/dev/sr0"));
    }

    [Fact]
    public void FindMountPointTakesLastMountWhenDeviceListedTwice()
    {
        const string mounts =
            "/dev/sr0 /mnt/old udf ro 0 0\n" +
            "/dev/sr0 /mnt/new udf ro 0 0\n";

        Assert.Equal("/mnt/new", LinuxMountTable.FindMountPoint(mounts, "/dev/sr0"));
    }

    [Fact]
    public void ReadsBluRayStructureFromRoot()
    {
        var root = CreateTempDir();
        try
        {
            var stream = Path.Combine(root, "BDMV", "STREAM");
            Directory.CreateDirectory(stream);
            File.WriteAllText(Path.Combine(stream, "00001.m2ts"), new string('b', 100));
            File.WriteAllText(Path.Combine(stream, "00000.m2ts"), new string('a', 50));

            var structure = DiscStructureReader.ReadFromRoot(root);

            Assert.NotNull(structure);
            Assert.Equal(DiscMediaType.BluRay, structure!.MediaType);
            // Name-sorted (the hasher depends on this ordering).
            Assert.Equal(["00000.m2ts", "00001.m2ts"], structure.Files.Select(f => f.Name));
            Assert.Equal(50, structure.Files[0].Size);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadsDvdStructureCaseInsensitively()
    {
        var root = CreateTempDir();
        try
        {
            var videoTs = Path.Combine(root, "VIDEO_TS");
            Directory.CreateDirectory(videoTs);
            // Lowercase extension — a literal "*.VOB" glob would miss this on a case-sensitive FS.
            File.WriteAllText(Path.Combine(videoTs, "VTS_01_1.vob"), "x");

            var structure = DiscStructureReader.ReadFromRoot(root);

            Assert.NotNull(structure);
            Assert.Equal(DiscMediaType.Dvd, structure!.MediaType);
            Assert.Single(structure.Files);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReturnsNullWhenNoRecognizedStructure()
    {
        var root = CreateTempDir();
        try
        {
            Assert.Null(DiscStructureReader.ReadFromRoot(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
