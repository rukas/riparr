using Riparr.Core.Releases;

namespace Riparr.Web.Services;

/// <summary>Shared confirmation copy for removing a release, so the Rips list and the contribution rows
/// explain the same action with identical wording. Two cases: the files are safe in the library (record-only
/// removal) versus still only in staging (the ripped files are deleted with the record).</summary>
public static class ReleasePrompts
{
    /// <summary>A release whose files already live in the library (identified rips, or an already-promoted
    /// contribution): removing only clears the Rips-list entry.</summary>
    public static string RemoveKeepingLibrary(Release release) =>
        $"Remove \"{release.DisplayName}\" from Riparr?\n\n"
        + "This only clears it from your Rips list — your library files are kept.";

    /// <summary>A release whose ripped files are still only in the staging area: discarding it deletes them
    /// too.</summary>
    public static string DeleteWithStagedFiles(Release release) =>
        $"Delete \"{release.DisplayName}\"?\n\n"
        + "This removes it from Riparr and deletes its ripped files from the staging folder. This can't be undone.";
}
