using Riparr.Core.Hashing;
using Riparr.Core.Models;

namespace Riparr.Tests;

// Known-vector tests for the DiscDB content hash. Expected values were captured from the
// PowerShell oracle (Calculate-DiscHash in Rip-Disc.ps1) so the C# port stays byte-exact —
// this guards the Int64 little-endian size encoding, the name sort, and the hex output format.
public class DiscContentHasherTests
{
    [Fact]
    public void HashesMultipleFilesInNameOrder()
    {
        // Deliberately out of order: the hasher must sort by name (00000, 00001, 00002) before
        // hashing the sizes, so the result is independent of input order.
        var files = new[]
        {
            new DiscFile("00002.m2ts", 1073741824L),
            new DiscFile("00000.m2ts", 42000000000L),
            new DiscFile("00001.m2ts", 500000000L),
        };

        Assert.Equal("ED205BBA76B5D9B321EB74C5AB655796", DiscContentHasher.ComputeHash(files));
    }

    [Fact]
    public void OrderIndependentForSameFileSet()
    {
        var ascending = new[]
        {
            new DiscFile("00000.m2ts", 42000000000L),
            new DiscFile("00001.m2ts", 500000000L),
            new DiscFile("00002.m2ts", 1073741824L),
        };
        var shuffled = new[]
        {
            new DiscFile("00001.m2ts", 500000000L),
            new DiscFile("00002.m2ts", 1073741824L),
            new DiscFile("00000.m2ts", 42000000000L),
        };

        Assert.Equal(DiscContentHasher.ComputeHash(ascending), DiscContentHasher.ComputeHash(shuffled));
    }

    [Fact]
    public void HashesSingleFile()
    {
        var files = new[] { new DiscFile("a", 1L) };

        Assert.Equal("33CDECCCCEBE80329F1FDBEE7F5874CB", DiscContentHasher.ComputeHash(files));
    }

    [Fact]
    public void EmptyFileSetYieldsEmptyMd5()
    {
        // MD5 of zero bytes is the well-known empty digest.
        Assert.Equal("D41D8CD98F00B204E9800998ECF8427E", DiscContentHasher.ComputeHash([]));
    }
}
