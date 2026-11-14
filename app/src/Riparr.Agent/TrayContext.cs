using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Riparr.Agent.Core;

namespace Riparr.Agent;

/// <summary>
/// The agent's tray icon: a disc coloured by state (grey offline or not set up, violet connected, green busy,
/// amber refused), a tooltip with what's happening, and a menu: Open, Open Riparr, Start with Windows, Quit.
/// Closing the window leaves the agent running here.
/// </summary>
public sealed class TrayContext : ApplicationContext
{
    private readonly AgentController _controller;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _startWithWindows;
    private readonly System.Windows.Forms.Timer _refresh;
    private readonly Dictionary<Color, Icon> _icons = [];
    private MainForm? _window;

    public TrayContext(AgentController controller, bool showWindow)
    {
        _controller = controller;
        _startWithWindows = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartWithWindows())
        {
            Checked = StartWithWindows.IsOn,
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowWindow());
        menu.Items.Add("Open Riparr", null, (_, _) => OpenRiparr(_controller.Settings.ServerUrl));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_startWithWindows);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());

        _icon = new NotifyIcon
        {
            ContextMenuStrip = menu,
            Visible = true,
            Text = "Riparr Agent",
            Icon = IconFor(Palette.Offline),
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowWindow();
        };

        // Status is read on a timer rather than per event: rips report several times a second.
        _refresh = new System.Windows.Forms.Timer { Interval = 1000 };
        _refresh.Tick += (_, _) => Refresh();
        _refresh.Start();
        Refresh();

        if (showWindow) ShowWindow();
    }

    public static void OpenRiparr(string serverUrl)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var url)) return;
        Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true });
    }

    private void ShowWindow()
    {
        if (_window is null || _window.IsDisposed) _window = new MainForm(_controller);
        _window.Show();
        if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
        _window.Activate();
    }

    private void ToggleStartWithWindows()
    {
        StartWithWindows.Set(!StartWithWindows.IsOn);
        _startWithWindows.Checked = StartWithWindows.IsOn;
    }

    private void Quit()
    {
        if (_controller.Runtime?.Status.Busy == true
            && MessageBox.Show("A rip or upload is still running on this PC. Quitting stops it, and the server marks it failed.",
                "Quit Riparr Agent?", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
        {
            return;
        }
        _refresh.Stop();
        _icon.Visible = false;
        _window?.Close();
        ExitThread();
    }

    private void Refresh()
    {
        if (_controller.Runtime?.Status is not { } status) return;
        var (color, text) = Describe(status);
        _icon.Icon = IconFor(color);
        // The tray's tooltip is capped at 127 characters.
        _icon.Text = text.Length > 127 ? text[..124] + "..." : text;
        _startWithWindows.Checked = StartWithWindows.IsOn;
    }

    internal static (Color Color, string Text) Describe(AgentStatus status)
    {
        if (status.Ops.FirstOrDefault() is { } op)
        {
            var drive = status.Drives.FirstOrDefault(d => d.Index == op.DriveIndex)?.Name ?? $"drive {op.DriveIndex}";
            var label = status.Drives.FirstOrDefault(d => d.Index == op.DriveIndex)?.Summary?.Label;
            var what = op.Ripping
                ? $"{op.RipPercent}%"
                : op.UploadingFile is not null ? $"uploading {op.UploadPercent}% at {op.UploadBytesPerSecond / 1e6:0} MB/s" : "finishing";
            return (Palette.Busy, $"Riparr Agent: {drive} {label} {what}".Replace("  ", " "));
        }
        return status.State switch
        {
            AgentConnectionState.Connected => (Palette.Connected, $"Riparr Agent: connected to {status.ServerName ?? "Riparr"}"),
            AgentConnectionState.NotPaired => (Palette.Offline, "Riparr Agent: not set up yet. Open it to pair with Riparr."),
            AgentConnectionState.Refused => (Palette.Problem, $"Riparr Agent: {status.Error}"),
            _ => (Palette.Offline, "Riparr Agent: can't reach the server; retrying."),
        };
    }

    internal static class Palette
    {
        public static readonly Color Connected = Color.FromArgb(124, 92, 255);
        public static readonly Color Busy = Color.FromArgb(32, 160, 96);
        public static readonly Color Offline = Color.FromArgb(128, 128, 128);
        public static readonly Color Problem = Color.FromArgb(230, 160, 20);
    }

    // A disc: a filled circle with a hole, in the state's colour.
    private Icon IconFor(Color color)
    {
        if (_icons.TryGetValue(color, out var cached)) return cached;
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, 1, 1, 30, 30);
            using var shine = new Pen(Color.FromArgb(110, Color.White), 2);
            g.DrawArc(shine, 6, 6, 20, 20, 200, 70);
            g.CompositingMode = CompositingMode.SourceCopy;
            using var hole = new SolidBrush(Color.Transparent);
            g.FillEllipse(hole, 12, 12, 8, 8);
        }
        var handle = bitmap.GetHicon();
        var icon = (Icon)Icon.FromHandle(handle).Clone();
        DestroyIcon(handle);
        _icons[color] = icon;
        return icon;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refresh.Dispose();
            _icon.Dispose();
            foreach (var icon in _icons.Values) icon.Dispose();
        }
        base.Dispose(disposing);
    }
}
