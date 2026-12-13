namespace Riparr.Agent;

/// <summary>One row on the Status tab: a drive, or a disc still uploading from one.</summary>
internal sealed record DriveRow(string Drive, string Disc, string State, Color StateColor, int? Percent, Color BarColor, string Progress);

/// <summary>
/// A list on the Status tab (the drives, and the discs still uploading): Drive, Disc, State and Progress, where
/// Progress draws a bar before its text. The Disc column takes whatever width the others leave, so the list fills the
/// window as it's resized. Rows are updated in place each second (no flicker) and can't be selected: it's read-only.
/// </summary>
internal sealed class DriveList : ListView
{
    private const int DriveWidth = 200, StateWidth = 180, ProgressWidth = 250;
    private readonly ImageList _rowHeight = new();

    public DriveList(string driveHeader = "Drive")
    {
        View = View.Details;
        FullRowSelect = true;
        HeaderStyle = ColumnHeaderStyle.Nonclickable;
        OwnerDraw = true;
        DoubleBuffered = true;
        MultiSelect = false;
        BorderStyle = BorderStyle.None;
        Scrollable = true;
        Columns.Add(driveHeader);
        Columns.Add("Disc");
        Columns.Add("State");
        Columns.Add("Progress");
        // A ListView's rows are as tall as its small images: an empty image list sets the height.
        SmallImageList = _rowHeight;
    }

    private IReadOnlyList<DriveRow> _rows = [];

    public void SetRows(IReadOnlyList<DriveRow> rows)
    {
        _rows = rows;
        BeginUpdate();
        while (Items.Count > rows.Count) Items.RemoveAt(Items.Count - 1);
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (i >= Items.Count) Items.Add(new ListViewItem(["", "", "", ""]) { UseItemStyleForSubItems = false });
            var item = Items[i];
            Set(item.SubItems[0], r.Drive);
            Set(item.SubItems[1], r.Disc);
            Set(item.SubItems[2], r.State);
            item.SubItems[2].ForeColor = r.StateColor;
            Set(item.SubItems[3], r.Progress);
        }
        EndUpdate();
        Invalidate();

        static void Set(ListViewItem.ListViewSubItem sub, string text)
        {
            if (sub.Text != text) sub.Text = text;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _rowHeight.ImageSize = new Size(1, LogicalToDeviceUnits(32));
        FitColumns();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        _rowHeight.ImageSize = new Size(1, LogicalToDeviceUnits(32));
        FitColumns();
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        FitColumns();
    }

    private void FitColumns()
    {
        if (Columns.Count < 4) return;
        int drive = LogicalToDeviceUnits(DriveWidth), state = LogicalToDeviceUnits(StateWidth), progress = LogicalToDeviceUnits(ProgressWidth);
        Columns[0].Width = drive;
        Columns[2].Width = state;
        Columns[3].Width = progress;
        Columns[1].Width = Math.Max(LogicalToDeviceUnits(120), ClientSize.Width - drive - state - progress);
    }

    /// <summary>
    /// The height that shows the header and every row with no empty space under them. The window sizes the list to
    /// this (inside its own bordered box) because Windows' dark theme rules column lines down a list's empty space.
    /// </summary>
    public int ContentHeight => IsHandleCreated && Items.Count > 0
        ? GetItemRect(Items.Count - 1).Bottom
        : LogicalToDeviceUnits(64);

    // Read-only: nothing stays selected.
    protected override void OnItemSelectionChanged(ListViewItemSelectionChangedEventArgs e)
    {
        if (e.IsSelected) e.Item!.Selected = false;
        base.OnItemSelectionChanged(e);
    }

    // The header is drawn here too: the stock one is dark text on dark in Windows' dark mode.
    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
    {
        var g = e.Graphics;
        using (var back = new SolidBrush(BackColor)) g.FillRectangle(back, e.Bounds);
        using (var line = new Pen(Theme.Border))
            g.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        var pad = LogicalToDeviceUnits(8);
        TextRenderer.DrawText(g, e.Header?.Text, Font, Rectangle.FromLTRB(e.Bounds.Left + pad, e.Bounds.Top, e.Bounds.Right - pad, e.Bounds.Bottom),
            Theme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }

    protected override void OnDrawItem(DrawListViewItemEventArgs e) { }

    protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
    {
        var g = e.Graphics;
        var bounds = e.Bounds;
        using (var back = new SolidBrush(BackColor)) g.FillRectangle(back, bounds);
        var pad = LogicalToDeviceUnits(8);
        var text = Rectangle.FromLTRB(bounds.Left + pad, bounds.Top, bounds.Right - pad, bounds.Bottom);
        var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix
            | TextFormatFlags.SingleLine;
        var row = e.ItemIndex >= 0 && e.ItemIndex < _rows.Count ? _rows[e.ItemIndex] : null;

        if (e.ColumnIndex != 3 || row?.Percent is not { } percent)
        {
            var color = e.ColumnIndex == 2 && row is not null ? row.StateColor
                : e.ColumnIndex == 3 ? Theme.Muted : ForeColor;
            TextRenderer.DrawText(g, e.SubItem?.Text, Font, text, color, flags);
            return;
        }

        // Progress: a short bar, then the percentage (and upload speed) beside it.
        var barHeight = LogicalToDeviceUnits(6);
        var bar = new Rectangle(text.Left, bounds.Top + (bounds.Height - barHeight) / 2, Math.Min(LogicalToDeviceUnits(72), text.Width), barHeight);
        using (var track = new SolidBrush(Theme.Track)) g.FillRectangle(track, bar);
        var filled = bar with { Width = (int)(bar.Width * Math.Clamp(percent, 0, 100) / 100.0) };
        using (var fill = new SolidBrush(row.BarColor)) g.FillRectangle(fill, filled);
        var beside = Rectangle.FromLTRB(bar.Right + LogicalToDeviceUnits(8), bounds.Top, text.Right, bounds.Bottom);
        TextRenderer.DrawText(g, e.SubItem?.Text, Font, beside, Theme.Muted, flags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _rowHeight.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Staging space as a bar: used in grey (amber when it's getting low), free as the track, and a tick where the
/// agent's "keep free" floor sits.
/// </summary>
internal sealed class SpaceBar : Control
{
    private long _total, _free, _keep;

    public SpaceBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint, true);
        TabStop = false;
    }

    public bool Low => _total > 0 && _free < _keep * 2;

    public void Set(long total, long free, long keep)
    {
        if ((total, free, keep) == (_total, _free, _keep)) return;
        (_total, _free, _keep) = (total, free, keep);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        var height = LogicalToDeviceUnits(8);
        var bar = new Rectangle(0, (ClientSize.Height - height) / 2, ClientSize.Width - 1, height);
        using (var track = new SolidBrush(Theme.Track)) g.FillRectangle(track, bar);
        if (_total <= 0) return;
        var used = (double)(_total - _free) / _total;
        using (var fill = new SolidBrush(Low ? Theme.Warn : Theme.Used))
            g.FillRectangle(fill, bar with { Width = (int)(bar.Width * Math.Clamp(used, 0, 1)) });
        if (_keep > 0 && _keep < _total)
        {
            var x = bar.Right - (int)(bar.Width * ((double)_keep / _total));
            using var tick = new SolidBrush(Low ? Theme.Text : Theme.Warn);
            g.FillRectangle(tick, x - 1, bar.Top, LogicalToDeviceUnits(2), bar.Height);
        }
    }
}
