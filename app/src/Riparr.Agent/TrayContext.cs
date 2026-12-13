using System.Diagnostics;
using Riparr.Agent.Core;
using Riparr.Core.Agents;

namespace Riparr.Agent;

/// <summary>
/// The agent's tray icon: the Riparr logo tile coloured by state (grey offline or not set up, violet connected,
/// green busy, amber refused), a tooltip with what's happening, and a menu: Open, Open Riparr, Download agent (only
/// while the server is a newer release than this agent), Start with Windows, Quit.
/// Closing the window leaves the agent running here.
/// </summary>
public sealed class TrayContext : ApplicationContext
{
    private readonly AgentController _controller;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _startWithWindows;
    private readonly ToolStripMenuItem _download;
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
        _download = new ToolStripMenuItem("Download agent", null, (_, _) =>
        {
            if (_controller.Runtime?.Status.UpdateVersion is { } update) OpenUrl(AgentVersions.DownloadUrl(update));
        })
        {
            Visible = false,
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowWindow());
        menu.Items.Add("Open Riparr", null, (_, _) => OpenRiparr(_controller.Settings.ServerUrl));
        menu.Items.Add(_download);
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

    public static void OpenRiparr(string serverUrl) => OpenUrl(serverUrl);

    /// <summary>Open a web address in the default browser (for a download, the browser saves the file).</summary>
    public static void OpenUrl(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url)) return;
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
        _download.Visible = status.UpdateVersion is not null;
        if (status.UpdateVersion is { } update) _download.Text = $"Download agent {update}";
    }

    internal static (Color Color, string Text) Describe(AgentStatus status)
    {
        // A rip first, then the upload going now, then one waiting its turn.
        if (status.Ops.OrderBy(o => o.Ripping ? 0 : o.UploadingFile is not null ? 1 : 2).FirstOrDefault() is { } op)
        {
            var drive = status.Drives.FirstOrDefault(d => d.Index == op.DriveIndex)?.Name ?? $"drive {op.DriveIndex}";
            var label = op.Label ?? status.Drives.FirstOrDefault(d => d.Index == op.DriveIndex)?.Summary?.Label;
            var what = op switch
            {
                { Ripping: true } => $"{op.RipPercent}%",
                { UploadingFile: not null } => $"uploading {op.UploadPercent}% at {op.UploadBytesPerSecond / 1e6:0} MB/s",
                { FilesWaiting: > 0 } => "waiting to upload",
                _ => "finishing",
            };
            return (Palette.Busy, $"Riparr Agent: {drive} {label} {what}".Replace("  ", " "));
        }
        return status.State switch
        {
            AgentConnectionState.Connected => (Palette.Connected, $"Riparr Agent: connected to {status.ServerName ?? "Riparr"}"),
            AgentConnectionState.NotPaired => (Palette.Offline, "Riparr Agent: not set up yet. Open it to pair with Riparr."),
            AgentConnectionState.Refused => (Palette.Problem, $"Riparr Agent: {status.Error}"),
            _ => (Palette.Offline, "Riparr Agent: can't reach the server, retrying."),
        };
    }

    internal static class Palette
    {
        public static readonly Color Connected = Color.FromArgb(124, 92, 255);
        public static readonly Color Busy = Color.FromArgb(32, 160, 96);
        public static readonly Color Offline = Color.FromArgb(128, 128, 128);
        public static readonly Color Problem = Color.FromArgb(230, 160, 20);
    }

    // The Riparr tile in the state's colour, drawn at the tray's size for this screen.
    private Icon IconFor(Color color)
    {
        if (_icons.TryGetValue(color, out var cached)) return cached;
        var icon = RiparrMark.TileIcon(Math.Max(16, SystemInformation.SmallIconSize.Width), color);
        _icons[color] = icon;
        return icon;
    }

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
