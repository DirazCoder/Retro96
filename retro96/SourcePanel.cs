using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using ScintillaNET;
using FetchRecord = Retro96.Engine.Network.ResourceLoader.FetchRecord;

namespace Retro96;

/// <summary>Sources tab: file tree beside the editable page source or a read-only view of a loaded file.</summary>
internal sealed class SourcePanel : UserControl
{
    private readonly Scintilla _editor;
    private readonly Scintilla _viewer = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly TreeView _files = new();
    private readonly TreeNode _pageNode = new("Page source");
    private readonly ToolStripButton _format;
    private readonly ToolStripButton _wrap;
    private readonly Font _monoFont;
    private FetchRecord? _viewing;
    private bool _dirty;
    private readonly ToolStripButton _apply;
    private readonly ToolStripButton _revert;
    private readonly ToolStripTextBox _find = new() { AutoSize = false };
    private readonly ToolStripLabel _findResult = new();
    private readonly ToolStripLabel _caret = new();
    private readonly ToolStripLabel _state = new() { Alignment = ToolStripItemAlignment.Right };

    public SourcePanel(Scintilla editor, Font monoFont, Action apply, Action revert, Action format)
    {
        _editor = editor;
        _monoFont = monoFont;
        Dock = DockStyle.Fill;
        BackColor = Color.White;

        _apply = new ToolStripButton("Apply", null, (s, e) => apply()) { ToolTipText = "Apply edits to the page (Ctrl+S)" };
        _revert = new ToolStripButton("Revert", null, (s, e) => revert()) { ToolTipText = "Discard unapplied edits" };
        _format = new ToolStripButton("Format", null, (s, e) => format());
        _wrap = new ToolStripButton("Wrap") { CheckOnClick = true, Checked = editor.WrapMode != WrapMode.None };
        _wrap.CheckedChanged += (s, e) => _editor.WrapMode = _viewer.WrapMode = _wrap.Checked ? WrapMode.Word : WrapMode.None;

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
            _apply, _revert, new ToolStripSeparator(), _format, _wrap, new ToolStripSeparator(), _find,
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

        foreach (var view in new[] { _editor, _viewer })
        {
            EnableFolding(view);
            view.UpdateUI += (s, e) => ShowCaret();
            view.TextChanged += (s, e) => FitLineNumbers(view);
        }
        _viewer.Margins[0].Type = MarginType.Number;

        _files.Dock = DockStyle.Left;
        _files.Width = monoFont.Height * 14;
        _files.BorderStyle = System.Windows.Forms.BorderStyle.None;
        _files.HideSelection = false;
        _files.ShowNodeToolTips = true;
        _files.Nodes.Add(_pageNode);
        _files.SelectedNode = _pageNode;
        _files.AfterSelect += (s, e) =>
        {
            // Domain folders have no file of their own, so leave the current view up.
            if (e.Node == _pageNode) Open(null);
            else if (e.Node?.Tag is FetchRecord record) Open(record);
        };

        Controls.Add(_editor);
        Controls.Add(_viewer);
        Controls.Add(new Splitter { Dock = DockStyle.Left, BackColor = Color.FromArgb(222, 226, 232) });
        Controls.Add(_files);
        Controls.Add(status);
        Controls.Add(bar);

        SetDirty(false);
        ShowCaret();
    }

    public void SetDirty(bool dirty)
    {
        _dirty = dirty;
        _pageNode.Text = dirty ? "● Page source" : "Page source";
        ShowState();
    }

    /// <summary>Rebuilds the tree from the loader history, grouped by host.</summary>
    public void ShowFiles(IReadOnlyList<FetchRecord> history)
    {
        var files = history
            .Where(r => r.TextBody != null)
            .GroupBy(r => r.Url)
            .Select(g => g.Last())
            .OrderBy(r => r.Url, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var listed = _files.Nodes.Cast<TreeNode>()
            .SelectMany(host => host.Nodes.Cast<TreeNode>())
            .Select(node => (FetchRecord)node.Tag!);
        if (listed.SequenceEqual(files, ReferenceEqualityComparer.Instance)) return;

        string? openUrl = _viewing?.Url;
        TreeNode selected = _pageNode;

        _files.BeginUpdate();
        _files.Nodes.Clear();
        _files.Nodes.Add(_pageNode);
        foreach (var host in files.GroupBy(r => Describe(r.Url).Host).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var folder = _files.Nodes.Add(host.Key);
            foreach (var record in host)
            {
                var node = new TreeNode(Describe(record.Url).Name) { Tag = record, ToolTipText = record.Url };
                folder.Nodes.Add(node);
                if (record.Url == openUrl) selected = node;
            }
            folder.Expand();
        }
        _files.SelectedNode = selected;
        _files.EndUpdate();

        // The open file is gone after a navigation; fall back to the page.
        if (selected == _pageNode) Open(null);
    }

    private Scintilla Active => _viewing == null ? _editor : _viewer;

    private static (string Host, string Name) Describe(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return ("(other)", url);
        string path = uri.AbsolutePath.TrimStart('/');
        return (uri.Host, (path.Length == 0 ? "/" : path) + uri.Query);
    }

    private void Open(FetchRecord? record)
    {
        if (ReferenceEquals(record, _viewing)) return;
        _viewing = record;

        if (record?.TextBody != null)
        {
            SourceStyles.Apply(_viewer, _monoFont, LexerFor(record.Url));
            // A new lexer starts with its properties unset, so folding has to be switched on again.
            EnableFolding(_viewer);
            _viewer.ReadOnly = false;
            _viewer.Text = Engine.Network.BodyDecoder.Decode(record.TextBody, record.Charset, null);
            _viewer.ReadOnly = true;
            _viewer.SetSelection(0, 0);
            _viewer.ScrollCaret();
        }

        _viewer.Visible = record != null;
        _editor.Visible = record == null;
        _findResult.Text = "";
        ShowState();
        ShowCaret();
    }

    private static string LexerFor(string url)
    {
        string path = url.Split('?', '#')[0];
        if (path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)) return "css";
        if (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) return "cpp";
        if (path.EndsWith(".vbs", StringComparison.OrdinalIgnoreCase)) return "vbscript";
        return "hypertext";
    }

    private void ShowState()
    {
        bool onPage = _viewing == null;
        _apply.Enabled = _revert.Enabled = onPage && _dirty;
        _format.Enabled = onPage;
        _state.Text = !onPage ? "Read-only" : _dirty ? "● Unapplied edits" : "Matches the page";
        _state.ForeColor = onPage && _dirty ? Color.FromArgb(128, 78, 0) : InspectorColors.Muted;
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
        var view = Active;
        int position = view.CurrentPosition;
        _caret.Text = $"Ln {view.LineFromPosition(position) + 1}, Col {view.GetColumn(position) + 1}  ·  " +
                      $"{view.Lines.Count} lines";
    }

    // keepCurrent lets a match grow as the reader types instead of jumping to the next one.
    private void Find(bool forward, bool keepCurrent = false)
    {
        var view = Active;
        string needle = _find.Text;
        if (needle.Length == 0)
        {
            _findResult.Text = "";
            view.SetEmptySelection(view.SelectionStart);
            return;
        }

        int from = forward && !keepCurrent ? view.SelectionEnd : view.SelectionStart;
        int found = Search(view, needle, from, forward ? view.TextLength : 0);
        if (found < 0)
            found = forward ? Search(view, needle, 0, view.TextLength) : Search(view, needle, view.TextLength, 0);

        _findResult.Text = found < 0 ? "No matches" : "";
        if (found < 0)
        {
            view.SetEmptySelection(view.SelectionStart);
            return;
        }

        view.Lines[view.LineFromPosition(found)].EnsureVisible();
        view.SetSelection(view.TargetEnd, view.TargetStart);
        view.ScrollCaret();
    }

    // Scintilla searches backwards when the target start is past its end.
    private static int Search(Scintilla view, string needle, int start, int end)
    {
        view.TargetStart = start;
        view.TargetEnd = end;
        view.SearchFlags = SearchFlags.None;
        return view.SearchInTarget(needle);
    }

    private static void FitLineNumbers(Scintilla view) =>
        view.Margins[0].Width = view.TextWidth(Style.LineNumber,
            new string('9', Math.Max(3, view.Lines.Count.ToString().Length) + 1));

    private void EnableFolding(Scintilla view)
    {
        view.SetProperty("fold", "1");
        view.SetProperty("fold.html", "1");

        var margin = view.Margins[2];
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
            view.Markers[marker].Symbol = symbol;
            view.Markers[marker].SetForeColor(Color.White);
            view.Markers[marker].SetBackColor(InspectorColors.Muted);
        }

        view.AutomaticFold = AutomaticFold.Show | AutomaticFold.Click | AutomaticFold.Change;
    }
}
