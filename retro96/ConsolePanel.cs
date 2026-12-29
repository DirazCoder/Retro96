using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Retro96;

internal sealed record ConsoleLine(string Level, string Message, DateTime Timestamp);

/// <summary>Console tab: level toggles, text filter, message list and the full text of the selection.</summary>
internal sealed class ConsolePanel : UserControl
{
    private readonly ToolStripButton _errors = Toggle();
    private readonly ToolStripButton _warnings = Toggle();
    private readonly ToolStripButton _logs = Toggle();
    private readonly ToolStripTextBox _filter = new() { AutoSize = false };
    private readonly BufferedListView _list = new();
    private readonly TextBox _detail = new();
    private readonly Splitter _splitter = new() { Dock = DockStyle.Bottom, BackColor = Color.FromArgb(222, 226, 232) };
    private readonly ContextMenuStrip _menu = new();
    private readonly Action<string> _copy;
    private IReadOnlyList<ConsoleLine> _lines = Array.Empty<ConsoleLine>();

    public ConsolePanel(Font monoFont, Action<string> copy, Action clear)
    {
        _copy = copy;
        Dock = DockStyle.Fill;
        BackColor = Color.White;

        var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, BackColor = Color.White, Padding = new Padding(4, 2, 4, 2) };
        _filter.Width = monoFont.Height * 16;
        _filter.BorderStyle = BorderStyle.FixedSingle;
        _filter.TextBox.PlaceholderText = "Filter messages";
        _filter.TextChanged += (s, e) => Rebuild();
        foreach (var toggle in new[] { _errors, _warnings, _logs })
            toggle.CheckedChanged += (s, e) => Rebuild();
        bar.Items.AddRange(new ToolStripItem[]
        {
            _filter, new ToolStripSeparator(), _errors, _warnings, _logs, new ToolStripSeparator(),
            new ToolStripButton("Clear", null, (s, e) => clear())
        });

        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.BorderStyle = BorderStyle.None;
        _list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _list.Font = monoFont;
        _list.Columns.Add("Time", monoFont.Height * 6);
        _list.Columns.Add("Level", monoFont.Height * 5);
        _list.Columns.Add("Message", monoFont.Height * 40);
        _list.ClientSizeChanged += (s, e) => _list.Columns[2].Width = -2;
        // Deferred: moving the selection deselects first, and hiding the pane in between would shift the rows.
        _list.SelectedIndexChanged += (s, e) => BeginInvoke(new Action(ShowDetail));
        _list.KeyDown += (s, e) =>
        {
            if (e is { Control: true, KeyCode: Keys.C }) CopySelected();
        };

        _menu.Items.Add("Copy message", null, (s, e) => CopySelected());
        _menu.Items.Add("Clear console", null, (s, e) => clear());
        _list.ContextMenuStrip = _menu;

        _detail.Dock = DockStyle.Bottom;
        _detail.Height = monoFont.Height * 5;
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

    private ConsoleLine? Selected => _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as ConsoleLine : null;

    public void ShowLines(IReadOnlyList<ConsoleLine> lines)
    {
        _lines = lines;
        Rebuild();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _menu.Dispose();
        base.Dispose(disposing);
    }

    private static ToolStripButton Toggle() => new() { CheckOnClick = true, Checked = true };

    private static bool IsLevel(ConsoleLine line, string level) =>
        line.Level.Equals(level, StringComparison.OrdinalIgnoreCase);

    private void CopySelected()
    {
        if (Selected is { } line)
            _copy($"{line.Timestamp:HH:mm:ss} {line.Level.ToUpperInvariant()} {line.Message}");
    }

    private void ShowDetail()
    {
        var line = Selected;
        _detail.Text = line?.Message.ReplaceLineEndings(Environment.NewLine) ?? "";
        _detail.Visible = _splitter.Visible = line != null;
        if (line != null) _list.SelectedItems[0].EnsureVisible();
    }

    private void Rebuild()
    {
        int errorCount = _lines.Count(l => IsLevel(l, "error"));
        int warningCount = _lines.Count(l => IsLevel(l, "warn"));
        _errors.Text = $"Errors {errorCount}";
        _warnings.Text = $"Warnings {warningCount}";
        _logs.Text = $"Logs {_lines.Count - errorCount - warningCount}";

        string needle = _filter.Text.Trim();
        var selected = Selected;

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var line in _lines)
        {
            bool isError = IsLevel(line, "error"), isWarning = IsLevel(line, "warn");
            var toggle = isError ? _errors : isWarning ? _warnings : _logs;
            if (!toggle.Checked) continue;
            if (!line.Message.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                !line.Level.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;

            var item = new ListViewItem(new[]
            {
                line.Timestamp.ToString("HH:mm:ss"),
                line.Level.ToUpperInvariant(),
                line.Message.ReplaceLineEndings(" ")
            }) { Tag = line };
            if (isError)
            {
                item.BackColor = Color.FromArgb(253, 236, 236);
                item.ForeColor = Color.FromArgb(160, 30, 30);
            }
            else if (isWarning)
            {
                item.BackColor = Color.FromArgb(255, 246, 220);
                item.ForeColor = Color.FromArgb(128, 78, 0);
            }
            _list.Items.Add(item);
            if (ReferenceEquals(line, selected)) item.Selected = true;
        }
        _list.EndUpdate();

        ShowDetail();
        if (_list.SelectedItems.Count == 0)
        {
            // Follow new output only while the reader isn't parked on a message.
            if (_list.Items.Count > 0) _list.Items[^1].EnsureVisible();
        }
    }
}

internal sealed class BufferedListView : ListView
{
    // Without double buffering, rows flicker on rebuild and owner-drawn rows break up on hover.
    public BufferedListView() => DoubleBuffered = true;
}
