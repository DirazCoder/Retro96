using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using FetchRecord = Retro96.Engine.Network.ResourceLoader.FetchRecord;

namespace Retro96;

/// <summary>Network tab: filterable request list with a timing waterfall and details of the selection.</summary>
internal sealed class NetworkPanel : UserControl
{
    private const int WaterfallColumn = 4;

    private readonly ToolStripTextBox _filter = new() { AutoSize = false };
    private readonly ToolStripButton _failedOnly = new("Failed only") { CheckOnClick = true };
    private readonly ToolStripLabel _totals = new() { Alignment = ToolStripItemAlignment.Right };
    private readonly BufferedListView _list = new();
    private readonly TextBox _detail = new();
    private readonly Splitter _splitter = new() { Dock = DockStyle.Bottom, BackColor = Color.FromArgb(222, 226, 232) };
    private readonly ContextMenuStrip _menu = new();
    private readonly Action<string> _copy;
    private IReadOnlyList<FetchRecord> _records = Array.Empty<FetchRecord>();
    private DateTime _firstStart;
    private double _spanMs = 1;

    public NetworkPanel(Font monoFont, Action<string> copy, Action clear)
    {
        _copy = copy;
        Dock = DockStyle.Fill;
        BackColor = Color.White;

        var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, BackColor = Color.White, Padding = new Padding(4, 2, 4, 2) };
        _filter.Width = monoFont.Height * 16;
        _filter.BorderStyle = BorderStyle.FixedSingle;
        _filter.TextBox.PlaceholderText = "Filter by URL";
        _filter.TextChanged += (s, e) => Rebuild();
        _failedOnly.CheckedChanged += (s, e) => Rebuild();
        _totals.ForeColor = InspectorColors.Muted;
        bar.Items.AddRange(new ToolStripItem[]
        {
            _filter, new ToolStripSeparator(), _failedOnly, new ToolStripSeparator(),
            new ToolStripButton("Clear", null, (s, e) => clear()), _totals
        });

        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.BorderStyle = BorderStyle.None;
        _list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _list.Font = monoFont;
        _list.OwnerDraw = true;
        _list.Columns.Add("Name", monoFont.Height * 14);
        _list.Columns.Add("Status", monoFont.Height * 5);
        _list.Columns.Add("Domain", monoFont.Height * 11);
        _list.Columns.Add("Duration", monoFont.Height * 6, HorizontalAlignment.Right);
        _list.Columns.Add("Waterfall", monoFont.Height * 20);
        _list.ClientSizeChanged += (s, e) => _list.Columns[WaterfallColumn].Width = -2;
        _list.ColumnWidthChanged += (s, e) => _list.Invalidate();
        _list.DrawColumnHeader += (s, e) => e.DrawDefault = true;
        _list.DrawSubItem += DrawCell;
        // Deferred: moving the selection deselects first, and hiding the pane in between would shift the rows.
        _list.SelectedIndexChanged += (s, e) => BeginInvoke(new Action(ShowDetail));
        _list.KeyDown += (s, e) =>
        {
            if (e is { Control: true, KeyCode: Keys.C }) CopySelectedUrl();
        };

        _menu.Items.Add("Copy URL", null, (s, e) => CopySelectedUrl());
        _menu.Items.Add("Clear network", null, (s, e) => clear());
        _list.ContextMenuStrip = _menu;

        _detail.Dock = DockStyle.Bottom;
        _detail.Height = monoFont.Height * 6;
        _detail.Multiline = true;
        _detail.ReadOnly = true;
        _detail.ScrollBars = ScrollBars.Vertical;
        _detail.BorderStyle = BorderStyle.None;
        _detail.BackColor = Color.FromArgb(245, 247, 250);
        _detail.Font = monoFont;
        _detail.Visible = _splitter.Visible = false;

        Controls.Add(_list);
        Controls.Add(_splitter);
        Controls.Add(_detail);
        Controls.Add(bar);
    }

    private FetchRecord? Selected => _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as FetchRecord : null;

    public void ShowRecords(IReadOnlyList<FetchRecord> records)
    {
        _records = records;
        Rebuild();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _menu.Dispose();
        base.Dispose(disposing);
    }

    private static bool Failed(FetchRecord record) => record.StatusCode is not int code || code >= 400;

    private static double DurationMs(FetchRecord record) =>
        Math.Max(0, (record.CompletedUtc - record.StartedUtc).TotalMilliseconds);

    private static (string Name, string Domain) Split(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return (url, "");
        string name = uri.AbsolutePath.TrimEnd('/');
        name = name[(name.LastIndexOf('/') + 1)..];
        return (name.Length == 0 ? "/" : name + uri.Query, uri.Host);
    }

    private void CopySelectedUrl()
    {
        if (Selected is { } record) _copy(record.Url);
    }

    private void ShowDetail()
    {
        var record = Selected;
        _detail.Visible = _splitter.Visible = record != null;
        if (record == null)
        {
            _detail.Text = "";
            return;
        }

        _detail.Text = string.Join(Environment.NewLine,
            record.Url,
            $"Status:   {(record.StatusCode is int code ? $"{code} " : "")}{record.Status}",
            $"Started:  {record.StartedUtc.ToLocalTime():HH:mm:ss.fff}",
            $"Duration: {DurationMs(record):0} ms");
        _list.SelectedItems[0].EnsureVisible();
    }

    private void Rebuild()
    {
        string needle = _filter.Text.Trim();
        var shown = _records
            .Where(r => r.Url.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .Where(r => !_failedOnly.Checked || Failed(r))
            .OrderBy(r => r.StartedUtc)
            .ToList();

        // The timeline covers every request, so filtering doesn't rescale the bars.
        _firstStart = _records.Count == 0 ? default : _records.Min(r => r.StartedUtc);
        _spanMs = _records.Count == 0 ? 1 : Math.Max(1, (_records.Max(r => r.CompletedUtc) - _firstStart).TotalMilliseconds);

        var selected = Selected;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var record in shown)
        {
            var (name, domain) = Split(record.Url);
            var item = new ListViewItem(new[]
            {
                name,
                record.StatusCode?.ToString() ?? "failed",
                domain,
                $"{DurationMs(record):0} ms",
                ""
            }) { Tag = record };
            _list.Items.Add(item);
            if (ReferenceEquals(record, selected)) item.Selected = true;
        }
        _list.EndUpdate();
        ShowDetail();

        int failures = _records.Count(Failed);
        _totals.Text = $"{shown.Count} of {_records.Count} requests  ·  {failures} failed" +
                       (_records.Count == 0 ? "" : $"  ·  {_spanMs:0} ms span");
    }

    private void DrawCell(object? sender, DrawListViewSubItemEventArgs e)
    {
        if (e.Item?.Tag is not FetchRecord record || e.SubItem == null) return;

        // Column 0 reports the bounds of the whole row, so take its width from the header.
        var cell = e.Bounds;
        if (e.ColumnIndex == 0) cell.Width = _list.Columns[0].Width;

        using (var background = new SolidBrush(e.Item.Selected ? InspectorColors.Selection : _list.BackColor))
            e.Graphics.FillRectangle(background, cell);

        if (e.ColumnIndex != WaterfallColumn)
        {
            var color = Failed(record) ? Color.FromArgb(160, 30, 30) : _list.ForeColor;
            var align = e.Header?.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left;
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, _list.Font, Rectangle.Inflate(cell, -4, 0), color,
                align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine);
            return;
        }

        int track = cell.Width - 8;
        if (track <= 0) return;
        double offset = (record.StartedUtc - _firstStart).TotalMilliseconds / _spanMs;
        int width = Math.Max(2, (int)(DurationMs(record) / _spanMs * track));
        int x = cell.X + 4 + Math.Min((int)(offset * track), Math.Max(0, track - width));
        using var bar = new SolidBrush(Failed(record) ? Color.FromArgb(205, 80, 80) : Color.FromArgb(80, 140, 210));
        e.Graphics.FillRectangle(bar, x, cell.Y + cell.Height / 4, width, Math.Max(2, cell.Height / 2));
    }
}
