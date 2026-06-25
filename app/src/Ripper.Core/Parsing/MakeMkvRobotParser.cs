using System.Text.RegularExpressions;
using Ripper.Core.Models;

namespace Ripper.Core.Parsing;

/// <summary>
/// Parses MakeMKV's robot-mode output (<c>makemkvcon --robot info</c>) into a <see cref="DiscInfo"/>.
/// Direct port of <c>Parse-MakeMKVOutput</c> (Rip-Disc.ps1 593-711): handles CINFO (disc), TINFO
/// (per-title fields) and MSG (notable messages). Each line is trimmed and matched independently,
/// so a malformed line with no recognized prefix is simply ignored.
/// </summary>
public static partial class MakeMkvRobotParser
{
    public static DiscInfo Parse(string output)
    {
        var discInfo = new DiscInfo();
        var seenErrors = new HashSet<string>();

        foreach (var rawLine in (output ?? "").Split('\n'))
        {
            var line = rawLine.Trim();

            // MSG:Code,Flags,Count,"Message",...
            // Treat codes 2000-4999 as potential issues (2xxx hardware/OS, 3xxx content/AACS, 4xxx app).
            var msg = MsgLine().Match(line);
            if (msg.Success)
            {
                var code = int.Parse(msg.Groups[1].Value);
                var text = msg.Groups[2].Value;
                if (code >= 2000 && code < 5000 && seenErrors.Add(text))
                {
                    discInfo.Errors.Add($"{code} - {text}");
                }
            }

            // Generic TINFO check to ensure the title object exists before any field assignment.
            var tinfo = TinfoLine().Match(line);
            if (tinfo.Success)
            {
                var tIndex = int.Parse(tinfo.Groups[1].Value);
                while (discInfo.Titles.Count <= tIndex)
                {
                    discInfo.Titles.Add(new LocalTitle { Index = discInfo.Titles.Count });
                }
            }

            // CINFO:2,0,"Disc_Name"
            var cName = DiscName().Match(line);
            if (cName.Success) discInfo.Name = cName.Groups[1].Value;

            // TINFO:idx,2,0,"Title_Name"
            var tName = TitleName().Match(line);
            if (tName.Success) discInfo.Titles[int.Parse(tName.Groups[1].Value)].Name = tName.Groups[2].Value;

            // TINFO:idx,9,0,"Duration"
            var duration = TitleDuration().Match(line);
            if (duration.Success) discInfo.Titles[int.Parse(duration.Groups[1].Value)].Duration = duration.Groups[2].Value;

            // TINFO code 11 = size in bytes (NOT code 10, which is the human-readable string).
            var size = TitleSize().Match(line);
            if (size.Success) discInfo.Titles[int.Parse(size.Groups[1].Value)].Size = long.Parse(size.Groups[2].Value);

            // TINFO:idx,10,0,"65.7 GB" (human-readable display size)
            var displaySize = TitleDisplaySize().Match(line);
            if (displaySize.Success) discInfo.Titles[int.Parse(displaySize.Groups[1].Value)].DisplaySize = displaySize.Groups[2].Value;

            // TINFO:idx,8,0,"Chapters"
            var chapters = TitleChapters().Match(line);
            if (chapters.Success) discInfo.Titles[int.Parse(chapters.Groups[1].Value)].Chapters = int.Parse(chapters.Groups[2].Value);

            // TINFO:idx,16,0,"SourceFileName" (e.g. 00001.mpls)
            var sourceFile = TitleSourceFile().Match(line);
            if (sourceFile.Success) discInfo.Titles[int.Parse(sourceFile.Groups[1].Value)].SourceFile = sourceFile.Groups[2].Value;

            // TINFO:idx,30,0,"SourceDescription"
            var sourceDescription = TitleSourceDescription().Match(line);
            if (sourceDescription.Success) discInfo.Titles[int.Parse(sourceDescription.Groups[1].Value)].SourceDescription = sourceDescription.Groups[2].Value;

            // TINFO:idx,33,0,"SegmentMap"
            var segmentMap = TitleSegmentMap().Match(line);
            if (segmentMap.Success) discInfo.Titles[int.Parse(segmentMap.Groups[1].Value)].SegmentMap = segmentMap.Groups[2].Value;
        }

        return discInfo;
    }

    [GeneratedRegex(@"^MSG:(\d+),\d+,\d+,""([^""]*)""")]
    private static partial Regex MsgLine();

    [GeneratedRegex(@"^TINFO:(\d+),")]
    private static partial Regex TinfoLine();

    [GeneratedRegex(@"^CINFO:2,0,""(.+)""")]
    private static partial Regex DiscName();

    [GeneratedRegex(@"^TINFO:(\d+),2,0,""(.+)""")]
    private static partial Regex TitleName();

    [GeneratedRegex(@"^TINFO:(\d+),9,0,""(.+)""")]
    private static partial Regex TitleDuration();

    [GeneratedRegex(@"^TINFO:(\d+),11,0,""(\d+)""")]
    private static partial Regex TitleSize();

    [GeneratedRegex(@"^TINFO:(\d+),10,0,""(.+)""")]
    private static partial Regex TitleDisplaySize();

    [GeneratedRegex(@"^TINFO:(\d+),8,0,""(\d+)""")]
    private static partial Regex TitleChapters();

    [GeneratedRegex(@"^TINFO:(\d+),16,0,""(.+)""")]
    private static partial Regex TitleSourceFile();

    [GeneratedRegex(@"^TINFO:(\d+),30,0,""(.+)""")]
    private static partial Regex TitleSourceDescription();

    [GeneratedRegex(@"^TINFO:(\d+),33,0,""(.+)""")]
    private static partial Regex TitleSegmentMap();
}
