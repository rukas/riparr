using System.Text.RegularExpressions;
using Riparr.Core.Models;

namespace Riparr.Core.Parsing;

/// <summary>
/// Converts MakeMKV's <c>--robot --progress=-same</c> stream into <see cref="RipProgress"/>
/// snapshots. The relevant lines are:
/// <list type="bullet">
/// <item><c>PRGC:code,id,"name"</c> - the current operation title (e.g. "Saving to MKV file").</item>
/// <item><c>PRGT:code,id,"name"</c> - the total/overall operation title.</item>
/// <item><c>PRGV:current,total,max</c> - progress values; <c>current</c>/<c>total</c> are out of <c>max</c>.</item>
/// </list>
/// Stateful: feed lines in order; each recognized line returns an updated snapshot, others return null.
/// </summary>
public sealed partial class MakeMkvProgressParser
{
    private string _currentOp = "";
    private string _totalOp = "";
    private int _currentTitlePercent;
    private int _overallPercent;

    public RipProgress? ProcessLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        line = line.Trim();

        var c = Prgc().Match(line);
        if (c.Success)
        {
            _currentOp = c.Groups[3].Value;
            return Snapshot();
        }

        var t = Prgt().Match(line);
        if (t.Success)
        {
            _totalOp = t.Groups[3].Value;
            _overallPercent = 0; // a new phase starts its own total bar
            return Snapshot();
        }

        var v = Prgv().Match(line);
        if (v.Success)
        {
            var max = long.Parse(v.Groups[3].Value);
            if (max > 0)
            {
                _currentTitlePercent = Percent(long.Parse(v.Groups[1].Value), max);
                _overallPercent = Percent(long.Parse(v.Groups[2].Value), max);
            }
            return Snapshot();
        }

        return null;
    }

    private RipProgress Snapshot() => new(_currentTitlePercent, _overallPercent, _currentOp, _totalOp);

    private static int Percent(long value, long max) => (int)Math.Clamp(value * 100 / max, 0, 100);

    [GeneratedRegex(@"^PRGV:(\d+),(\d+),(\d+)")]
    private static partial Regex Prgv();

    [GeneratedRegex(@"^PRGC:(\d+),(\d+),""(.*)""")]
    private static partial Regex Prgc();

    [GeneratedRegex(@"^PRGT:(\d+),(\d+),""(.*)""")]
    private static partial Regex Prgt();
}
