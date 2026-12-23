using System.Net;
using System.Net.Http.Headers;
using Riparr.Agent.Core;
using Riparr.Core.Agents;

namespace Riparr.Agent;

/// <summary>
/// The agent's window. A header with the Riparr logo, what the agent is doing, the server, the agent's version
/// (with a link to download the server's version of the agent when this one is older) and an Open Riparr button
/// sits over two tabs. <b>Status</b>: each drive with what's in it and a bar for its rip or upload, and
/// this PC's staging space as a bar. It's read-only: discs are reviewed and ripped in Riparr itself.
/// <b>Settings</b>: Connection (server address and token), This PC (name, staging folder, minimum free space),
/// MakeMKV (this PC's path and licence key) and Startup, with Save pinned at the bottom. Sizes are laid out at
/// 96 DPI and scaled to the screen; colours follow Windows' light or dark mode.
/// </summary>
public sealed class MainForm : Form
{
    private readonly AgentController _controller;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };

    // Header
    private readonly Label _dot = new() { AutoSize = true, Text = "●", Margin = new Padding(0, 1, 4, 0) };
    private readonly Label _server = new() { AutoSize = true, Margin = new Padding(0) };
    private readonly Label _serverDetail = new() { AutoSize = true, Margin = new Padding(0, 2, 0, 0) };
    private readonly LinkLabel _version = new() { AutoSize = true, Margin = new Padding(0, 4, 0, 0), LinkBehavior = LinkBehavior.HoverUnderline };
    private readonly ToolTip _versionTip = new();
    private string? _versionShown;
    private readonly Button _openRiparr = new() { AutoSize = true, Text = "Open Riparr", Anchor = AnchorStyles.Right };

    // Status
    private readonly DriveList _drives = new() { Margin = new Padding(0) };
    private readonly DriveList _uploads = new("Uploading from") { Margin = new Padding(0), Visible = false };
    private readonly Panel _driveBox = new() { Dock = DockStyle.Fill, Padding = new Padding(1), Margin = new Padding(0) };
    private readonly Label _spaceTitle = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
    private readonly Label _space = new() { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(0, 0, 0, 4) };
    private readonly SpaceBar _spaceBar = new() { Dock = DockStyle.Fill, Height = 12, Margin = new Padding(0) };
    private readonly Dictionary<string, long> _volumeSizes = [];

    // Settings
    private readonly TextBox _serverUrl = new() { Dock = DockStyle.Fill, PlaceholderText = "http://192.168.1.10:5193" };
    private readonly TextBox _token = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true, PlaceholderText = "rpa_… from Riparr's Settings › Agents" };
    private readonly Label _testResult = new() { AutoSize = true, Visible = false };
    private readonly TextBox _name = new() { Width = 260 };
    private readonly TextBox _staging = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown _minFree = new() { Minimum = 0, Maximum = 10000, DecimalPlaces = 0, Width = 80 };
    private readonly TextBox _makeMkv = new() { Dock = DockStyle.Fill, PlaceholderText = WindowsMakeMkv.DefaultPath };
    private readonly Label _makeMkvFound = new() { AutoSize = true };
    private readonly TextBox _key = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly CheckBox _startWithWindows = new() { AutoSize = true, Text = "Start Riparr Agent when I sign in to Windows" };
    private readonly CheckBox _overlap = new() { AutoSize = true, Text = "Upload each title while the next one rips" };
    private readonly Label _saved = new() { AutoSize = true, Anchor = AnchorStyles.Right };
    private readonly List<Label> _wrapping = [];
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Margin = new Padding(12, 8, 12, 12) };

    public MainForm(AgentController controller)
    {
        _controller = controller;
        // Everything below is in 96-DPI pixels; WinForms scales it to the screen when the window loads.
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont ?? Font;
        Text = controller.Mock ? "Riparr Agent (mock drives)" : "Riparr Agent";
        Icon = RiparrMark.AppIcon();
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(760, 520);
        Size = new Size(900, 600);

        var status = new TabPage("Status") { Padding = new Padding(16), BackColor = Theme.Surface };
        status.Controls.Add(BuildStatus());
        var settings = new TabPage("Settings") { Padding = new Padding(0), BackColor = Theme.Surface };
        settings.Controls.Add(BuildSettings());
        _tabs.TabPages.Add(status);
        _tabs.TabPages.Add(settings);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(BuildHeader());
        root.Controls.Add(_tabs);
        Controls.Add(root);

        LoadSettings();
        // Nothing to show until it's paired: open on Settings.
        if (!_controller.Settings.IsPaired) _tabs.SelectedTab = settings;

        _refresh.Tick += (_, _) => RefreshStatus();
        _refresh.Start();
        RefreshStatus();
    }

    // ---- Header -----------------------------------------------------------------------------------------

    private Control BuildHeader()
    {
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1, BackColor = Theme.Surface,
            Padding = new Padding(20, 14, 20, 14), Margin = new Padding(0),
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Paint += (_, e) =>
        {
            using var line = new Pen(Theme.Border);
            e.Graphics.DrawLine(line, 0, header.Height - 1, header.Width, header.Height - 1);
        };

        header.Controls.Add(new LogoMark { Size = new Size(40, 40), Margin = new Padding(0, 0, 14, 0), Anchor = AnchorStyles.Left });

        _server.Font = new Font(Font.FontFamily, Font.SizeInPoints * 1.25f, FontStyle.Bold, GraphicsUnit.Point);
        _server.ForeColor = Theme.Text;
        _dot.Font = _server.Font;
        _serverDetail.ForeColor = Theme.Muted;
        _wrapping.Add(_serverDetail);
        var title = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        title.Controls.Add(_dot);
        title.Controls.Add(_server);
        var text = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Anchor = AnchorStyles.Left,
            Margin = new Padding(0),
        };
        text.Controls.Add(title);
        text.Controls.Add(_serverDetail);
        _version.ForeColor = Theme.Muted;
        _version.LinkColor = _version.ActiveLinkColor = _version.VisitedLinkColor = Theme.AccentText;
        _version.LinkClicked += (_, _) =>
        {
            if (_controller.Runtime?.Status.UpdateVersion is { } update) TrayContext.OpenUrl(AgentVersions.DownloadUrl(update));
        };
        text.Controls.Add(_version);
        header.Controls.Add(text);

        _openRiparr.Padding = new Padding(8, 2, 8, 2);
        _openRiparr.Click += (_, _) => TrayContext.OpenRiparr(_controller.Settings.ServerUrl);
        header.Controls.Add(_openRiparr);

        // Long details (errors, the pairing hint) wrap rather than run under the button.
        header.SizeChanged += (_, _) =>
            _serverDetail.MaximumSize = new Size(Math.Max(100, header.ClientSize.Width - LogicalToDeviceUnits(260)), 0);
        return header;
    }

    // ---- Status -----------------------------------------------------------------------------------------

    private Control BuildStatus()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Margin = new Padding(0) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 12));

        // The drives, then any discs still uploading, in one bordered box; each list is only as tall as its rows
        // (see DriveList.ContentHeight).
        foreach (var list in new[] { _drives, _uploads })
        {
            list.BackColor = Theme.Surface;
            list.ForeColor = Theme.Text;
            _driveBox.Controls.Add(list);
        }
        _driveBox.BackColor = Theme.Surface;
        _driveBox.Paint += (_, e) =>
        {
            using var line = new Pen(Theme.Border);
            e.Graphics.DrawRectangle(line, 0, 0, _driveBox.Width - 1, _driveBox.Height - 1);
            if (_uploads.Visible) e.Graphics.DrawLine(line, 0, _uploads.Top - 1, _driveBox.Width, _uploads.Top - 1);
        };
        _driveBox.Resize += (_, _) => FitDriveList();
        layout.Controls.Add(_driveBox, 0, 0);
        layout.SetColumnSpan(_driveBox, 2);

        _spaceTitle.Font = new Font(Font, FontStyle.Bold);
        _spaceTitle.Margin = new Padding(0, 14, 0, 4);
        _space.Margin = new Padding(0, 14, 0, 4);
        layout.Controls.Add(_spaceTitle, 0, 1);
        layout.Controls.Add(_space, 1, 1);
        layout.Controls.Add(_spaceBar, 0, 2);
        layout.SetColumnSpan(_spaceBar, 2);
        return layout;
    }

    private void RefreshStatus()
    {
        if (!Visible || _controller.Runtime?.Status is not { } s) return;

        var ripping = s.Ops.Count(o => o.Ripping);
        var uploading = s.Ops.Count(o => o.UploadingFile is not null);
        var serverName = s.ServerName ?? "Riparr";
        _server.Text = s.State switch
        {
            _ when ripping + uploading > 0 => Busy(ripping, uploading),
            AgentConnectionState.Connected => $"Connected to {serverName}",
            AgentConnectionState.NotPaired => "Not set up yet",
            AgentConnectionState.Refused => "Not accepted by the server",
            AgentConnectionState.Connecting => "Connecting…",
            _ => "Can't reach the server",
        };
        _dot.ForeColor = TrayContext.Describe(s).Color;
        _openRiparr.Visible = Uri.TryCreate(s.ServerUrl, UriKind.Absolute, out _);
        _serverDetail.Text = s.State switch
        {
            AgentConnectionState.NotPaired =>
                "Add this PC in Riparr (Settings › Agents), then paste the server address and token on the Settings tab.",
            _ when s.Error is { Length: > 0 } error => error,
            AgentConnectionState.Connected when ripping + uploading > 0 => $"Connected to {serverName} · {s.ServerUrl}",
            _ => $"{s.ServerUrl} · this PC is called {_controller.Settings.Name}",
        };

        ShowVersion(s);

        _drives.SetRows(DriveRows(s));
        var uploads = UploadRows(s);
        _uploads.Visible = uploads.Count > 0;
        _uploads.SetRows(uploads);
        FitDriveList();

        if (s.Space is { FreeBytes: { } free } space)
        {
            var total = VolumeSize(space.Volume);
            _spaceTitle.Text = $"Staging on {space.Volume}";
            _space.Text = (total > 0 ? $"{Gb(free)} GB free of {Gb(total)} GB" : $"{Gb(free)} GB free")
                + $" · keeps {Gb(space.MinFreeBytes)} GB free";
            _spaceBar.Set(total, free, space.MinFreeBytes);
            _space.ForeColor = _spaceBar.Low || free < space.MinFreeBytes * 2 ? Theme.Warn : Theme.Muted;
        }
        else
        {
            _spaceTitle.Text = "";
            _space.Text = "";
            _spaceBar.Set(0, 0, 0);
        }
    }

    // Each drive shows what's in it now. A rip that has finished reading its disc moves to the uploads below, so a
    // drive can show its next disc (even ripping) while the last one's files are still going up.
    private static List<DriveRow> DriveRows(AgentStatus s)
    {
        var rows = new List<DriveRow>();
        foreach (var d in s.Drives)
        {
            var rip = s.Ops.FirstOrDefault(o => o.DriveIndex == d.Index && o.Ripping);
            var name = DriveName(d);
            var disc = d.Summary?.Label ?? "";
            rows.Add(rip switch
            {
                _ when d.Disconnected => new DriveRow(name, "", "Disconnected", Theme.Muted, null, Theme.Accent, ""),
                not null => new DriveRow(name, rip.Label ?? disc, "Ripping", Theme.Text, rip.RipPercent, Theme.Accent, $"{rip.RipPercent}%"),
                // The disc is still in while its last files go up (one MakeMKV run for the whole disc): the
                // progress is in the uploads list.
                _ when d.Summary?.State == "Uploading" => new DriveRow(name, disc, "Finishing upload", Theme.Text, null, Theme.Accent, ""),
                // Riparr's word for the drive: in violet when it's waiting on you ("Ready to review in Riparr").
                _ when d.Summary?.State is { } state => new DriveRow(name, disc, state,
                    state is "Ripping" or "Queued to rip" ? Theme.Text : Theme.AccentText, d.Summary.Percent, Theme.Accent,
                    d.Summary.Percent is { } p ? $"{p}%" : ""),
                _ => new DriveRow(name, disc, d.HasMedia ? "Disc in" : "Empty", d.HasMedia ? Theme.Text : Theme.Muted, null, Theme.Accent, ""),
            });
        }
        if (s.Drives.Count == 0) rows.Add(new DriveRow("No drives found", "", "", Theme.Muted, null, Theme.Accent, ""));
        return rows;
    }

    // Discs whose files are still going up, one row per disc (a title-by-title rip is one job per title). This PC
    // sends one file at a time, so a finished rip can wait its turn.
    private static List<DriveRow> UploadRows(AgentStatus s)
    {
        var rows = new List<DriveRow>();
        var discs = s.Ops.Where(o => o.UploadingFile is not null || !o.Ripping)
            .GroupBy(o => (o.DriveIndex, o.Label))
            .OrderBy(g => g.All(o => o.UploadingFile is null)).ThenBy(g => g.Key.DriveIndex);
        foreach (var disc in discs)
        {
            var drive = s.Drives.FirstOrDefault(d => d.Index == disc.Key.DriveIndex) is { } d ? DriveName(d) : $"Drive {disc.Key.DriveIndex}";
            var label = disc.Key.Label ?? "";
            var files = disc.Sum(o => o.FilesWaiting);
            var now = disc.FirstOrDefault(o => o.UploadingFile is not null);
            rows.Add(now switch
            {
                not null => new DriveRow(drive, label, "Uploading", Theme.Text, now.UploadPercent, Theme.Upload,
                    $"{now.UploadPercent}% · {now.UploadBytesPerSecond / 1e6:0} MB/s" + (files > 1 ? $" · {files - 1} more" : "")),
                _ when files > 0 => new DriveRow(drive, label, "Waiting to upload", Theme.Muted, null, Theme.Upload,
                    files == 1 ? "1 file" : $"{files} files"),
                _ => new DriveRow(drive, label, "Finishing", Theme.Muted, null, Theme.Upload, ""),
            });
        }
        return rows;
    }

    private static string DriveName(AgentDriveView d) => string.IsNullOrEmpty(d.Description) ? d.Name : $"{d.Name}  {d.Description}";

    // Lays the two lists out in their box, each only as tall as its rows; the drives come first.
    private void FitDriveList()
    {
        var inner = _driveBox.ClientRectangle;
        inner = Rectangle.FromLTRB(inner.Left + _driveBox.Padding.Left, inner.Top + _driveBox.Padding.Top,
            inner.Right - _driveBox.Padding.Right, inner.Bottom - _driveBox.Padding.Bottom);
        if (inner.Width <= 0 || inner.Height <= 0) return;
        var drives = Math.Min(_drives.ContentHeight, inner.Height);
        _drives.Bounds = new Rectangle(inner.Left, inner.Top, inner.Width, drives);
        if (_uploads.Visible)
        {
            var gap = LogicalToDeviceUnits(12);
            var top = inner.Top + drives + gap;
            _uploads.Bounds = new Rectangle(inner.Left, top, inner.Width, Math.Max(0, Math.Min(_uploads.ContentHeight, inner.Bottom - top)));
        }
        _driveBox.Invalidate();
    }

    // "Riparr Agent 0.1.3", and when the server is a newer release, a link to download the agent that matches it.
    private void ShowVersion(AgentStatus s)
    {
        var shown = $"{s.AgentVersion}|{s.UpdateVersion}";
        if (shown == _versionShown) return;
        _versionShown = shown;
        var current = $"Riparr Agent {s.AgentVersion}";
        if (s.UpdateVersion is { } update)
        {
            var link = $"Download agent {update}";
            _version.Text = $"{current} · Riparr is on {update}: {link}";
            _version.LinkArea = new LinkArea(_version.Text.Length - link.Length, link.Length);
            _versionTip.SetToolTip(_version,
                $"Downloads RiparrAgent.exe {update} from GitHub. Quit this agent from the tray, then run the new one; it keeps these settings.");
        }
        else
        {
            _version.Text = current;
            _version.LinkArea = new LinkArea(0, 0);
            _versionTip.SetToolTip(_version, null);
        }
    }

    private static string Busy(int ripping, int uploading)
    {
        static string Drives(int n) => n == 1 ? "1 drive" : $"{n} drives";
        return (ripping, uploading) switch
        {
            (> 0, > 0) => $"Ripping on {Drives(ripping)}, uploading",
            (> 0, _) => $"Ripping on {Drives(ripping)}",
            _ => "Uploading",
        };
    }

    // The staging volume's size, for the space bar. The server only needs free space, so the agent works it out here.
    private long VolumeSize(string volume)
    {
        if (_volumeSizes.TryGetValue(volume, out var size)) return size;
        try { size = new DriveInfo(volume).TotalSize; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { size = 0; }
        return _volumeSizes[volume] = size;
    }

    private static string Gb(long bytes) => (bytes / (1024d * 1024 * 1024)).ToString("0.0");

    // ---- Settings ---------------------------------------------------------------------------------------

    private Control BuildSettings()
    {
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Top, Margin = new Padding(0) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        void Section(string title)
        {
            var heading = new Label
            {
                Text = title, AutoSize = true, Dock = DockStyle.Fill, ForeColor = Theme.AccentText,
                Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 0, 0, 6),
                Margin = new Padding(0, grid.Controls.Count == 0 ? 0 : 20, 0, 6),
            };
            heading.Paint += (_, e) =>
            {
                using var line = new Pen(Theme.Border);
                e.Graphics.DrawLine(line, 0, heading.Height - 1, heading.Width, heading.Height - 1);
            };
            grid.Controls.Add(heading);
            grid.SetColumnSpan(heading, 2);
        }

        Label Hint(string text, Color? color = null)
        {
            var hint = new Label { Text = text, AutoSize = true, ForeColor = color ?? Theme.Muted, Margin = new Padding(0, 3, 0, 0) };
            _wrapping.Add(hint);
            return hint;
        }

        // A label on the left, then the field with anything under it (hints, results) stacked in the right column.
        void Row(string? label, params Control[] stack)
        {
            grid.Controls.Add(label is null
                ? new Label { AutoSize = true, Margin = new Padding(0) }
                : new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 9, 12, 0) });
            var column = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill, Margin = new Padding(0, 5, 0, 5) };
            column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var c in stack) column.Controls.Add(c);
            grid.Controls.Add(column);
        }

        // A stretching field with a button after it.
        Control WithButton(Control field, string text, EventHandler click)
        {
            var row = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, Margin = new Padding(0) };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            field.Margin = new Padding(0, 1, 8, 0);
            row.Controls.Add(field);
            var button = new Button { Text = text, AutoSize = true, Margin = new Padding(0) };
            button.Click += click;
            row.Controls.Add(button);
            return row;
        }

        Section("Connection");
        _serverUrl.Margin = new Padding(0);
        Row("Server address", _serverUrl, Hint("The address you open Riparr at."));
        Row("Pairing token", WithButton(_token, "Test connection", async (_, _) => await TestConnectionAsync()),
            Hint("From Riparr › Settings › Agents › Add an agent."), _testResult);
        _testResult.Margin = new Padding(0, 4, 0, 0);
        _wrapping.Add(_testResult);

        Section("This PC");
        _name.Margin = new Padding(0);
        Row("Name", _name, Hint("What Riparr calls this PC."));
        Row("Staging folder", WithButton(_staging, "Browse…", (_, _) => BrowseFolder(_staging)),
            Hint("Rips are written here, then uploaded to Riparr and removed."));
        var floor = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        _minFree.Margin = new Padding(0);
        floor.Controls.Add(_minFree);
        floor.Controls.Add(new Label { Text = "GB", AutoSize = true, Margin = new Padding(6, 4, 0, 0) });
        Row("Keep free", floor, Hint("Rips won't start, and running ones stop, if the staging drive would drop below this much free."));

        Section("MakeMKV");
        _makeMkvFound.Margin = new Padding(0, 4, 0, 0);
        Row("Program", WithButton(_makeMkv, "Browse…", (_, _) => BrowseExe(_makeMkv)), _makeMkvFound,
            Hint("makemkvcon64.exe on this PC. Blank uses MakeMKV's usual install folder."));
        var keyLink = new LinkLabel
        {
            Text = "Get the current beta key", AutoSize = true, Margin = new Padding(0, 3, 0, 0),
            LinkColor = Theme.AccentText, ActiveLinkColor = Theme.AccentText, VisitedLinkColor = Theme.AccentText,
        };
        keyLink.LinkClicked += (_, _) => TrayContext.OpenRiparr("https://forum.makemkv.com/forum/viewtopic.php?t=1053");
        Row("Licence key", WithButton(_key, "Show", (s, _) =>
            {
                _key.UseSystemPasswordChar = !_key.UseSystemPasswordChar;
                ((Button)s!).Text = _key.UseSystemPasswordChar ? "Show" : "Hide";
            }),
            Hint("This PC's MakeMKV registration key, shared with the MakeMKV app here. The server's MakeMKV has its own."),
            keyLink);

        Section("Startup and uploads");
        _overlap.Margin = new Padding(0, 2, 0, 2);
        _startWithWindows.Margin = new Padding(0, 2, 0, 2);
        Row(null, _overlap, _startWithWindows);

        // Hints wrap to the field column's width.
        grid.Layout += (_, _) =>
        {
            var widths = grid.GetColumnWidths();
            if (widths.Length < 2 || widths[1] <= 0) return;
            var max = new Size(Math.Max(LogicalToDeviceUnits(200), widths[1] - LogicalToDeviceUnits(4)), 0);
            foreach (var hint in _wrapping)
                if (hint != _serverDetail && hint.MaximumSize != max) hint.MaximumSize = max;
        };

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(20, 16, 20, 16), Margin = new Padding(0) };
        scroll.Controls.Add(grid);

        var save = new Button
        {
            Text = "Save", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent, ForeColor = Color.White,
            Padding = new Padding(14, 2, 14, 2), Margin = new Padding(12, 0, 0, 0), Anchor = AnchorStyles.Right,
        };
        save.FlatAppearance.BorderColor = Theme.Accent;
        save.Click += async (_, _) => await SaveAsync();
        _saved.ForeColor = Theme.Good;
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Padding = new Padding(16, 10, 16, 10), Margin = new Padding(0),
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(_saved);
        footer.Controls.Add(save);
        footer.Paint += (_, e) =>
        {
            using var line = new Pen(Theme.Border);
            e.Graphics.DrawLine(line, 0, 0, footer.Width, 0);
        };

        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.Controls.Add(scroll);
        page.Controls.Add(footer);

        _makeMkv.TextChanged += (_, _) => ShowMakeMkvFound();
        return page;
    }

    private void LoadSettings()
    {
        var s = _controller.Settings;
        _serverUrl.Text = s.ServerUrl;
        _token.Text = s.Token;
        _name.Text = s.Name;
        _staging.Text = s.StagingPath;
        _minFree.Value = (decimal)Math.Clamp(s.MinFreeSpaceGb, 0, 10000);
        _makeMkv.Text = s.MakeMkvPath ?? "";
        _key.Text = _controller.Mock ? "" : WindowsMakeMkv.ReadKey() ?? "";
        _overlap.Checked = s.OverlapUploads;
        _startWithWindows.Checked = StartWithWindows.IsOn;
        ShowMakeMkvFound();
    }

    private void ShowMakeMkvFound()
    {
        var path = WindowsMakeMkv.Resolve(_makeMkv.Text);
        var install = WindowsMakeMkv.Install(_makeMkv.Text);
        _makeMkvFound.Text = install.Present ? $"✓ Found{(install.Version is { } v ? $" (MakeMKV {v})" : "")}" : $"✗ Not found at {path}";
        _makeMkvFound.ForeColor = install.Present ? Theme.Good : Theme.Bad;
    }

    private async Task SaveAsync()
    {
        var settings = new AgentSettings
        {
            ServerUrl = _serverUrl.Text.Trim().TrimEnd('/'),
            Token = _token.Text.Trim(),
            Name = string.IsNullOrWhiteSpace(_name.Text) ? Environment.MachineName : _name.Text.Trim(),
            StagingPath = string.IsNullOrWhiteSpace(_staging.Text) ? AgentSettings.DefaultStagingPath : _staging.Text.Trim(),
            MinFreeSpaceGb = (double)_minFree.Value,
            MakeMkvPath = string.IsNullOrWhiteSpace(_makeMkv.Text) ? null : _makeMkv.Text.Trim(),
            OverlapUploads = _overlap.Checked,
        };
        if (_controller.Runtime?.Status.Busy == true
            && MessageBox.Show(this, "Saving restarts the agent, which stops the rip or upload running now.", "Save settings?",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
        {
            return;
        }

        try
        {
            AgentConfigStore.Save(settings);
            if (!_controller.Mock && _key.Text.Trim() != (WindowsMakeMkv.ReadKey() ?? "")) WindowsMakeMkv.WriteKey(_key.Text);
            if (_startWithWindows.Checked != StartWithWindows.IsOn) StartWithWindows.Set(_startWithWindows.Checked);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Couldn't save", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        await _controller.StartAsync(settings);
        _saved.Text = "Saved.";
        if (settings.IsPaired) _tabs.SelectedIndex = 0;
    }

    // Ask the hub's negotiate endpoint with the token: 200 means the server knows this agent.
    private async Task TestConnectionAsync()
    {
        _testResult.ForeColor = Theme.Muted;
        _testResult.Visible = true;
        _testResult.Text = "Checking…";
        if (!Uri.TryCreate(_serverUrl.Text.Trim(), UriKind.Absolute, out var server))
        {
            Fail("That isn't a web address. It looks like http://192.168.1.10:5193");
            return;
        }
        try
        {
            using var http = new HttpClient { BaseAddress = server, Timeout = TimeSpan.FromSeconds(10) };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{AgentProtocol.HubPath}/negotiate?negotiateVersion=1");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token.Text.Trim());
            using var response = await http.SendAsync(request);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    _testResult.ForeColor = Theme.Good;
                    _testResult.Text = "✓ Riparr accepts this agent. Save to connect.";
                    break;
                case HttpStatusCode.Unauthorized:
                    Fail("Riparr doesn't know this token. Add the agent again in Settings › Agents and paste the new one.");
                    break;
                case HttpStatusCode.NotFound:
                    Fail("Riparr answered, but agents are off there. Start it with AGENTS_ENABLED=true.");
                    break;
                default:
                    Fail($"Riparr answered {(int)response.StatusCode} {response.ReasonPhrase}.");
                    break;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Fail($"Can't reach {server.Authority}: {ex.Message}");
        }

        void Fail(string message)
        {
            _testResult.ForeColor = Theme.Bad;
            _testResult.Text = "✗ " + message;
        }
    }

    private void BrowseFolder(TextBox target)
    {
        using var dialog = new FolderBrowserDialog { SelectedPath = target.Text, ShowNewFolderButton = true };
        if (dialog.ShowDialog(this) == DialogResult.OK) target.Text = dialog.SelectedPath;
    }

    private void BrowseExe(TextBox target)
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "makemkvcon64.exe|makemkvcon64.exe;makemkvcon.exe|Programs (*.exe)|*.exe",
            FileName = Path.GetFileName(WindowsMakeMkv.Resolve(target.Text)),
            InitialDirectory = Path.GetDirectoryName(WindowsMakeMkv.Resolve(target.Text)),
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) target.Text = dialog.FileName;
    }

    // Closing the window leaves the agent running in the tray.
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) RefreshStatus();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _refresh.Dispose();
        base.Dispose(disposing);
    }
}
