using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Riparr.Core.Evidence;
using Riparr.Core.Models;
using Riparr.Infrastructure.Drives;
using Xunit.Abstractions;

namespace Riparr.Tests;

public class DiscHintsReaderTests(ITestOutputHelper output)
{
    /// <summary>In-memory disc for the hint readers (paths matched case-insensitively, like the real source).</summary>
    private sealed class MemorySource(Dictionary<string, byte[]> files) : IDiscFileSource
    {
        private byte[]? Get(string path) =>
            files.FirstOrDefault(kv => kv.Key.Equals(path, StringComparison.OrdinalIgnoreCase)).Value;

        public byte[]? ReadFile(string path, int maxBytes) => Get(path) is { } b && b.Length <= maxBytes ? b : null;

        public byte[]? ReadSector(string path, long sector) =>
            Get(path) is { } b && (sector + 1) * 2048 <= b.Length ? b[(int)(sector * 2048)..(int)((sector + 1) * 2048)] : null;

        public long? FileSize(string path) => Get(path)?.Length;

        public IReadOnlyList<string> ListFiles(string directory, bool recursive) => files.Keys
            .Where(k => k.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase)
                        && (recursive || !k[(directory.Length + 1)..].Contains('/')))
            .ToList();
    }

    // ---- DVD -----------------------------------------------------------------------------------

    private static void Put16(byte[] b, int at, int v) => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(at), (ushort)v);
    private static void Put32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at), v);

    /// <summary>A two-title DVD: title 1 (1:30:00, 12 chapters) and title 2 (2:05, 1 chapter) in title set 1.
    /// Its root menu has two buttons: "Play" opens a button-less menu whose post command jumps to
    /// title 1 (an intro before the feature), and "Extra" jumps straight to the set's title 2.</summary>
    private static Dictionary<string, byte[]> SyntheticDvd()
    {
        var vmg = new byte[2 * 2048];
        Encoding.ASCII.GetBytes("DVDVIDEO-VMG").CopyTo(vmg, 0);
        Put16(vmg, 0x3E, 1);  // one title set
        Put32(vmg, 0xC4, 1);  // TT_SRPT at sector 1
        Put16(vmg, 2048, 2);  // two titles
        int[][] entries = [[1, 12, 1, 1], [1, 1, 1, 2]]; // angles, chapters, title set, set title
        for (var i = 0; i < entries.Length; i++)
        {
            var e = 2048 + 8 + 12 * i;
            vmg[e + 1] = (byte)entries[i][0];
            Put16(vmg, e + 2, entries[i][1]);
            vmg[e + 6] = (byte)entries[i][2];
            vmg[e + 7] = (byte)entries[i][3];
        }

        var vts = new byte[5 * 2048];
        Encoding.ASCII.GetBytes("DVDVIDEO-VTS").CopyTo(vts, 0);
        Put32(vts, 0xC8, 1); // PTT_SRPT
        Put32(vts, 0xCC, 2); // PGCIT
        Put32(vts, 0xD0, 3); // VTSM_PGCI_UT
        Put32(vts, 0xDC, 4); // VTSM_VOBU_ADMAP

        // PTT_SRPT: title 1 → PGC 1, title 2 → PGC 2.
        Put16(vts, 2048, 2);
        Put32(vts, 2048 + 8, 16);
        Put32(vts, 2048 + 12, 20);
        Put16(vts, 2048 + 16, 1);
        Put16(vts, 2048 + 20, 2);

        // Title PGCIT: two chains with BCD playback times 01:30:00 and 00:02:05.
        const int pgcit = 2 * 2048;
        Put16(vts, pgcit, 2);
        Put32(vts, pgcit + 8 + 4, 0x100);
        Put32(vts, pgcit + 16 + 4, 0x300);
        vts[pgcit + 0x100 + 4] = 0x01; vts[pgcit + 0x100 + 5] = 0x30;
        vts[pgcit + 0x300 + 5] = 0x02; vts[pgcit + 0x300 + 6] = 0x05;

        // Menu PGCI_UT: one language unit → a PGCIT of two menus.
        const int ut = 3 * 2048;
        Put16(vts, ut, 1);
        Put32(vts, ut + 8 + 4, 16);
        const int menus = ut + 16;
        Put16(vts, menus, 2);
        vts[menus + 8] = 0x83; Put32(vts, menus + 8 + 4, 0x100);  // entry: root menu
        vts[menus + 16] = 0x00; Put32(vts, menus + 16 + 4, 0x300);
        var root = menus + 0x100;
        vts[root + 3] = 1;                       // one cell…
        Put16(vts, root + 0xE8, 0xF0);           // …at sectors 0-0
        var play = menus + 0x300;
        Put16(vts, play + 0xE4, 0xF0);           // command table: 0 pre, 1 post
        Put16(vts, play + 0xF0 + 2, 1);
        new byte[] { 0x30, 0x03, 0, 0, 0, 1, 0, 0 }.CopyTo(vts, play + 0xF0 + 8); // JumpVTS_TT 1

        Put32(vts, 4 * 2048, 7); // VOBU admap: one VOBU at sector 0

        // Menu VOB sector 0: a nav pack with two buttons.
        var vob = new byte[2048];
        vob[0x28] = 1; vob[0x29] = 0xBF;
        const int hli = 0x2D + 0x60;
        vob[hli + 1] = 1;
        vob[hli + 17] = 2;
        WriteButton(vob, hli + 46, 100, 50, 200, 80, [0x20, 0x04, 0, 0, 0, 0, 0, 2]);      // LinkPGCN 2
        WriteButton(vob, hli + 46 + 18, 100, 90, 200, 120, [0x30, 0x03, 0, 0, 0, 2, 0, 0]); // JumpVTS_TT 2

        return new()
        {
            ["VIDEO_TS/VIDEO_TS.IFO"] = vmg,
            ["VIDEO_TS/VTS_01_0.IFO"] = vts,
            ["VIDEO_TS/VTS_01_0.VOB"] = vob,
        };
    }

    private static void WriteButton(byte[] b, int at, int x1, int y1, int x2, int y2, byte[] cmd)
    {
        b[at] = (byte)(x1 >> 4);
        b[at + 1] = (byte)(((x1 & 15) << 4) | (x2 >> 8));
        b[at + 2] = (byte)x2;
        b[at + 3] = (byte)(y1 >> 4);
        b[at + 4] = (byte)(((y1 & 15) << 4) | (y2 >> 8));
        b[at + 5] = (byte)y2;
        cmd.CopyTo(b, at + 10);
    }

    [Fact]
    public void Dvd_title_table_carries_set_numbers_chapters_and_lengths()
    {
        var hints = DiscHintsReader.Read(new MemorySource(SyntheticDvd()), DiscMediaType.Dvd)!.Dvd!;

        Assert.Equal(
            [new DvdTitleEntry(1, 1, 1, 12, 1, 5400), new DvdTitleEntry(2, 1, 2, 1, 1, 125)],
            hints.Titles);
    }

    [Fact]
    public void Dvd_menu_buttons_resolve_direct_and_one_hop_jumps()
    {
        var hints = DiscHintsReader.Read(new MemorySource(SyntheticDvd()), DiscMediaType.Dvd)!.Dvd!;

        var root = Assert.Single(hints.Menus, m => m.Kind == "root");
        Assert.Equal("VTSM 1", root.Domain);
        Assert.Equal(2, root.Buttons.Count);
        Assert.Equal(new DvdButton(1, 1, 100, 50, 200, 80, new DvdAction(DvdActionKind.PlayTitle, 1, Pgc: 2)), root.Buttons[0]);
        Assert.Equal(new DvdAction(DvdActionKind.PlayTitle, 2), root.Buttons[1].Action);
        Assert.Single(hints.ButtonsPlaying(2));
    }

    [Fact]
    public void Dvd_without_a_valid_ifo_has_no_hints()
    {
        var files = SyntheticDvd();
        files["VIDEO_TS/VIDEO_TS.IFO"] = new byte[300];

        Assert.Null(DiscHintsReader.Read(new MemorySource(files), DiscMediaType.Dvd));
    }

    [Fact]
    public void Dvd_with_a_truncated_title_set_ifo_still_reads_the_title_table()
    {
        var files = SyntheticDvd();
        files["VIDEO_TS/VTS_01_0.IFO"] = files["VIDEO_TS/VTS_01_0.IFO"][..(2048 + 100)];

        var hints = DiscHintsReader.Read(new MemorySource(files), DiscMediaType.Dvd)!.Dvd!;

        Assert.Equal(2, hints.Titles.Count);
        Assert.Empty(hints.Menus);
    }

    [Theory]
    [InlineData("3002000000050000", "PlayTitle", 5, null)]   // JumpTT 5
    [InlineData("3005000300020000", "PlayTitle", 2, 3)]      // JumpVTS_PTT title 2, chapter 3
    [InlineData("2004000000000007", "OpenMenu", null, null)] // LinkPGCN 7
    [InlineData("3032000000050000", "Other", null, null)]    // conditional JumpTT
    [InlineData("510100800000000d", "Other", null, null)]    // SetSTN + link
    public void Decodes_vm_commands(string hex, string kind, int? title, int? chapter)
    {
        var titles = new[] { new DvdTitleEntry(5, 1, 1, 1, 1, null), new DvdTitleEntry(2, 1, 2, 4, 1, null) };

        var action = DvdNavigationReader.Decode(Convert.FromHexString(hex), titleSet: 1, titles);

        Assert.Equal(kind, action.Kind.ToString());
        Assert.Equal(title, action.Title);
        Assert.Equal(chapter, action.Chapter);
    }

    // ---- Blu-ray -------------------------------------------------------------------------------

    private static Dictionary<string, byte[]> SyntheticBluRay() => new()
    {
        ["BDMV/META/DL/bdmt_eng.xml"] = Encoding.UTF8.GetBytes("""
            <?xml version="1.0" encoding="utf-8"?>
            <disclib xmlns="urn:BDA:bdmv;disclib">
              <di:discinfo xmlns:di="urn:BDA:bdmv;discinfo">
                <di:title><di:name>The Test Movie</di:name><di:numSets>2</di:numSets><di:setNumber>1</di:setNumber></di:title>
                <di:description><di:thumbnail href="TEST_416.jpg" /><di:thumbnail href="TEST_640.jpg" /></di:description>
                <di:language>eng</di:language>
              </di:discinfo>
            </disclib>
            """),
        ["BDMV/META/DL/TEST_416.jpg"] = new byte[416],
        ["BDMV/META/DL/TEST_640.jpg"] = new byte[640],
        ["BDMV/JAR/00001/bluray_project.bin"] =
            [.. Encoding.ASCII.GetBytes("Test Movie FD"), 0, 1, .. Encoding.ASCII.GetBytes("SF_Trailer_01"), 0,
             .. Encoding.ASCII.GetBytes("entry-markEa)"), 2, .. Encoding.ASCII.GetBytes("eng_ACOM_"), 0,
             .. Encoding.ASCII.GetBytes("000000000000000000000000000001b5"), 0, .. Encoding.ASCII.GetBytes("SF_Trailer_01"), 0, 7, 9],
        ["BDMV/JAR/00001/resources.xml"] = Encoding.UTF8.GetBytes(
            """<molog><composite name="menu_1"><image name="test_bd_extras_n" x="0" y="0" /></composite></molog>"""),
        ["BDMV/JAR/00001/projectsettings.xml"] = Encoding.UTF8.GetBytes(
            "<Configuration><FEATURE_PL>800</FEATURE_PL><DEBUG_BUILD>0</DEBUG_BUILD></Configuration>"),
        ["BDMV/JAR/00001/menu_bg.png"] = [1],
        ["BDMV/JAR/00001.jar"] = Encoding.ASCII.GetBytes("Archived_String_Skipped"),
    };

    [Fact]
    public void BluRay_metadata_gives_title_set_position_and_jackets()
    {
        var bd = DiscHintsReader.Read(new MemorySource(SyntheticBluRay()), DiscMediaType.BluRay)!.BluRay!;

        Assert.Equal("The Test Movie", bd.Title);
        var entry = Assert.Single(bd.Metadata);
        Assert.Equal(("eng", 1, 2), (entry.Language, entry.SetNumber, entry.SetCount));
        Assert.Equal([new("BDMV/META/DL/TEST_416.jpg", 416), new BdmtThumbnail("BDMV/META/DL/TEST_640.jpg", 640)], entry.Thumbnails);
    }

    [Fact]
    public void BluRay_authoring_strings_are_deduped_and_noise_free()
    {
        var bd = DiscHintsReader.Read(new MemorySource(SyntheticBluRay()), DiscMediaType.BluRay)!.BluRay!;

        Assert.Equal(["Test Movie FD", "SF_Trailer_01", "eng_ACOM_", "FEATURE_PL=800", "DEBUG_BUILD=0", "menu_1"], bd.AuthoringStrings);
        Assert.Equal(["menu_bg", "test_bd_extras_n"], bd.MenuImageNames);
    }

    // ---- Live (opt-in) -------------------------------------------------------------------------

    /// <summary>Dumps the hints for real mounted discs. Opt-in: set RIPARR_HINTS_ROOTS (e.g. "D:\;E:\").</summary>
    [Fact]
    public void Live_mounted_discs()
    {
        var roots = Environment.GetEnvironmentVariable("RIPARR_HINTS_ROOTS");
        if (string.IsNullOrWhiteSpace(roots))
        {
            output.WriteLine("SKIPPED: set RIPARR_HINTS_ROOTS to dump real discs' hints.");
            return;
        }
        foreach (var root in roots.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var structure = DiscStructureReader.ReadFromRoot(root);
            output.WriteLine($"== {root}: {structure?.MediaType}");
            output.WriteLine(JsonSerializer.Serialize(structure?.Hints, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
