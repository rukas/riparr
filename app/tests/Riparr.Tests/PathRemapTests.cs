using Riparr.Migrate;

namespace Riparr.Tests;

// riparr-migrate's path rewriting: Windows shares and drive paths onto a Linux container's mounts.
public class PathRemapTests
{
    private static readonly PathRemap Remap = new([
        (@"\\nas\media", "/media"),
        (@"C:\Rips\identify", "/identify"),
    ]);

    [Theory]
    [InlineData(@"\\nas\media\Movies\", "/media/Movies/")]
    [InlineData(@"\\nas\media\TV\Show (2020)\Season 01\Show - S01E01.mkv", "/media/TV/Show (2020)/Season 01/Show - S01E01.mkv")]
    [InlineData(@"\\NAS\Media\Movies", "/media/Movies")]
    [InlineData(@"C:\Rips\identify\Disc A\title_t00.mkv", "/identify/Disc A/title_t00.mkv")]
    [InlineData(@"\\nas\media", "/media")]
    public void Paths_under_a_mapped_prefix_move_to_the_new_one(string from, string to)
    {
        Assert.Equal(to, Remap.MapPath(from));
    }

    [Theory]
    [InlineData(@"\\nas\mediaother\x")]
    [InlineData(@"D:\Movies\x.mkv")]
    [InlineData("https://thediscdb.com/images/x.jpg")]
    [InlineData("Dune: Part Two")]
    public void Anything_else_is_left_alone(string value)
    {
        Assert.Null(Remap.MapPath(value));
        Assert.Equal((value, 0), Remap.Rewrite(value));
    }

    [Fact]
    public void Paths_inside_stored_json_are_rewritten_and_everything_else_kept()
    {
        var json = """[{"Number":1,"OutputDirectory":"\\\\nas\\media\\Movies\\Dune (2024)","Titles":[{"OutputPath":"\\\\nas\\media\\Movies\\Dune (2024)\\Dune.mkv","Name":"Dune: Part Two"}]}]""";

        var (value, changed) = Remap.Rewrite(json);

        Assert.Equal(2, changed);
        Assert.Contains("\"OutputDirectory\":\"/media/Movies/Dune (2024)\"", value);
        Assert.Contains("\"OutputPath\":\"/media/Movies/Dune (2024)/Dune.mkv\"", value);
        Assert.Contains("\"Name\":\"Dune: Part Two\"", value);
        Assert.Contains("\"Number\":1", value);
    }

    [Fact]
    public void A_windows_target_keeps_backslashes()
    {
        var remap = new PathRemap([(@"C:\Old", @"D:\New")]);
        Assert.Equal(@"D:\New\Movies\x.mkv", remap.MapPath(@"C:\Old\Movies\x.mkv"));
    }

    [Fact]
    public void Leftover_windows_paths_are_found_inside_json_too()
    {
        var json = """{"a":"E:\\Rips\\x.mkv","b":"/media/x.mkv","c":"\\\\nas\\share\\y"}""";
        Assert.Equal([@"E:\Rips\x.mkv", @"\\nas\share\y"], PathRemap.WindowsPaths(json).ToList());
    }

    [Fact]
    public void A_map_is_from_equals_to_split_at_the_last_equals()
    {
        Assert.Equal((@"\\nas\a=b", "/mnt/x"), PathRemap.ParseMap(@"\\nas\a=b=/mnt/x"));
        Assert.Throws<ArgumentException>(() => PathRemap.ParseMap("no-equals"));
    }
}
