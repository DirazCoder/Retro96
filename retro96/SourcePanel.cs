using System;
using System.Drawing;
using System.Windows.Forms;
using ScintillaNET;

namespace Retro96;

/// <summary>Sources tab: edit actions and find above the page source editor, caret and edit state below it.</summary>
internal sealed class SourcePanel : UserControl
{
    private readonly Scintilla _editor;
    private readonly ToolStripButton _apply;
    private readonly ToolStripButton _revert;
    private readonly ToolStripTextBox _find = new() { AutoSize = false };
    private readonly ToolStripLabel _findResult = new();
    private readonly ToolStripLabel _caret = new();
    private readonly ToolStripLabel _state = new() { Alignment = ToolStripItemAlignment.Right };

    public SourcePanel(Scintilla editor, Font monoFont, Action apply, Action revert, Action format)
    {
        _editor = editor;
        Dock = DockStyle.Fill;
        BackColor = Color.White;

        _apply = new ToolStripButton("Apply", null, (s, e) => apply()) { ToolTipText = "Apply edits to the page (Ctrl+S)" };
        _revert = new ToolStripButton("Revert", null, (s, e) => revert()) { ToolTipText = "Discard unapplied edits" };
        var formatButton = new ToolStripButton("Format", null, (s, e) => format());
        var wrap = new ToolStripButton("Wrap") { CheckOnClick = true, Checked = editor.WrapMode != WrapMode.None };
        wrap.CheckedChanged += (s, e) => _editor.WrapMode = wrap.Checked ? WrapMode.Word : WrapMode.None;

        _find.Width = monoFont.Height * 14;
        _find.BorderStyle = System.Windows.Forms.BorderStyle.FixedSingle;
        _find.TextBox.PlaceholderText = "Find (Ctrl+F)";
        _find.TextChanged += (s, e) => Find(forward: true, keepCurrent: true);
        _find.KeyDown += (s, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            Find(forward: !e.Shift);
            e.SuppressKeyPress = true;
        };

        var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, BackColor = Color.White, Padding = new Padding(4, 2, 4, 2) };
        bar.Items.AddRange(new ToolStripItem[]
        {
            _apply, _revert, new ToolStripSeparator(), formatButton, wrap, new ToolStripSeparator(), _find,
            new ToolStripButton("Previous", null, (s, e) => Find(forward: false)),
            new ToolStripButton("Next", null, (s, e) => Find(forward: true)),
            _findResult
        });

        var status = new ToolStrip
        {
            Dock = DockStyle.Bottom,
            GripStyle = ToolStripGripStyle.Hidden,
            BackColor = Color.FromArgb(245, 247, 250),
            Padding = new Padding(8, 0, 8, 0)
        };
        status.Items.AddRange(new ToolStripItem[] { _caret, _state });
        _findResult.ForeColor = InspectorColors.Muted;
        _caret.ForeColor = InspectorColors.Muted;

        EnableFolding();
        _editor.UpdateUI += (s, e) => ShowCaret();
        _editor.TextChanged += (s, e) => FitLineNumbers();

        Controls.Add(_editor);
        Controls.Add(status);
        Controls.Add(bar);

        SetDirty(false);
        ShowCaret();
    }

    public void SetDirty(bool dirty)
    {
        _apply.Enabled = _revert.Enabled = dirty;
        _state.Text = dirty ? "● Unapplied edits" : "Matches the page";
        _state.ForeColor = dirty ? Color.FromArgb(128, 78, 0) : InspectorColors.Muted;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.F:
                _find.Focus();
                _find.SelectAll();
                return true;
            case Keys.F3:
                Find(forward: true);
                return true;
            case Keys.Shift | Keys.F3:
                Find(forward: false);
                return true;
            default:
                return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    private void ShowCaret()
    {
        int position = _editor.CurrentPosition;
        _caret.Text = $"Ln {_editor.LineFromPosition(position) + 1}, Col {_editor.GetColumn(position) + 1}  ·  " +
                      $"{_editor.Lines.Count} lines";
    }

    // keepCurrent lets a match grow as the reader types instead of jumping to the next one.
    private void Find(bool forward, bool keepCurrent = false)
    {
        string needle = _find.Text;
        if (needle.Length == 0)
        {
            _findResult.Text = "";
            return;
        }

        int from = forward && !keepCurrent ? _editor.SelectionEnd : _editor.SelectionStart;
        int found = Search(needle, from, forward ? _editor.TextLength : 0);
        if (found < 0)
            found = forward ? Search(needle, 0, _editor.TextLength) : Search(needle, _editor.TextLength, 0);

        _findResult.Text = found < 0 ? "No matches" : "";
        if (found < 0) return;

        _editor.Lines[_editor.LineFromPosition(found)].EnsureVisible();
        _editor.SetSelection(_editor.TargetEnd, _editor.TargetStart);
        _editor.ScrollCaret();
    }

    // Scintilla searches backwards when the target start is past its end.
    private int Search(string needle, int start, int end)
    {
        _editor.TargetStart = start;
        _editor.TargetEnd = end;
        _editor.SearchFlags = SearchFlags.None;
        return _editor.SearchInTarget(needle);
    }

    private void FitLineNumbers() =>
        _editor.Margins[0].Width = _editor.TextWidth(Style.LineNumber, new string('9', Math.Max(3, _editor.Lines.Count.ToString().Length) + 1));

    private void EnableFolding()
    {
        _editor.SetProperty("fold", "1");
        _editor.SetProperty("fold.html", "1");

        var margin = _editor.Margins[2];
        margin.Type = MarginType.Symbol;
        margin.Mask = Marker.MaskFolders;
        margin.Sensitive = true;
        margin.Width = Font.Height;

        foreach (var (marker, symbol) in new[]
        {
            (Marker.Folder, MarkerSymbol.BoxPlus),
            (Marker.FolderOpen, MarkerSymbol.BoxMinus),
            (Marker.FolderEnd, MarkerSymbol.BoxPlusConnected),
            (Marker.FolderOpenMid, MarkerSymbol.BoxMinusConnected),
            (Marker.FolderMidTail, MarkerSymbol.TCorner),
            (Marker.FolderSub, MarkerSymbol.VLine),
            (Marker.FolderTail, MarkerSymbol.LCorner)
        })
        {
            _editor.Markers[marker].Symbol = symbol;
            _editor.Markers[marker].SetForeColor(Color.White);
            _editor.Markers[marker].SetBackColor(InspectorColors.Muted);
        }

        _editor.AutomaticFold = AutomaticFold.Show | AutomaticFold.Click | AutomaticFold.Change;
    }
}
