namespace Riparr.Core.Models;

/// <summary>
/// A live rip-progress snapshot. The fields map to MakeMKV's <c>--robot --progress</c> stream
/// (current-title and total bars plus the current operation title). The parser that produces these
/// from <c>PRGV/PRGC/PRGT</c> lines is <see cref="Parsing.MakeMkvProgressParser"/>.
/// <see cref="TotalOp"/> names the phase the total bar belongs to: a run opens the disc first (its own
/// 0–100%) and only then saves ("Saving all titles to MKV files").
/// </summary>
public sealed record RipProgress(int CurrentTitlePercent, int OverallPercent, string CurrentOp, string TotalOp = "")
{
    /// <summary>
    /// The total bar is the save, not the disc scan before it. MakeMKV's scan phases ("Opening Blu-ray disc",
    /// "Scanning CD-ROM devices", …) are recognized in English only, so another UI language shows them as before.
    /// </summary>
    public bool IsSaving => !(TotalOp.StartsWith("Opening ", StringComparison.Ordinal)
                              || TotalOp.StartsWith("Scanning ", StringComparison.Ordinal)
                              || TotalOp.StartsWith("Processing ", StringComparison.Ordinal));
}
