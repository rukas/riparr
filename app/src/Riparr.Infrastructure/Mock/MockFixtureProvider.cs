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

        _fixture = BuildDefault();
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
    // mapping (content-hash first) resolves correctly without a generator pass.
    private static MockFixture BuildDefault()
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
                            DbTitle(0, "2:46:00", "MainMovie", "Dune: Part Two", "Movie", featureDbTracks),
                            DbTitle(1, "0:12:30", "Extra", "Deleted Scenes", "Extra"),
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

        return new MockFixture(
            Drives:
            [
                new(0, "E:", "Mock BD-RE (Disc 1 — Feature)", disc1),
                new(1, "F:", "Mock BD-RE (Disc 2 — Bonus)", disc2),
            ],
            MatchEnabled: true,
            DiscDbMatch: release);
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
