using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Riparr.Agent;

/// <summary>
/// Riparr's logo drawn with GDI+, matching <c>wwwroot/logo.svg</c> and <c>favicon.svg</c> in Riparr.Web: an open
/// disc ring with an arrow breaking out through the gap. <see cref="DrawTile"/> is the favicon (white mark on a
/// rounded square) and <see cref="DrawMark"/> the bare two-tone mark. Both are laid out on the SVGs' 64-unit grid.
/// </summary>
internal static class RiparrMark
{
    public static readonly Color Violet = Color.FromArgb(124, 92, 255);
    public static readonly Color Lilac = Color.FromArgb(167, 139, 250);

    /// <summary>The favicon: the mark in white on a rounded square of <paramref name="fill"/>.</summary>
    public static void DrawTile(Graphics g, RectangleF bounds, Color fill)
    {
        var k = bounds.Width / 64f;
        using var state = new Scaled(g, bounds, k);
        using (var tile = RoundedSquare(64, 14))
        using (var brush = new SolidBrush(fill))
            g.FillPath(brush, tile);
        // favicon.svg: M46.5 18.5 A19 19 0 1 0 46.5 45.5, so a radius-19 ring centred on (33.13, 32).
        using var pen = Stroke(Color.White, 5.5f);
        g.DrawArc(pen, 33.13f - 19, 32 - 19, 38, 38, -45.3f, -269.4f);
        g.DrawLine(pen, 23, 32, 48, 32);
        g.DrawLines(pen, [new PointF(40, 23), new PointF(49, 32), new PointF(40, 41)]);
    }

    /// <summary>The bare mark: a violet ring and a lilac arrow (or both in <paramref name="ring"/>/<paramref name="arrow"/>).</summary>
    public static void DrawMark(Graphics g, RectangleF bounds, Color? ring = null, Color? arrow = null)
    {
        var k = bounds.Width / 64f;
        using var state = new Scaled(g, bounds, k);
        // logo.svg: M48 16 A22 22 0 1 0 48 48, so a radius-22 ring centred on (32.9, 32).
        using (var pen = Stroke(ring ?? Violet, 6))
            g.DrawArc(pen, 32.9f - 22, 32 - 22, 44, 44, -46.7f, -266.6f);
        using (var pen = Stroke(arrow ?? Lilac, 6))
        {
            g.DrawLine(pen, 21, 32, 50, 32);
            g.DrawLines(pen, [new PointF(41, 22), new PointF(51, 32), new PointF(41, 42)]);
        }
    }

    /// <summary>A square bitmap of the tile, for icons.</summary>
    public static Bitmap TileBitmap(int size, Color fill)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.Transparent);
        DrawTile(g, new RectangleF(0, 0, size, size), fill);
        return bitmap;
    }

    /// <summary>The tile as an <see cref="Icon"/> (for the tray, coloured by the agent's state).</summary>
    public static Icon TileIcon(int size, Color fill)
    {
        using var bitmap = TileBitmap(size, fill);
        var handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    /// <summary>The app's own icon (the violet tile), embedded from <c>riparr.ico</c>.</summary>
    public static Icon AppIcon()
    {
        using var stream = typeof(RiparrMark).Assembly.GetManifestResourceStream("Riparr.Agent.riparr.ico");
        return stream is null ? TileIcon(32, Violet) : new Icon(stream);
    }

    private static Pen Stroke(Color color, float width) => new(color, width)
    {
        StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round,
    };

    private static GraphicsPath RoundedSquare(float size, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(0, 0, d, d, 180, 90);
        path.AddArc(size - d, 0, d, d, 270, 90);
        path.AddArc(size - d, size - d, d, d, 0, 90);
        path.AddArc(0, size - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // Draws in the SVG's 64-unit space inside bounds, antialiased, then puts the Graphics back as it was.
    private readonly struct Scaled : IDisposable
    {
        private readonly Graphics _g;
        private readonly GraphicsState _saved;

        public Scaled(Graphics g, RectangleF bounds, float k)
        {
            _g = g;
            _saved = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TranslateTransform(bounds.X, bounds.Y);
            g.ScaleTransform(k, k);
        }

        public void Dispose() => _g.Restore(_saved);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);
}

/// <summary>The bare logo mark as a control, for the window's header.</summary>
internal sealed class LogoMark : Control
{
    public LogoMark()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var side = Math.Min(ClientSize.Width, ClientSize.Height);
        RiparrMark.DrawMark(e.Graphics, new RectangleF((ClientSize.Width - side) / 2f, (ClientSize.Height - side) / 2f, side, side),
            Application.IsDarkModeEnabled ? Color.FromArgb(139, 109, 255) : RiparrMark.Violet,
            Application.IsDarkModeEnabled ? Color.FromArgb(196, 181, 253) : RiparrMark.Lilac);
    }
}
