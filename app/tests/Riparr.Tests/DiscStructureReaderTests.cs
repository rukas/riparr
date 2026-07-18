using System.Text;
using Riparr.Core.Models;
using Riparr.Infrastructure.Drives;

namespace Riparr.Tests;

// DiscStructureReader: BDMV/VIDEO_TS probe + the index.bdmv version check that distinguishes
// 4K UHD Blu-ray (BDMV spec v3, "INDX0300") from a regular Blu-ray.
public class DiscStructureReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private void WriteBluRay(string? indexHeader)
    {
        var stream = Path.Combine(_root, "BDMV", "STREAM");
        Directory.CreateDirectory(stream);
        File.WriteAllBytes(Path.Combine(stream, "00001.m2ts"), new byte[16]);
        if (indexHeader is not null)
            File.WriteAllBytes(Path.Combine(_root, "BDMV", "index.bdmv"), Encoding.ASCII.GetBytes(indexHeader));
    }

    [Fact]
    public void UhdIndexVersionYieldsUhdBluRay()
    {
        WriteBluRay("INDX0300" + new string('\0', 8)); // real files continue past the header

        var structure = DiscStructureReader.ReadFromRoot(_root);

        Assert.Equal(DiscMediaType.UhdBluRay, structure!.MediaType);
    }

    [Fact]
    public void RegularIndexVersionYieldsBluRay()
    {
        WriteBluRay("INDX0200");

        var structure = DiscStructureReader.ReadFromRoot(_root);

        Assert.Equal(DiscMediaType.BluRay, structure!.MediaType);
    }

    [Fact]
    public void MissingIndexFileDefaultsToBluRay()
    {
        WriteBluRay(indexHeader: null);

        var structure = DiscStructureReader.ReadFromRoot(_root);

        Assert.Equal(DiscMediaType.BluRay, structure!.MediaType);
    }

    [Fact]
    public void TruncatedIndexFileDefaultsToBluRay()
    {
        WriteBluRay("INDX"); // shorter than the 8-byte header

        var structure = DiscStructureReader.ReadFromRoot(_root);

        Assert.Equal(DiscMediaType.BluRay, structure!.MediaType);
    }

    [Fact]
    public void VideoTsYieldsDvd()
    {
        var videoTs = Path.Combine(_root, "VIDEO_TS");
        Directory.CreateDirectory(videoTs);
        File.WriteAllBytes(Path.Combine(videoTs, "VTS_01_1.VOB"), new byte[16]);

        var structure = DiscStructureReader.ReadFromRoot(_root);

        Assert.Equal(DiscMediaType.Dvd, structure!.MediaType);
    }

    // DiscDB's content hash covers every file in the media folder — for a DVD the IFO/BUP indexes
    // count alongside the VOBs (a VOB-only file list produces a hash that never matches the
    // catalogue). Verified against the live catalogue (Liar Liar 2011 DVD).
    [Fact]
    public void DvdFileListIncludesIfoAndBup_SortedByName()
    {
        var videoTs = Path.Combine(_root, "VIDEO_TS");
        Directory.CreateDirectory(videoTs);
        File.WriteAllBytes(Path.Combine(videoTs, "VTS_01_1.VOB"), new byte[16]);
        File.WriteAllBytes(Path.Combine(videoTs, "VIDEO_TS.IFO"), new byte[8]);
        File.WriteAllBytes(Path.Combine(videoTs, "VIDEO_TS.BUP"), new byte[8]);

        var structure = DiscStructureReader.ReadFromRoot(_root);

        Assert.Equal(["VIDEO_TS.BUP", "VIDEO_TS.IFO", "VTS_01_1.VOB"], structure!.Files.Select(f => f.Name));
    }

    // Index files alone don't make a DVD — without at least one VOB the structure isn't recognized.
    [Fact]
    public void VideoTsWithoutAnyVobIsNotADisc()
    {
        var videoTs = Path.Combine(_root, "VIDEO_TS");
        Directory.CreateDirectory(videoTs);
        File.WriteAllBytes(Path.Combine(videoTs, "VIDEO_TS.IFO"), new byte[8]);

        Assert.Null(DiscStructureReader.ReadFromRoot(_root));
    }
}
