namespace Ripper.Core.Models;

/// <summary>
/// A live rip-progress snapshot. The fields map to MakeMKV's <c>--robot --progress</c> stream
/// (current-title and total bars plus the current operation title). The parser that produces these
/// from <c>PRGV/PRGC/PRGT</c> lines is built in Session 10.
/// </summary>
public sealed record RipProgress(int CurrentTitlePercent, int OverallPercent, string CurrentOp);
