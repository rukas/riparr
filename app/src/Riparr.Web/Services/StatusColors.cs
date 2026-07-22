using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Web.Services;

/// <summary>Bootstrap contextual-tone names for the rip status enums, shared by every component that
/// renders a status badge (the Rips list, the shared <c>ReleaseDetails</c> breakdown) so retuning a tone
/// lands in one place instead of drifting between copies.</summary>
public static class StatusColors
{
    public static string ForJob(RipJobStatus s) => s switch
    {
        RipJobStatus.Completed => "success",
        RipJobStatus.Failed => "danger",
        RipJobStatus.Running => "info",
        RipJobStatus.Canceled => "secondary",
        _ => "secondary",
    };

    public static string ForDisc(RipDiscState s) => s switch
    {
        RipDiscState.Ripped => "success",
        RipDiscState.Ripping => "info",
        RipDiscState.Failed => "danger",
        RipDiscState.Partial => "warning",
        _ => "secondary",
    };
}
