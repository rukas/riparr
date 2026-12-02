namespace Riparr.Agent;

/// <summary>
/// The window's colours, light or dark to follow Windows (<see cref="Application.SetColorMode"/> in Program).
/// Stock controls take the system colours; these are for what the window paints itself.
/// </summary>
internal static class Theme
{
    private static bool Dark => Application.IsDarkModeEnabled;

    /// <summary>The header strip and the tab pages.</summary>
    public static Color Surface => Dark ? Color.FromArgb(42, 42, 47) : Color.White;
    public static Color Border => Dark ? Color.FromArgb(61, 61, 68) : Color.FromArgb(227, 227, 234);
    public static Color Text => Dark ? Color.FromArgb(240, 240, 243) : Color.FromArgb(27, 27, 31);
    public static Color Muted => Dark ? Color.FromArgb(181, 181, 191) : Color.FromArgb(95, 95, 107);

    /// <summary>Accent text (section headings, "Ready to review"), readable on <see cref="Surface"/>.</summary>
    public static Color AccentText => Dark ? Color.FromArgb(196, 181, 253) : Color.FromArgb(91, 63, 217);
    /// <summary>The primary button and rip progress.</summary>
    public static Color Accent => Dark ? Color.FromArgb(139, 109, 255) : RiparrMark.Violet;
    public static Color Upload => Dark ? Color.FromArgb(52, 194, 122) : Color.FromArgb(31, 143, 87);
    public static Color Track => Dark ? Color.FromArgb(58, 53, 80) : Color.FromArgb(230, 227, 245);
    public static Color Good => Dark ? Color.FromArgb(52, 194, 122) : Color.FromArgb(31, 122, 74);
    public static Color Warn => Dark ? Color.FromArgb(224, 164, 58) : Color.FromArgb(166, 104, 0);
    public static Color Bad => Dark ? Color.FromArgb(255, 120, 120) : Color.Firebrick;
    public static Color Used => Dark ? Color.FromArgb(110, 110, 124) : Color.FromArgb(138, 138, 153);
}
