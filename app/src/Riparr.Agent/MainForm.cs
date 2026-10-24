using System.Net;
using System.Net.Http.Headers;
using Riparr.Agent.Core;
using Riparr.Core.Agents;

namespace Riparr.Agent;

/// <summary>
/// The agent's window. <b>Status</b>: the server (with a link to open Riparr), each drive with what's in it and
/// how its rip and upload are going, and this PC's staging space. It's read-only: discs are reviewed and
/// ripped in Riparr itself. <b>Settings</b>: pairing (server address and token), the agent's name and staging
/// folder, its minimum free space, and this PC's own MakeMKV path and licence key.
/// </summary>
public sealed class MainForm : Form
{
    private readonly AgentController _controller;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };

    // Status
    private readonly Label _server = new() { AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold) };
    private readonly Label _serverDetail = new() { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(560, 0) };
    private readonly LinkLabel _openRiparr = new() { AutoSize = true, Text = "Open Riparr" };
    private readonly ListView _drives = new()
    {
        View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, Dock = DockStyle.Fill,
    };
    private readonly Label _space = new() { AutoSize = true };

    // Settings
    private readonly TextBox _serverUrl = new() { Width = 320, PlaceholderText = "http://192.168.1.125:5199" };
    private readonly TextBox _token = new() { Width = 320, UseSystemPasswordChar = true, PlaceholderText = "rpa_… from Riparr's Settings › Agents" };
    private readonly Label _testResult = new() { AutoSize = true, MaximumSize = new Size(320, 0) };
    private readonly TextBox _name = new() { Width = 200 };
    private readonly TextBox _staging = new() { Width = 320 };
    private readonly NumericUpDown _minFree = new() { Minimum = 0, Maximum = 10000, DecimalPlaces = 0, Width = 80 };
    private readonly TextBox _makeMkv = new() { Width = 320, PlaceholderText = WindowsMakeMkv.DefaultPath };
    private readonly Label _makeMkvFound = new() { AutoSize = true };
    private readonly TextBox _key = new() { Width = 320, UseSystemPasswordChar = true };
    private readonly CheckBox _startWithWindows = new() { AutoSize = true, Text = "Start Riparr Agent when I sign in to Windows" };
    private readonly CheckBox _overlap = new() { AutoSize = true, Text = "Upload each title while the next one rips" };
    private readonly Label _saved = new() { AutoSize = true, ForeColor = Color.SeaGreen };
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };

    public MainForm(AgentController controller)
    {
        _controller = controller;
        Text = controller.Mock ? "Riparr Agent (mock drives)" : "Riparr Agent";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(620, 460);
        Size = new Size(680, 520);
        Font = SystemFonts.MessageBoxFont ?? Font;
        AutoScaleMode = AutoScaleMode.Dpi;

        var status = new TabPage("Status") { Padding = new Padding(12) };
        status.Controls.Add(BuildStatus());
        var settings = new TabPage("Settings") { Padding = new Padding(12), AutoScroll = true };
        settings.Controls.Add(BuildSettings());
        _tabs.TabPages.Add(status);
        _tabs.TabPages.Add(settings);
        Controls.Add(_tabs);

        LoadSettings();
        // Nothing to show until it's paired: open on Settings.
        if (!_controller.Settings.IsPaired) _tabs.SelectedTab = settings;

        _refresh.Tick += (_, _) => RefreshStatus();
        _refresh.Start();
        RefreshStatus();
    }

    // ---- Status -----------------------------------------------------------------------------------------

    private Control BuildStatus()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var head = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 2) };
        head.Controls.Add(_server);
        head.Controls.Add(_openRiparr);
        _openRiparr.LinkClicked += (_, _) => TrayContext.OpenRiparr(_controller.Settings.ServerUrl);
        layout.Controls.Add(head);
        _serverDetail.Margin = new Padding(3, 0, 3, 10);
        layout.Controls.Add(_serverDetail);

        _drives.Columns.Add("Drive", 150);
        _drives.Columns.Add("Disc", 190);
        _drives.Columns.Add("State", 150);
        _drives.Columns.Add("Progress", 130);
        layout.Controls.Add(_drives);

        _space.Margin = new Padding(3, 10, 3, 0);
        layout.Controls.Add(_space);
        return layout;
    }

    private void RefreshStatus()
    {
        if (!Visible || _controller.Runtime?.Status is not { } s) return;

        _server.Text = s.State switch
        {
            AgentConnectionState.Connected => $"Connected to {s.ServerName ?? "Riparr"}",
            AgentConnectionState.NotPaired => "Not set up yet",
            AgentConnectionState.Refused => "Not accepted by the server",
            AgentConnectionState.Connecting => "Connecting…",
            _ => "Can't reach the server",
        };
        _server.ForeColor = s.State switch
        {
            AgentConnectionState.Connected => TrayContext.Palette.Connected,
            AgentConnectionState.Refused => Color.DarkGoldenrod,
            _ => SystemColors.ControlText,
        };
        _openRiparr.Visible = Uri.TryCreate(s.ServerUrl, UriKind.Absolute, out _);
        _serverDetail.Text = s.State == AgentConnectionState.NotPaired
            ? "Add this PC in Riparr (Settings › Agents), then paste the server address and token on the Settings tab."
            : s.Error ?? s.ServerUrl;

        _drives.BeginUpdate();
        _drives.Items.Clear();
        foreach (var d in s.Drives)
        {
            var op = s.Ops.FirstOrDefault(o => o.DriveIndex == d.Index);
            var state = op is not null
                ? op.Ripping ? "Ripping" : op.UploadingFile is not null ? "Uploading" : "Finishing"
                : d.Summary?.State ?? (d.HasMedia ? "Disc in" : "Empty");
            var progress = op switch
            {
                { Ripping: true } => $"{op.RipPercent}%",
                { UploadingFile: not null } => $"{op.UploadPercent}% · {op.UploadBytesPerSecond / 1e6:0} MB/s"
                    + (op.FilesWaiting > 1 ? $" · {op.FilesWaiting - 1} more" : ""),
                _ => d.Summary?.Percent is { } p ? $"{p}%" : "",
            };
            var name = string.IsNullOrEmpty(d.Description) ? d.Name : $"{d.Name}  {d.Description}";
            _drives.Items.Add(new ListViewItem([name, d.Summary?.Label ?? "", state, progress]));
        }
        if (s.Drives.Count == 0) _drives.Items.Add(new ListViewItem(["No drives found", "", "", ""]));
        _drives.EndUpdate();

        _space.Text = s.Space is { FreeBytes: { } free } space
            ? $"Staging: {Gb(free)} GB free on {space.Volume} (keeps {Gb(space.MinFreeBytes)} GB free)"
            : "";
        _space.ForeColor = s.Space is { FreeBytes: { } f } sp && f < sp.MinFreeBytes * 2 ? Color.DarkGoldenrod : SystemColors.ControlText;
    }

    private static string Gb(long bytes) => (bytes / (1024d * 1024 * 1024)).ToString("0.0");

    // ---- Settings ---------------------------------------------------------------------------------------

    private Control BuildSettings()
    {
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Top };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        void Row(string label, Control field, string? hint = null)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 12, 3) });
            if (hint is null)
            {
                field.Margin = new Padding(3, 5, 3, 3);
                grid.Controls.Add(field);
                return;
            }
            var stack = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
            stack.Controls.Add(field);
            stack.Controls.Add(new Label { Text = hint, AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(380, 0) });
            grid.Controls.Add(stack);
        }

        Control WithButton(Control field, string text, EventHandler click)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            row.Controls.Add(field);
            var button = new Button { Text = text, AutoSize = true };
            button.Click += click;
            row.Controls.Add(button);
            return row;
        }

        Row("Server address", _serverUrl, "The address you open Riparr at.");
        Row("Pairing token", WithButton(_token, "Test connection", async (_, _) => await TestConnectionAsync()),
            "From Riparr › Settings › Agents › Add an agent.");
        grid.Controls.Add(new Label());
        grid.Controls.Add(_testResult);
        Row("Name", _name, "What Riparr calls this PC.");
        Row("Staging folder", WithButton(_staging, "Browse…", (_, _) => BrowseFolder(_staging)),
            "Rips are written here, then uploaded to Riparr and removed.");
        var floor = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        floor.Controls.Add(_minFree);
        floor.Controls.Add(new Label { Text = "GB", AutoSize = true, Margin = new Padding(3, 6, 3, 3) });
        Row("Keep free", floor, "A rip won't start, and stops, rather than leave less than this free on the staging drive.");
        Row("MakeMKV", WithButton(_makeMkv, "Browse…", (_, _) => BrowseExe(_makeMkv)), "makemkvcon64.exe on this PC. Blank uses MakeMKV's usual install folder.");
        grid.Controls.Add(new Label());
        grid.Controls.Add(_makeMkvFound);
        var keyLink = new LinkLabel { Text = "Get the current beta key", AutoSize = true };
        keyLink.LinkClicked += (_, _) => TrayContext.OpenRiparr("https://forum.makemkv.com/forum/viewtopic.php?t=1053");
        var keyStack = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        keyStack.Controls.Add(WithButton(_key, "Show", (s, _) =>
        {
            _key.UseSystemPasswordChar = !_key.UseSystemPasswordChar;
            ((Button)s!).Text = _key.UseSystemPasswordChar ? "Show" : "Hide";
        }));
        keyStack.Controls.Add(new Label
        {
            Text = "This PC's MakeMKV registration key, shared with the MakeMKV app here. The server's MakeMKV has its own.",
            AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(380, 0),
        });
        keyStack.Controls.Add(keyLink);
        grid.Controls.Add(new Label { Text = "Licence key", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 12, 3) });
        grid.Controls.Add(keyStack);
        grid.Controls.Add(new Label());
        grid.Controls.Add(_overlap);
        grid.Controls.Add(new Label());
        grid.Controls.Add(_startWithWindows);

        var save = new Button { Text = "Save", AutoSize = true };
        save.Click += async (_, _) => await SaveAsync();
        var saveRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 12, 0, 0) };
        saveRow.Controls.Add(save);
        saveRow.Controls.Add(_saved);
        _saved.Margin = new Padding(8, 8, 3, 3);
        grid.Controls.Add(new Label());
        grid.Controls.Add(saveRow);

        _makeMkv.TextChanged += (_, _) => ShowMakeMkvFound();
        return grid;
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
        _makeMkvFound.ForeColor = install.Present ? Color.SeaGreen : Color.Firebrick;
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
        _testResult.ForeColor = SystemColors.ControlText;
        _testResult.Text = "Checking…";
        if (!Uri.TryCreate(_serverUrl.Text.Trim(), UriKind.Absolute, out var server))
        {
            Fail("That isn't a web address. It looks like http://192.168.1.125:5199");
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
                    _testResult.ForeColor = Color.SeaGreen;
                    _testResult.Text = "✓ Riparr accepts this agent. Save to connect.";
                    break;
                case HttpStatusCode.Unauthorized:
                    Fail("Riparr doesn't know this token. Add the agent again in Settings › Agents and paste the new one.");
                    break;
                case HttpStatusCode.NotFound:
                    Fail("Riparr answered, but agents are off there. Start it with Riparr__Agents__Enabled=true.");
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
            _testResult.ForeColor = Color.Firebrick;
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
