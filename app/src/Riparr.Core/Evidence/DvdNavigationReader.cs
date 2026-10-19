using System.Buffers.Binary;

namespace Riparr.Core.Evidence;

/// <summary>
/// Reads a DVD's navigation data — never its (possibly CSS-scrambled) video: the title table from
/// <c>VIDEO_TS.IFO</c>, each title set's menu program chains from <c>VTS_nn_0.IFO</c>, and the menu
/// buttons from the navigation packs at the start of each menu VOBU (nav packs are never scrambled).
/// Each button's 8-byte VM command is decoded when it's a direct jump; register-driven navigation is
/// left as <see cref="DvdActionKind.Other"/> (a mini DVD-VM could resolve more later).
///
/// Layouts follow the DVD-Video spec as implemented by libdvdread/libdvdnav (ifo_types.h, vmcmd.c,
/// nav_types.h). Every read is bounds-checked: a truncated or odd IFO yields fewer hints, never an exception.
/// </summary>
public static class DvdNavigationReader
{
    private const int Sector = 2048;
    private const int MaxIfoBytes = 4 * 1024 * 1024;

    /// <summary>VOBUs probed per menu cell for button highlight info.</summary>
    private const int VobusPerCell = 12;

    public static DvdHints? Read(IDiscFileSource source)
    {
        var vmg = source.ReadFile("VIDEO_TS/VIDEO_TS.IFO", MaxIfoBytes);
        if (vmg is null || !HasId(vmg, "DVDVIDEO-VMG")) return null;

        var titles = ReadTitleTable(vmg);
        var menus = new List<DvdMenu>();

        // The disc-level menu (title menu) lives in VIDEO_TS.IFO/VOB.
        menus.AddRange(ReadMenus(source, vmg, "VMGM", "VIDEO_TS/VIDEO_TS.VOB", titleSet: null, titles));

        var titleSets = U16(vmg, 0x3E) ?? 0;
        var durations = new Dictionary<(int Set, int SetTitle), int?>();
        for (var vts = 1; vts <= titleSets; vts++)
        {
            var ifo = source.ReadFile($"VIDEO_TS/VTS_{vts:00}_0.IFO", MaxIfoBytes);
            if (ifo is null || !HasId(ifo, "DVDVIDEO-VTS")) continue;

            foreach (var (setTitle, seconds) in ReadTitleDurations(ifo))
                durations[(vts, setTitle)] = seconds;
            menus.AddRange(ReadMenus(source, ifo, $"VTSM {vts}", $"VIDEO_TS/VTS_{vts:00}_0.VOB", vts, titles));
        }

        titles = titles.Select(t => t with { Seconds = durations.GetValueOrDefault((t.TitleSet, t.TitleSetTitle)) }).ToList();
        return new DvdHints(titles, menus, ReadRegions(vmg), ReadRatingCountries(vmg));
    }

    /// <summary>PTL_MAIT (VMGI 0xCC): the countries the disc carries parental-rating levels for — a header
    /// (country count u16, title-set count u16, end byte u32), then 8-byte entries starting with the ISO 3166
    /// country code as two ASCII letters. Null when the disc has no table (many don't).</summary>
    internal static IReadOnlyList<string>? ReadRatingCountries(byte[] vmg)
    {
        if (SectorOffset(vmg, 0xCC) is not int table || U16(vmg, table) is not int count || count is 0 or > 64) return null;
        var countries = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var at = table + 8 + i * 8;
            if (at + 2 > vmg.Length) break;
            var code = System.Text.Encoding.ASCII.GetString(vmg, at, 2);
            if (code.All(char.IsAsciiLetterUpper) && !countries.Contains(code)) countries.Add(code);
        }
        return countries.Count > 0 ? countries : null;
    }

    /// <summary>VMG_CAT (VMGI 0x22, u32): its second byte is the region mask, one bit per region 1-8, and a
    /// set bit means the disc does <em>not</em> play there.</summary>
    internal static IReadOnlyList<int>? ReadRegions(byte[] vmg)
    {
        if (vmg.Length <= 0x23) return null;
        var mask = vmg[0x23];
        return [.. Enumerable.Range(1, 8).Where(region => (mask & (1 << (region - 1))) == 0)];
    }

    // ---- Title table ---------------------------------------------------------------------------

    /// <summary>TT_SRPT (VMGI 0xC4): 12-byte entries — playback type, angles, chapters (u16),
    /// parental mask (u16), title set number, title number within the set, start sector (u32).</summary>
    internal static List<DvdTitleEntry> ReadTitleTable(byte[] vmg)
    {
        var titles = new List<DvdTitleEntry>();
        if (SectorOffset(vmg, 0xC4) is not int table || U16(vmg, table) is not int count) return titles;

        for (var i = 0; i < count; i++)
        {
            var e = table + 8 + 12 * i;
            if (e + 12 > vmg.Length) break;
            titles.Add(new DvdTitleEntry(
                Title: i + 1,
                TitleSet: vmg[e + 6],
                TitleSetTitle: vmg[e + 7],
                Chapters: BinaryPrimitives.ReadUInt16BigEndian(vmg.AsSpan(e + 2)),
                Angles: vmg[e + 1],
                Seconds: null));
        }
        return titles;
    }

    /// <summary>Each title-set title's length: VTS_PTT_SRPT gives the title's first program chain,
    /// whose header carries the playback time (BCD hh:mm:ss:ff).</summary>
    private static IEnumerable<(int SetTitle, int? Seconds)> ReadTitleDurations(byte[] ifo)
    {
        if (SectorOffset(ifo, 0xC8) is not int ptt || SectorOffset(ifo, 0xCC) is not int pgcit) yield break;
        var chains = ReadPgcTable(ifo, pgcit);
        var count = U16(ifo, ptt) ?? 0;
        for (var t = 0; t < count; t++)
        {
            if (U32(ifo, ptt + 8 + 4 * t) is not uint offset) yield break;
            var firstPgc = U16(ifo, ptt + (int)offset);
            var chain = firstPgc is int n ? chains.FirstOrDefault(c => c.Number == n) : null;
            yield return (t + 1, chain is null ? null : PlaybackSeconds(ifo, chain.Offset));
        }
    }

    // ---- Menus ---------------------------------------------------------------------------------

    private sealed record Pgc(int Number, byte EntryId, int Offset);

    private static IEnumerable<DvdMenu> ReadMenus(
        IDiscFileSource source, byte[] ifo, string domain, string vobPath, int? titleSet, IReadOnlyList<DvdTitleEntry> titles)
    {
        // PGCI_UT (VMGI 0xC8 / VTSI 0xD0): language units, each pointing at a PGC table. Menus are
        // usually identical across languages, so the first unit is enough.
        var utPointer = titleSet is null ? 0xC8 : 0xD0;
        if (SectorOffset(ifo, utPointer) is not int ut || U16(ifo, ut) is not > 0) return [];
        if (U32(ifo, ut + 8 + 4) is not uint luStart) return [];
        var chains = ReadPgcTable(ifo, ut + (int)luStart);
        if (chains.Count == 0) return [];

        var vobus = ReadVobuMap(ifo) ?? [];
        var menus = chains.Select(c => (Pgc: c, Buttons: ReadButtons(source, ifo, c, vobPath, vobus, titleSet, titles))).ToList();

        // One hop: a button that opens a button-less menu whose commands make exactly one direct title
        // jump (an intro clip before the feature, a "play all" dispatcher) plays that title.
        var playsVia = chains.ToDictionary(c => c.Number, c => SingleDirectJump(ifo, c, titleSet, titles));
        return menus.Select(m => new DvdMenu(domain, m.Pgc.Number, MenuKind(m.Pgc.EntryId),
            m.Buttons.Select(b => b.Action is { Kind: DvdActionKind.OpenMenu, Pgc: int target }
                                  && !menus.Any(o => o.Pgc.Number == target && o.Buttons.Count > 0)
                                  && playsVia.GetValueOrDefault(target) is { } via
                ? b with { Action = via with { Pgc = target } }
                : b).ToList()));
    }

    private static List<Pgc> ReadPgcTable(byte[] ifo, int table)
    {
        var result = new List<Pgc>();
        if (U16(ifo, table) is not int count) return result;
        for (var i = 0; i < count; i++)
        {
            var e = table + 8 + 8 * i;
            if (e + 8 > ifo.Length || U32(ifo, e + 4) is not uint offset) break;
            var pgc = table + (int)offset;
            if (pgc + 0xEC > ifo.Length) continue;
            result.Add(new Pgc(i + 1, ifo[e], pgc));
        }
        return result;
    }

    private static string? MenuKind(byte entryId) => (entryId & 0x80) == 0 ? null : (entryId & 0x0F) switch
    {
        2 => "title",
        3 => "root",
        4 => "subtitle",
        5 => "audio",
        6 => "angle",
        7 => "chapter",
        _ => null,
    };

    /// <summary>VOBU address map (VMGI/VTSI 0xDC): sector of every VOBU in the menu VOBS.</summary>
    private static List<uint>? ReadVobuMap(byte[] ifo)
    {
        if (SectorOffset(ifo, 0xDC) is not int map || U32(ifo, map) is not uint lastByte) return null;
        var count = (int)Math.Min((lastByte - 3) / 4, (uint)((ifo.Length - map - 4) / 4));
        var vobus = new List<uint>(Math.Max(0, count));
        for (var i = 0; i < count; i++) vobus.Add(BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(map + 4 + 4 * i)));
        return vobus;
    }

    private static List<DvdButton> ReadButtons(
        IDiscFileSource source, byte[] ifo, Pgc pgc, string vobPath, List<uint> vobus,
        int? titleSet, IReadOnlyList<DvdTitleEntry> titles)
    {
        var buttons = new List<DvdButton>();
        // Motion menus repeat the same highlight info in every cell: keep one copy of each button.
        var seen = new HashSet<(int Number, int X1, int Y1, string Command)>();
        var cells = ReadCells(ifo, pgc.Offset);
        for (var c = 0; c < cells.Count; c++)
        {
            var (first, last) = cells[c];
            // Highlight info usually appears in the cell's first VOBU; still menus may take a few.
            foreach (var vobu in vobus.Where(v => v >= first && v <= last).Take(VobusPerCell))
            {
                var sector = source.ReadSector(vobPath, vobu);
                if (sector is null) break;
                var found = ParseNavPackButtons(sector);
                if (found.Count == 0) continue;
                foreach (var (number, x1, y1, x2, y2, cmd) in found)
                {
                    if (!seen.Add((number, x1, y1, Convert.ToHexString(cmd)))) continue;
                    buttons.Add(new DvdButton(c + 1, number, x1, y1, x2, y2, Decode(cmd, titleSet, titles)));
                }
                break;
            }
        }
        return buttons;
    }

    /// <summary>Cell playback table: 24-byte entries, first sector at +8, last sector at +20.</summary>
    private static List<(uint First, uint Last)> ReadCells(byte[] ifo, int pgc)
    {
        var cells = new List<(uint, uint)>();
        var count = ifo[pgc + 3];
        if (U16(ifo, pgc + 0xE8) is not int table || table == 0) return cells;
        for (var i = 0; i < count; i++)
        {
            var e = pgc + table + 24 * i;
            if (U32(ifo, e + 8) is uint first && U32(ifo, e + 20) is uint last) cells.Add((first, last));
        }
        return cells;
    }

    /// <summary>
    /// Buttons from a navigation pack's PCI highlight info. Nav pack: pack header (14) + system header
    /// (24) + PCI PES at 0x26 (00 00 01 BF, length, substream 0x00), PCI data at 0x2D. HLI starts at PCI
    /// +0x60: status (u16, low 2 bits; 0 = none), …, button count at +17, button table at +46, 18 bytes
    /// per button (packed 10-bit coordinates, 4 neighbour bytes, 8-byte command).
    /// </summary>
    internal static List<(int Number, int X1, int Y1, int X2, int Y2, byte[] Command)> ParseNavPackButtons(byte[] sector)
    {
        var result = new List<(int, int, int, int, int, byte[])>();
        if (sector.Length < Sector
            || sector[0x26] != 0 || sector[0x27] != 0 || sector[0x28] != 1 || sector[0x29] != 0xBF || sector[0x2C] != 0)
            return result;

        const int hli = 0x2D + 0x60;
        if ((sector[hli + 1] & 3) == 0) return result;
        var count = Math.Min((int)sector[hli + 17], 36);
        for (var i = 0; i < count; i++)
        {
            var b = hli + 46 + 18 * i;
            if (b + 18 > sector.Length) break;
            var x1 = ((sector[b] & 0x3F) << 4) | (sector[b + 1] >> 4);
            var x2 = ((sector[b + 1] & 0x03) << 8) | sector[b + 2];
            var y1 = ((sector[b + 3] & 0x3F) << 4) | (sector[b + 4] >> 4);
            var y2 = ((sector[b + 4] & 0x03) << 8) | sector[b + 5];
            result.Add((i + 1, x1, y1, x2, y2, sector[(b + 10)..(b + 18)]));
        }
        return result;
    }

    /// <summary>The one direct title jump among a program chain's pre/post commands, if there's exactly one.</summary>
    private static DvdAction? SingleDirectJump(byte[] ifo, Pgc pgc, int? titleSet, IReadOnlyList<DvdTitleEntry> titles)
    {
        if (U16(ifo, pgc.Offset + 0xE4) is not int table || table == 0) return null;
        var t = pgc.Offset + table;
        if (U16(ifo, t) is not int pre || U16(ifo, t + 2) is not int post) return null;
        var jumps = new List<DvdAction>();
        for (var i = 0; i < pre + post; i++)
        {
            var c = t + 8 + 8 * i;
            if (c + 8 > ifo.Length) break;
            if (Decode(ifo[c..(c + 8)], titleSet, titles) is { Kind: DvdActionKind.PlayTitle } jump) jumps.Add(jump);
        }
        return jumps.Count == 1 ? jumps[0] : null;
    }

    // ---- VM commands ---------------------------------------------------------------------------

    /// <summary>
    /// Decode a button/PGC command. Only unconditional type-1 commands are resolved (byte 0 bits 7-5 =
    /// 001, compare op in byte 1 bits 6-4 = 0): Jump/Call when byte 0 bit 4 is set — JumpTT (sub 2,
    /// title in byte 5), JumpVTS_TT (sub 3), JumpVTS_PTT (sub 5, chapter in bytes 2-3) — and LinkPGCN
    /// (sub 4, program chain in bytes 6-7) otherwise.
    /// </summary>
    internal static DvdAction Decode(byte[] cmd, int? titleSet, IReadOnlyList<DvdTitleEntry> titles)
    {
        var other = new DvdAction(DvdActionKind.Other, Command: Convert.ToHexString(cmd));
        if (cmd.Length != 8 || cmd[0] >> 5 != 1 || (cmd[1] & 0x70) != 0) return other;

        var sub = cmd[1] & 0x0F;
        if ((cmd[0] & 0x10) == 0)
        {
            return sub == 4
                ? new DvdAction(DvdActionKind.OpenMenu, Pgc: ((cmd[6] & 0x7F) << 8) | cmd[7])
                : other;
        }

        var ttn = cmd[5] & 0x7F;
        int? chapter = sub == 5 ? ((cmd[2] & 0x03) << 8) | cmd[3] : null;
        int? title = sub switch
        {
            2 => ttn,
            // VTS-relative: map the title set's own title number to the disc-wide one.
            3 or 5 when titleSet is int vts => titles.FirstOrDefault(t => t.TitleSet == vts && t.TitleSetTitle == ttn)?.Title,
            _ => null,
        };
        return title is int tt ? new DvdAction(DvdActionKind.PlayTitle, tt, chapter) : other;
    }

    // ---- Bytes ---------------------------------------------------------------------------------

    private static bool HasId(byte[] ifo, string id) =>
        ifo.Length >= 0x100 && System.Text.Encoding.ASCII.GetString(ifo, 0, 12) == id;

    private static int? PlaybackSeconds(byte[] ifo, int pgc)
    {
        static int Bcd(byte b) => (b >> 4) * 10 + (b & 0x0F);
        return Bcd(ifo[pgc + 4]) * 3600 + Bcd(ifo[pgc + 5]) * 60 + Bcd(ifo[pgc + 6]);
    }

    /// <summary>A sector pointer (u32 at <paramref name="at"/>) as a byte offset, when it lands inside the file.</summary>
    private static int? SectorOffset(byte[] data, int at) =>
        U32(data, at) is uint sector && sector > 0 && sector * (long)Sector < data.Length ? (int)(sector * Sector) : null;

    private static int? U16(byte[] data, int at) =>
        at >= 0 && at + 2 <= data.Length ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at)) : null;

    private static uint? U32(byte[] data, int at) =>
        at >= 0 && at + 4 <= data.Length ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at)) : null;
}
