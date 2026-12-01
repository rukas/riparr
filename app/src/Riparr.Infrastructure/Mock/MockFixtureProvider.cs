using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Core.Hashing;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Mock;

/// <summary>
/// Loads and caches the mock-mode <see cref="MockFixture"/>. Reads the JSON at
/// <see cref="MockOptions.FixturePath"/> (relative paths resolve against
/// <see cref="RiparrOptions.DataPath"/>, like the history DB); when the file is missing or invalid,
/// falls back to a built-in two-disc default so the app works with zero config. The
/// <see cref="JsonOptions"/> are shared with the <c>gen-mock</c> generator so round-trips are exact.
/// </summary>
public sealed class MockFixtureProvider
{
    /// <summary>camelCase + string enums (so <c>source</c> reads as <c>"DiscDb"</c>), case-insensitive.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly MockFixture _fixture;

    public MockFixtureProvider(IOptionsMonitor<RiparrOptions> options, ILogger<MockFixtureProvider> logger)
    {
        var mock = options.CurrentValue.Mock;
        var path = ResolvePath(options.CurrentValue.DataPath, mock.FixturePath);

        if (path is not null && File.Exists(path))
        {
            try
            {
                var json = File.ReadAllText(path);
                _fixture = JsonSerializer.Deserialize<MockFixture>(json, JsonOptions)
                    ?? throw new InvalidOperationException("Fixture deserialized to null.");
                logger.LogInformation("Mock mode using fixture {Path} ({DriveCount} drive(s), match={Match}).",
                    path, _fixture.Drives.Count, _fixture.MatchEnabled);
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load mock fixture {Path}; using the built-in default.", path);
            }
        }
        else
        {
            // Warning, not Info: editing a fixture at the wrong path silently falls back to the
            // built-in default (which has a DiscDB match), so make the expected path obvious.
            logger.LogWarning(
                "No mock fixture found at {Path} — using the built-in default (matchEnabled=true). " +
                "Put your edited fixture at exactly this path, or set Riparr:Mock:FixturePath.",
                path ?? "(unset)");
        }

        _fixture = BuildDefault(mock.AgentDrives);
    }

    /// <summary>The active fixture (loaded from disk or the built-in default).</summary>
    public MockFixture Fixture => _fixture;

    private static string? ResolvePath(string dataPath, string? fixturePath)
    {
        if (string.IsNullOrWhiteSpace(fixturePath)) return null;
        return Path.IsPathRooted(fixturePath)
            ? fixturePath
            : Path.GetFullPath(Path.Combine(dataPath, fixturePath));
    }

    // A self-consistent two-disc movie release: disc 1 (feature + extras) and disc 2 (bonus). The
    // DiscDB disc content hashes are computed from each disc's structure so mock-mode per-disc title
    // mapping (content-hash first) resolves correctly without a generator pass. Two single-disc films
    // are known to the mock DiscDB as well; with agentDrives they're what the drives hold instead, so a
    // mock agent's drives show different discs from the server's.
    private static MockFixture BuildDefault(bool agentDrives = false)
    {
        var disc1Structure = new List<MockFileFixture>
        {
            new("BDMV/STREAM/00800.m2ts", 54_223_847_424),
            new("BDMV/STREAM/00112.m2ts", 1_342_177_280),
            new("BDMV/STREAM/00120.m2ts", 241_172_480),
        };
        var disc2Structure = new List<MockFileFixture>
        {
            new("BDMV/STREAM/00001.m2ts", 18_253_611_008),
        };

        // Realistic feature-title track list: lossless main + its embedded core, a commentary, a
        // foreign dub, and eng/eng-forced/fra subs — exercises every Track-selection toggle in the UI.
        // Flags are the AP_AVStreamFlag bitmask: 1=commentary, 256|2048=core-derived, 1024=has-core,
        // 4096=forced subtitle.
        List<MockTrackFixture> featureTracks =
        [
            new(0, "Video", CodecShort: "Mpeg4", VideoSize: "3840x2160", TreeInfo: "Mpeg4 HEVC High 10 3840x2160"),
            new(1, "Audio", LangCode: "eng", LangName: "English", CodecShort: "TrueHD", CodecLong: "TrueHD Atmos",
                Channels: 8, ChannelLayout: "7.1", Flags: 1024, TreeInfo: "TrueHD Atmos 7.1 English"),
            new(2, "Audio", LangCode: "eng", LangName: "English", CodecShort: "AC3", CodecLong: "Dolby Digital",
                Channels: 6, ChannelLayout: "5.1", Flags: 256 | 2048, TreeInfo: "AC3 5.1 English"),
            new(3, "Audio", LangCode: "eng", LangName: "English", CodecShort: "AC3", CodecLong: "Dolby Digital",
                Channels: 2, ChannelLayout: "2.0", Flags: 1, TreeInfo: "AC3 2.0 English"),
            new(4, "Audio", LangCode: "fra", LangName: "French", CodecShort: "DTS", CodecLong: "DTS Digital Surround",
                Channels: 6, ChannelLayout: "5.1", TreeInfo: "DTS 5.1 French"),
            new(5, "Subtitles", LangCode: "eng", LangName: "English", CodecShort: "PGS"),
            new(6, "Subtitles", LangCode: "eng", LangName: "English", CodecShort: "PGS", Flags: 4096),
            new(7, "Subtitles", LangCode: "fra", LangName: "French", CodecShort: "PGS"),
        ];
        List<MockTrackFixture> SimpleTracks(string layout = "2.0", int channels = 2) =>
        [
            new(0, "Video", CodecShort: "Mpeg4", VideoSize: "1920x1080"),
            new(1, "Audio", LangCode: "eng", LangName: "English", CodecShort: "AC3",
                Channels: channels, ChannelLayout: layout),
        ];

        var disc1 = new MockDiscFixture(
            Name: "DUNE_PART_TWO_D1",
            Type: "Blu-ray",
            RawOutput: "MSG:1005,0,1,\"MakeMKV v1.17.7 (mock)\"\nDRV:0,2,999,12,\"BD-ROM DUNE_PART_TWO_D1\"",
            Structure: disc1Structure,
            Titles:
            [
                new(0, "2:46:00", "54.2 GB", 54_223_847_424, "00800.m2ts", 32, "1-32", featureTracks),
                new(1, "0:12:30", "1.3 GB", 1_342_177_280, "00112.m2ts", 1, "112", SimpleTracks()),
                new(2, "0:02:15", "0.2 GB", 241_172_480, "00120.m2ts", 1, "120", SimpleTracks()),
            ]);

        var disc2 = new MockDiscFixture(
            Name: "DUNE_PART_TWO_D2",
            Type: "Blu-ray",
            RawOutput: "MSG:1005,0,1,\"MakeMKV v1.17.7 (mock)\"\nDRV:0,2,999,12,\"BD-ROM DUNE_PART_TWO_D2\"",
            Structure: disc2Structure,
            Titles:
            [
                new(0, "0:45:00", "18.3 GB", 18_253_611_008, "00001.m2ts", 8, "1-8", SimpleTracks("5.1", 6)),
            ]);

        // DiscDB's catalogued tracks for the feature (aligns by type + position with featureTracks);
        // the commentary carries the human name the disc itself doesn't label.
        List<DiscDbTrack> featureDbTracks =
        [
            new() { Index = 0, Type = "Video", Resolution = "2160p" },
            new() { Index = 1, Type = "Audio", Language = "English", LanguageCode = "eng", Name = "Dolby TrueHD Atmos 7.1" },
            new() { Index = 2, Type = "Audio", Language = "English", LanguageCode = "eng", Name = "Dolby Digital 5.1" },
            new() { Index = 3, Type = "Audio", Language = "English", LanguageCode = "eng", Name = "Commentary by Denis Villeneuve" },
            new() { Index = 4, Type = "Audio", Language = "French", LanguageCode = "fra", Name = "Doublage français" },
            new() { Index = 5, Type = "Subtitles", Language = "English", LanguageCode = "eng" },
            new() { Index = 6, Type = "Subtitles", Language = "English", LanguageCode = "eng", Description = "Forced" },
            new() { Index = 7, Type = "Subtitles", Language = "French", LanguageCode = "fra" },
        ];

        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            ImageUrl = "https://image.tmdb.org/t/p/w500/czembW0Rk1Ke7lCJGahbOhdCuhV.jpg",
            MediaItem = new DiscDbMediaItem { Title = "Dune: Part Two", Year = 2024, Type = "Movie" },
            Release = new DiscDbRelease
            {
                Title = "Dune: Part Two",
                FullTitle = "Dune: Part Two (2024) [4K UHD]",
                Upc = "883929795093",
                Slug = "dune-part-two-4k",
                ReleaseDate = "2024-05-14",
                Discs =
                [
                    new DiscDbDisc
                    {
                        Index = 0,
                        Name = "Feature",
                        Format = "UHD",
                        ContentHash = HashOf(disc1Structure),
                        Titles =
                        [
                            DbTitle(0, "2:46:00", "MainMovie", "Dune: Part Two", "MainMovie", featureDbTracks),
                            DbTitle(1, "0:12:30", "DeletedScene", "Deleted Scenes", "DeletedScene"),
                            DbTitle(2, "0:02:15", "Trailer", "Theatrical Trailer", "Trailer"),
                        ],
                    },
                    new DiscDbDisc
                    {
                        Index = 1,
                        Name = "Bonus",
                        Format = "Blu-ray",
                        ContentHash = HashOf(disc2Structure),
                        Titles =
                        [
                            DbTitle(0, "0:45:00", "Featurette", "The Making of Dune", "Featurette"),
                        ],
                    },
                ],
            },
        };

        var (matrixDisc, matrix) = SingleFilmDisc(
            "THE_MATRIX", "The Matrix", 1999, "https://image.tmdb.org/t/p/w500/f89U3ADr1oiB1s9GkdPOEpXUk5H.jpg",
            "085391163916", "the-matrix-blu-ray", "2:16:18", 31_457_280_000, SimpleTracks("5.1", 6));
        var (bladeRunnerDisc, bladeRunner) = SingleFilmDisc(
            "BLADE_RUNNER_FINAL_CUT", "Blade Runner", 1982, "https://image.tmdb.org/t/p/w500/63N9uy8nd9j7Eog2axPQ8lbr3Wj.jpg",
            "085391116806", "blade-runner-final-cut-blu-ray", "1:57:37", 28_991_029_248, SimpleTracks("5.1", 6));

        List<MockDriveFixture> drives = agentDrives
            ?
            [
                new(0, "E:", "ASUS BW-16D1HT", matrixDisc),
                new(1, "F:", "LG WH16NS40", bladeRunnerDisc),
            ]
            :
            [
                new(0, "E:", "PIONEER BD-RW BDR-XD08", disc1),
                new(1, "F:", "LG BU40N", disc2),
            ];

        return new MockFixture(
            Drives: drives,
            MatchEnabled: true,
            DiscDbMatch: release,
            MoreMatches: [matrix, bladeRunner]);
    }

    // A one-disc film: the feature and its trailer, with the DiscDB release that matches it by hash.
    private static (MockDiscFixture Disc, ReleaseResult Release) SingleFilmDisc(
        string label, string title, int year, string imageUrl, string upc, string slug,
        string duration, long size, List<MockTrackFixture> featureTracks)
    {
        const long trailerSize = 188_743_680;
        List<MockFileFixture> structure =
        [
            new("BDMV/STREAM/00001.m2ts", size),
            new("BDMV/STREAM/00002.m2ts", trailerSize),
        ];
        List<MockTrackFixture> trailerTracks =
        [
            new(0, "Video", CodecShort: "Mpeg4", VideoSize: "1920x1080"),
            new(1, "Audio", LangCode: "eng", LangName: "English", CodecShort: "AC3", Channels: 2, ChannelLayout: "2.0"),
        ];
        var gb = $"{size / 1_073_741_824.0:0.0} GB";
        var disc = new MockDiscFixture(
            Name: label,
            Type: "Blu-ray",
            RawOutput: $"MSG:1005,0,1,\"MakeMKV v1.17.7 (mock)\"\nDRV:0,2,999,12,\"BD-ROM {label}\"",
            Structure: structure,
            Titles:
            [
                new(0, duration, gb, size, "00001.m2ts", 24, "1-24", featureTracks),
                new(1, "0:02:10", "0.2 GB", trailerSize, "00002.m2ts", 1, "2", trailerTracks),
            ]);
        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            ImageUrl = imageUrl,
            MediaItem = new DiscDbMediaItem { Title = title, Year = year, Type = "Movie" },
            Release = new DiscDbRelease
            {
                Title = title,
                FullTitle = $"{title} ({year}) [Blu-ray]",
                Upc = upc,
                Slug = slug,
                Discs =
                [
                    new DiscDbDisc
                    {
                        Index = 0,
                        Name = "Feature",
                        Format = "Blu-ray",
                        ContentHash = HashOf(structure),
                        Titles =
                        [
                            DbTitle(0, duration, "MainMovie", title, "MainMovie"),
                            DbTitle(1, "0:02:10", "Trailer", "Theatrical Trailer", "Trailer"),
                        ],
                    },
                ],
            },
        };
        return (disc, release);
    }

    private static string HashOf(IEnumerable<MockFileFixture> files) =>
        DiscContentHasher.ComputeHash(files.Select(f => new DiscFile(f.Path, f.Size)));

    private static DiscDbTitle DbTitle(
        int index, string duration, string itemType, string title, string type, List<DiscDbTrack>? tracks = null) =>
        new()
        {
            Index = index,
            Duration = duration,
            ItemType = itemType,
            Description = title,
            HasItem = true,
            Item = new DiscDbItem { Title = title, Type = type },
            Tracks = tracks ?? [],
        };
}
