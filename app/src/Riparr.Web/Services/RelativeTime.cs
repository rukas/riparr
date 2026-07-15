namespace Riparr.Web.Services;

/// <summary>Compact "how long ago" labels for list views ("just now", "3h ago", "2d ago").</summary>
public static class RelativeTime
{
    public static string Ago(DateTimeOffset moment)
    {
        var delta = DateTimeOffset.UtcNow - moment;
        if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;

        return delta.TotalSeconds switch
        {
            < 60 => "just now",
            < 3600 => $"{(int)delta.TotalMinutes}m ago",
            < 86400 => $"{(int)delta.TotalHours}h ago",
            < 86400 * 30 => $"{(int)delta.TotalDays}d ago",
            _ => moment.LocalDateTime.ToString("yyyy-MM-dd"),
        };
    }
}
