using System;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Windows.Forms;
using System.Globalization;
using WinFormsTimer = System.Windows.Forms.Timer;
using EngColor = Retro96.Drawing.Color;
using EngColorTranslator = Retro96.Drawing.ColorTranslator;
using EngRectangleF = Retro96.Drawing.RectangleF;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Layout;
using AngleSharp.Html;
using AngleSharp.Html.Parser;
using ScintillaNET;

namespace Retro96;

/// <summary>Interactive DOM, style and layout inspector for the current page.</summary>
public class PageInspector : Form
{
    private sealed record ConsoleLine(string Level, string Message, DateTime Timestamp);

    private sealed class SourceEditor : Scintilla
    {
        public event Action? ApplyRequested;

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if ((keyData & Keys.KeyCode) == Keys.S &&
                (keyData & Keys.Control) == Keys.Control)
            {
                ApplyRequested?.Invoke();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    private static readonly List<ConsoleLine> ConsoleLines = new();

    /// <summary>Recent console entries (level, message) for tests and
    /// diagnostics — the same sink ReportVbsError publishes to.</summary>
    public static IReadOnlyList<(string Level, string Message)> RecentConsole
    {
        get
        {
            lock (ConsoleLock)
                return ConsoleLines.Select(l => (l.Level, l.Message)).ToList();
        }
    }
    private static readonly object ConsoleLock = new();
    private static event Action? ConsoleUpdated;
    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "br", "img", "meta", "link", "input", "hr"
    };

    // FIX: fonts were allocated per control and never disposed — Control.Dispose
    // does NOT dispose Font.  Two shared instances, disposed with the form.
    private readonly Font _uiFont = new("Segoe UI", 9f);
    private readonly Font _monoFont = new("Consolas", 9f);

    // FIX: ContextMenuStrip assigned via Control.ContextMenuStrip is not owned
    // by the control — its native handle lived until finalization.  Tracked
    // and disposed with the form.
    private readonly List<ContextMenuStrip> _contextMenus = new();

    // FIX: full-DOM search ran on every keystroke (InnerText aggregation per
    // element) — debounced.  Console rebuilds coalesced the same way.
    private readonly WinFormsTimer _searchDebounce = new() { Interval = 250 };
    private readonly WinFormsTimer _consoleCoalesce = new() { Interval = 120 };

    private readonly BrowserCanvas _canvas;
    private readonly TreeView _tree = new();
    private readonly ListView _attrs = new();
    private readonly TextBox _computed = new();
    private readonly TextBox _boxInfo = new();
    private readonly TextBox _source = new();
    private readonly ListView _console = new();
    private readonly TextBox _consoleFilter = new();
    private readonly SourceEditor _sources = new();
    private readonly ListView _network = new();
    private readonly ToolStripTextBox _search = new();
    private readonly ToolStripLabel _selectionLabel = new();
    private ToolStripButton? _applySourceButton;
    private Button? _applySourcePanelButton;
    private readonly Label _summary = new();
    private readonly Label _crumbs = new();
    private readonly CheckBox _showBoxes = new();
    private sealed record FrameChoice(string Label, BrowserCanvas.FrameView? View)
    {
        public override string ToString() => Label;
    }

    private readonly ToolStripComboBox _framePicker = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    // Null means the top document.
    private BrowserCanvas.FrameView? _frame;
    private DomDocument? InspectedPage => _frame?.Document ?? _canvas.PageDocument;
    private DomElement? _current;
    private int _elementCount;
    private bool _sourceDirty;
    private bool _loadingSource;
    private bool _applyingSource;
    private bool _sourceLoaded;
    private string _loadedSourceText = "";
    private DomDocument? _sourceDocument;
    private DomDocument? _inspectedDocument;
    private int _activeTab;

    public static void PublishConsole(string level, string message, DateTime timestamp)
    {
        lock (ConsoleLock)
        {
            ConsoleLines.Add(new ConsoleLine(level, message, timestamp));
            if (ConsoleLines.Count > 500) ConsoleLines.RemoveAt(0);
        }
        ConsoleUpdated?.Invoke();
    }

    public PageInspector(BrowserCanvas canvas, DomElement? initialElement,
        BrowserCanvas.FrameView? initialFrame = null)
    {
        _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
        _frame = initialFrame;

        Text = "Retro96 Inspector";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(980, 650);
        MinimumSize = new Size(620, 400);
        ShowInTaskbar = false;
        Font = _uiFont;
        BackColor = SystemColors.Control;
        ForeColor = Color.FromArgb(35, 42, 52);

        var commands = new ToolStrip
        {
            Dock = DockStyle.Fill,
            CanOverflow = true,
            GripStyle = ToolStripGripStyle.Hidden,
            Padding = new Padding(5, 2, 5, 2)
        };
        var findCommands = new ToolStrip
        {
            Dock = DockStyle.Fill,
            CanOverflow = true,
            GripStyle = ToolStripGripStyle.Hidden,
            Padding = new Padding(5, 2, 5, 2)
        };
        var refresh = new ToolStripButton("Refresh");
        var expand = new ToolStripButton("Expand all");
        var collapse = new ToolStripButton("Collapse all");
        var parent = new ToolStripButton("Parent");
        var copy = new ToolStripButton("Copy details");
        var clearConsole = new ToolStripButton("Clear console");
        var clearNetwork = new ToolStripButton("Clear network");
        var applySource = new ToolStripButton("Apply source");
        _applySourceButton = applySource;
        applySource.Enabled = false;
        applySource.ToolTipText = "Apply edited source to the current page (Ctrl+S)";
        _showBoxes.Text = "Outline boxes";
        _showBoxes.AutoSize = true;
        _showBoxes.Checked = canvas.ShowBoxOutlines;
        _search.AutoSize = false;
        _search.Width = 190;
        _search.ToolTipText = "Find a tag, id, class, or text";
        _selectionLabel.Alignment = ToolStripItemAlignment.Right;
        _selectionLabel.ForeColor = SystemColors.GrayText;

        commands.Items.Add(refresh);
        commands.Items.Add(new ToolStripSeparator());
        commands.Items.Add(expand);
        commands.Items.Add(collapse);
        commands.Items.Add(new ToolStripSeparator());
        commands.Items.Add(parent);
        commands.Items.Add(copy);
        commands.Items.Add(new ToolStripSeparator());
        commands.Items.Add(clearConsole);
        commands.Items.Add(clearNetwork);
        commands.Items.Add(new ToolStripSeparator());
        commands.Items.Add(applySource);

        findCommands.Items.Add(new ToolStripLabel("Frame:"));
        findCommands.Items.Add(_framePicker);
        findCommands.Items.Add(new ToolStripSeparator());
        findCommands.Items.Add(new ToolStripLabel("Find:"));
        findCommands.Items.Add(_search);
        findCommands.Items.Add(new ToolStripSeparator());
        findCommands.Items.Add(new ToolStripControlHost(_showBoxes));
        findCommands.Items.Add(_selectionLabel);

        refresh.Click += (s, e) => RefreshInspector();
        expand.Click += (s, e) => _tree.ExpandAll();
        collapse.Click += (s, e) => _tree.CollapseAll();
        parent.Click += (s, e) => SelectElement(_current?.Parent as DomElement);
        copy.Click += (s, e) => CopyDetails();
        clearConsole.Click += (s, e) =>
        {
            lock (ConsoleLock) ConsoleLines.Clear();
            RefreshToolTab(1);
        };
        clearNetwork.Click += (s, e) =>
        {
            _canvas.ResourceLoader?.ClearHistory();
            RefreshToolTab(3);
        };
        applySource.Click += (s, e) => ApplySource();
        _showBoxes.CheckedChanged += (s, e) => _canvas.SetBoxOutlines(_showBoxes.Checked);
        // FIX: debounced — the search is a full-DOM scan with per-element
        // InnerText aggregation; running it per keystroke stalled typing
        // on large pages.
        _search.TextChanged += (s, e) => { _searchDebounce.Stop(); _searchDebounce.Start(); };
        _searchDebounce.Tick += (s, e) => { _searchDebounce.Stop(); FindInTree(_search.Text); };

        _tree.Dock = DockStyle.Fill;
        _tree.HideSelection = false;
        _tree.ShowLines = true;
        _tree.ShowNodeToolTips = true;
        _tree.BackColor = Color.White;
        _tree.AfterSelect += (s, e) => ShowElement(e.Node?.Tag as DomElement);
        _tree.NodeMouseDoubleClick += (s, e) => e.Node?.Toggle();
        // FIX: tooltips are computed lazily on hover.  The old eager
        // MakeNode tooltip called Describe(element) — which serializes ALL
        // descendant text — for EVERY node, making BuildTree O(n²) on
        // text-heavy pages.
        _tree.NodeMouseHover += (s, e) =>
        {
            if (e.Node?.Tag is DomElement el && e.Node.ToolTipText.Length == 0)
                e.Node.ToolTipText = el.Children.Count > 500 ? LabelFor(el) : Describe(el);
        };
        _tree.NodeMouseClick += (s, e) =>
        {
            if (e.Button == MouseButtons.Right) _tree.SelectedNode = e.Node;
        };
        _tree.ContextMenuStrip = BuildTreeMenu();

        _attrs.View = View.Details;
        _attrs.Dock = DockStyle.Fill;
        _attrs.FullRowSelect = true;
        _attrs.GridLines = true;
        _attrs.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _attrs.Columns.Add("Name", 170);
        _attrs.Columns.Add("Value", 520);

        ConfigureTextBox(_computed);
        ConfigureTextBox(_boxInfo);
        ConfigureTextBox(_source);
        ConfigureConsoleList();
        ConfigureSourceEditor();
        _sources.Insert += (s, e) =>
        {
            if (_loadingSource) return;
            UpdateSourceDirtyState();
        };
        _sources.Delete += (s, e) =>
        {
            if (_loadingSource) return;
            UpdateSourceDirtyState();
        };
        _sources.ApplyRequested += ApplySource;
        _sources.MouseDown += (s, e) =>
        {
            if (!_sources.Focused) _sources.Focus();
        };
        ConfigureNetworkList();
        _sources.ContextMenuStrip = BuildTextMenu(_sources);
        _network.ContextMenuStrip = BuildNetworkMenu();

        _summary.AutoSize = false;
        _summary.Dock = DockStyle.Top;
        _summary.Height = 60;
        _summary.Padding = new Padding(12, 4, 12, 4);
        _summary.TextAlign = ContentAlignment.MiddleLeft;
        _summary.AutoEllipsis = true;
        _summary.Font = _uiFont;
        _summary.BackColor = Color.FromArgb(245, 247, 250);

        _crumbs.Dock = DockStyle.Bottom;
        _crumbs.AutoSize = false;
        _crumbs.Height = 28;
        _crumbs.TextAlign = ContentAlignment.MiddleLeft;
        _crumbs.Padding = new Padding(12, 0, 12, 0);
        _crumbs.AutoEllipsis = true;
        _crumbs.ForeColor = Color.FromArgb(80, 90, 105);
        _crumbs.BackColor = Color.FromArgb(235, 238, 243);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            FixedPanel = FixedPanel.Panel1
        };
        split.Panel1.Controls.Add(_tree);
        split.Panel2.Controls.Add(BuildElementDetails());

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(MakeTab("Elements", split));
        tabs.TabPages.Add(MakeTab("Console", BuildConsoleView()));
        tabs.TabPages.Add(MakeTab("Sources", BuildSourceView()));
        tabs.TabPages.Add(MakeTab("Network", _network));
        tabs.SelectedIndexChanged += (s, e) =>
        {
            _activeTab = tabs.SelectedIndex;

            // Console history is retained statically so scripts that run
            // during page load are not lost when DevTools/Inspector is opened
            // afterwards. Always rebuild the list when the tab becomes active;
            // the old dirty-only path left a brand-new Inspector showing an
            // empty console even though ConsoleLines already contained entries.
            if (_activeTab == 1)
            {
                RefreshConsole();
            }

            RefreshToolTab(_activeTab);
        };

        var toolbar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        toolbar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        toolbar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        toolbar.Controls.Add(commands, 0, 0);
        toolbar.Controls.Add(findCommands, 0, 1);

        Controls.Add(tabs);
        Controls.Add(_crumbs);
        Controls.Add(_summary);
        Controls.Add(toolbar);

        Load += (s, e) =>
        {
            split.Panel1MinSize = 220;
            split.Panel2MinSize = 300;
            int minimumDistance = split.Panel1MinSize;
            int maximumDistance = Math.Max(minimumDistance, split.ClientSize.Width - split.Panel2MinSize);
            split.SplitterDistance = Math.Min(350, maximumDistance);
        };

        RefreshFrameList();
        // Frames load and navigate without a PageChanged, so re-read on open.
        _framePicker.DropDown += (s, e) => RefreshFrameList();
        _framePicker.SelectedIndexChanged += (s, e) => SelectFrame();

        _canvas.PageChanged += OnPageChanged;
        ConsoleUpdated += OnConsoleUpdated;
        // FIX: coalesced console refresh — a fast logging loop (JS spamming
        // console.log) used to queue one full ListView rebuild per message.
        _consoleCoalesce.Tick += (s, e) =>
        {
            _consoleCoalesce.Stop();
            if (IsDisposed) return;
            if (_activeTab == 1) RefreshConsole();
        };
        FormClosed += (s, e) =>
        {
            if (_showBoxes.Checked) _canvas.SetBoxOutlines(false);
        };

        BuildTree();
        RefreshToolTab(0);
        if (initialElement != null) SelectElement(initialElement);
    }

    // FIX: full cleanup on dispose.  Control.Dispose does not dispose fonts,
    // ToolStrip-assigned context menus are not owned by their host control,
    // and the timers hold live handles.  Event unsubscription also lives
    // here (FormClosed missed the never-shown path).
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _canvas.PageChanged -= OnPageChanged;
            ConsoleUpdated -= OnConsoleUpdated;

            _searchDebounce.Dispose();
            _consoleCoalesce.Dispose();

            foreach (var menu in _contextMenus)
            {
                try { menu.Dispose(); } catch { /* already torn down */ }
            }
            _contextMenus.Clear();

            _uiFont.Dispose();
            _monoFont.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// FIX: one safe marshal helper.  The old OnPageChanged called
    /// BeginInvoke with no guards (throws InvalidOperationException when the
    /// handle isn't created yet, or during the disposed-race window), and
    /// OnConsoleUpdated caught only one of the two exception types.  Note
    /// InvokeRequired returns FALSE when there is no handle, so the handle
    /// check must come first.
    /// </summary>
    private void RunOnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            if (InvokeRequired) BeginInvoke(action);
            else action();
        }
        catch (ObjectDisposedException) { }      // disposed while queued or during teardown
        catch (InvalidOperationException) { }   // handle destroyed mid-flight
    }

    private ContextMenuStrip Track(ContextMenuStrip menu)
    {
        _contextMenus.Add(menu);
        return menu;
    }

    private Control BuildElementDetails()
    {
        var details = new TabControl { Dock = DockStyle.Fill };
        details.TabPages.Add(MakeTab("Attributes", _attrs));
        details.TabPages.Add(MakeTab("Computed style", _computed));
        details.TabPages.Add(MakeTab("Box model", _boxInfo));
        details.TabPages.Add(MakeTab("DOM text", _source));
        return details;
    }

    private Control BuildSourceView()
    {
        var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0) };
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 36,
            BackColor = Color.FromArgb(238, 241, 245),
            ColumnCount = 3,
            RowCount = 1,
            Padding = new Padding(4, 2, 4, 2)
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88f));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88f));
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        var formatSourceButton = new Button
        {
            Dock = DockStyle.Fill,
            Text = "Format",
            FlatStyle = FlatStyle.System,
            AutoSize = false,
            Margin = new Padding(3, 1, 1, 1),
            UseVisualStyleBackColor = true
        };
        formatSourceButton.Click += (s, e) => FormatSource();
        _applySourcePanelButton = new Button
        {
            Dock = DockStyle.Fill,
            Text = "Apply",
            Enabled = false,
            FlatStyle = FlatStyle.System,
            AutoSize = false,
            Margin = new Padding(3, 1, 1, 1),
            UseVisualStyleBackColor = true
        };
        _applySourcePanelButton.Click += (s, e) => ApplySource();
        var hint = new Label
        {
            Dock = DockStyle.Fill,
            Text = "Editable live page source — Format, then Ctrl+S or Apply",
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(5, 0, 0, 0),
            ForeColor = Color.FromArgb(75, 84, 96)
        };
        bar.Controls.Add(hint, 0, 0);
        bar.Controls.Add(formatSourceButton, 1, 0);
        bar.Controls.Add(_applySourcePanelButton, 2, 0);
        panel.Controls.Add(_sources);
        panel.Controls.Add(bar);
        return panel;
    }

    private void ConfigureTextBox(TextBox box)
    {
        box.Dock = DockStyle.Fill;
        box.Multiline = true;
        box.ReadOnly = true;
        box.ScrollBars = ScrollBars.Both;
        box.WordWrap = false;
        box.BackColor = Color.White;
        box.Font = _monoFont;
    }

    private void ConfigureSourceEditor()
    {
        _sources.Dock = DockStyle.Fill;
        _sources.ReadOnly = false;
        _sources.Enabled = true;
        _sources.TabStop = true;
        _sources.TabIndex = 0;
        _sources.CausesValidation = false;
        _sources.BorderStyle = ScintillaNET.BorderStyle.FixedSingle;
        _sources.BackColor = Color.White;
        _sources.ForeColor = Color.FromArgb(30, 35, 42);
        _sources.LexerName = "hypertext";
        _sources.StyleResetDefault();
        _sources.Styles[Style.Default].Font = _monoFont.Name;
        _sources.Styles[Style.Default].Size = (int)_monoFont.Size;
        _sources.Styles[Style.Default].ForeColor = Color.FromArgb(30, 35, 42);
        _sources.Styles[Style.Default].BackColor = Color.White;
        _sources.StyleClearAll();
        _sources.Styles[Style.Html.Tag].ForeColor = Color.FromArgb(0, 92, 175);
        _sources.Styles[Style.Html.TagEnd].ForeColor = Color.FromArgb(0, 92, 175);
        _sources.Styles[Style.Html.Attribute].ForeColor = Color.FromArgb(121, 82, 16);
        _sources.Styles[Style.Html.AttributeUnknown].ForeColor = Color.FromArgb(121, 82, 16);
        _sources.Styles[Style.Html.Value].ForeColor = Color.FromArgb(163, 21, 21);
        _sources.Styles[Style.Html.DoubleString].ForeColor = Color.FromArgb(163, 21, 21);
        _sources.Styles[Style.Html.SingleString].ForeColor = Color.FromArgb(163, 21, 21);
        _sources.Styles[Style.Html.Comment].ForeColor = Color.FromArgb(0, 128, 0);
        _sources.Styles[Style.Html.Entity].ForeColor = Color.FromArgb(176, 75, 120);
        _sources.Styles[Style.LineNumber].ForeColor = Color.FromArgb(120, 128, 140);
        _sources.Styles[Style.LineNumber].BackColor = Color.FromArgb(245, 247, 250);
        _sources.Margins[0].Type = MarginType.Number;
        _sources.Margins[0].Width = 42;
        _sources.WrapMode = WrapMode.Word;
        _sources.TabWidth = 2;
        _sources.IndentWidth = 2;
        _sources.UseTabs = false;
        _sources.TabIndents = false;
        _sources.ScrollWidthTracking = true;
    }

    private void ConfigureConsoleList()
    {
        _console.Dock = DockStyle.Fill;
        _console.View = View.Details;
        _console.FullRowSelect = true;
        _console.GridLines = false;
        _console.HideSelection = false;
        _console.BackColor = Color.White;
        _console.ForeColor = Color.FromArgb(35, 42, 52);
        _console.Font = _monoFont;
        _console.Columns.Add("Time", 78);
        _console.Columns.Add("Level", 72);
        _console.Columns.Add("Message", 680);
    }

    private Control BuildConsoleView()
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(0) };
        _consoleFilter.Dock = DockStyle.Top;
        _consoleFilter.Height = 30;
        _consoleFilter.BorderStyle = System.Windows.Forms.BorderStyle.FixedSingle;
        _consoleFilter.BackColor = Color.White;
        _consoleFilter.ForeColor = Color.FromArgb(35, 42, 52);
        _consoleFilter.Font = _uiFont;
        _consoleFilter.PlaceholderText = "Filter console messages...";
        _consoleFilter.TextChanged += (s, e) => RefreshConsole();
        panel.Controls.Add(_console);
        panel.Controls.Add(_consoleFilter);
        _console.ContextMenuStrip = BuildConsoleMenu();
        return panel;
    }

    private static TabPage MakeTab(string title, Control content)
    {
        var page = new TabPage(title) { Padding = new Padding(5) };
        page.Controls.Add(content);
        return page;
    }

    private void ConfigureNetworkList()
    {
        _network.View = View.Details;
        _network.Dock = DockStyle.Fill;
        _network.FullRowSelect = true;
        _network.GridLines = true;
        _network.Columns.Add("URL", 420);
        _network.Columns.Add("Status", 180);
        _network.Columns.Add("Time", 90);
        _network.Columns.Add("Duration", 90);
    }

    private ContextMenuStrip BuildConsoleMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Copy message", null, (s, e) =>
        {
            if (_console.SelectedItems.Count > 0)
                SafeSetClipboard(string.Join(" ",
                    _console.SelectedItems[0].SubItems.Cast<ListViewItem.ListViewSubItem>().Select(x => x.Text)));
        });
        menu.Items.Add("Clear console", null, (s, e) =>
        {
            lock (ConsoleLock) ConsoleLines.Clear();
            RefreshConsole();
        });
        return Track(menu);
    }

    private ContextMenuStrip BuildTextMenu(SourceEditor textBox)
    {
        var menu = new ContextMenuStrip();
        if (!textBox.ReadOnly)
        {
            menu.Items.Add("Undo", null, (s, e) => { if (textBox.CanUndo) textBox.Undo(); });
            menu.Items.Add("Cut", null, (s, e) => textBox.Cut());
            menu.Items.Add(new ToolStripSeparator());
        }
        menu.Items.Add("Copy", null, (s, e) => textBox.Copy());
        if (!textBox.ReadOnly) menu.Items.Add("Paste", null, (s, e) => textBox.Paste());
        menu.Items.Add("Select all", null, (s, e) => textBox.SelectAll());
        return Track(menu);
    }

    private ContextMenuStrip BuildTreeMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Opening += (s, e) => e.Cancel = _tree.SelectedNode?.Tag is not DomElement;
        menu.Items.Add("Inspect element", null, (s, e) => ShowElement(_tree.SelectedNode?.Tag as DomElement));
        menu.Items.Add("Copy selector", null, (s, e) =>
        {
            if (_tree.SelectedNode?.Tag is DomElement element)
                SafeSetClipboard(CssPath(element));
        });
        menu.Items.Add("Copy element details", null, (s, e) => CopyDetails());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Expand subtree", null, (s, e) => _tree.SelectedNode?.ExpandAll());
        menu.Items.Add("Collapse subtree", null, (s, e) => _tree.SelectedNode?.Collapse(false));
        return Track(menu);
    }

    private ContextMenuStrip BuildNetworkMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Copy URL", null, (s, e) =>
        {
            if (_network.SelectedItems.Count > 0)
                SafeSetClipboard(_network.SelectedItems[0].SubItems[0].Text);
        });
        menu.Items.Add("Clear network", null, (s, e) =>
        {
            _canvas.ResourceLoader?.ClearHistory();
            RefreshToolTab(3);
        });
        return Track(menu);
    }

    private void RefreshToolTab(int tabIndex)
    {
        if (tabIndex == 1)
        {
            RefreshConsole();
        }
        else if (tabIndex == 2)
        {
            if (!_applyingSource && _sourceDirty) return;
            LoadPageSource();
        }
        else if (tabIndex == 3)
        {
            _network.BeginUpdate();
            _network.Items.Clear();
            var history = _canvas.ResourceLoader?.History;
            if (history != null)
            {
                foreach (var item in history)
                {
                    // FIX: in-flight requests have CompletedUtc = default
                    // (year 0001) — the duration column used to show a huge
                    // NEGATIVE millisecond value and the time column 00:00:00.
                    bool finished = item.CompletedUtc > DateTime.MinValue;
                    double duration = finished
                        ? (item.CompletedUtc - item.StartedUtc).TotalMilliseconds
                        : 0;
                    DateTime stamp = finished ? item.CompletedUtc : item.StartedUtc;
                    _network.Items.Add(new ListViewItem(new[]
                    {
                        item.Url,
                        item.StatusCode.HasValue ? $"{item.StatusCode} {item.Status}" : item.Status,
                        stamp.ToLocalTime().ToString("HH:mm:ss"),
                        finished ? $"{duration:0} ms" : "…"
                    }));
                }
            }
            _network.EndUpdate();
        }
    }

    private void RefreshFrameList()
    {
        var choices = new List<FrameChoice> { new("top", null) };
        choices.AddRange(_canvas.ListFrames().Select(f => new FrameChoice(f.Label, f.View)));
        if (choices.All(c => !ReferenceEquals(c.View, _frame))) _frame = null;
        _framePicker.Items.Clear();
        _framePicker.Items.AddRange(choices.ToArray<object>());
        _framePicker.SelectedIndex = choices.FindIndex(c => ReferenceEquals(c.View, _frame));
    }

    private void SelectFrame()
    {
        if (_framePicker.SelectedItem is not FrameChoice choice ||
            ReferenceEquals(choice.View, _frame))
            return;
        if (_sourceDirty)
        {
            _summary.Text = "Apply or undo the source edits before switching frames.";
            RefreshFrameList();
            return;
        }
        _frame = choice.View;
        ReloadDocumentViews();
    }

    private void ReloadDocumentViews()
    {
        _current = null;
        _sourceDirty = false;
        _sourceLoaded = false;
        _sourceDocument = null;
        BuildTree();
        RefreshToolTab(2);
    }

    private void LoadPageSource()
    {
        var document = InspectedPage;
        if (_sourceLoaded && ReferenceEquals(_sourceDocument, document)) return;

        _loadingSource = true;
        try
        {
            _sources.Text = BuildPageSource();
            _sources.SetSelection(0, 0);
        }
        finally
        {
            _loadingSource = false;
        }
        _sourceDirty = false;
        _loadedSourceText = _sources.Text;
        _sourceLoaded = true;
        _sourceDocument = document;
        if (_applySourceButton != null) _applySourceButton.Enabled = false;
        if (_applySourcePanelButton != null) _applySourcePanelButton.Enabled = false;
    }

    private void FormatSource()
    {
        string formatted = FormatHtml(_sources.Text);
        if (string.Equals(formatted, _sources.Text, StringComparison.Ordinal))
            return;

        _sources.Text = formatted;
        _sources.SetSelection(0, 0);
        _sources.GotoPosition(0);
        UpdateSourceDirtyState();
    }

    private void UpdateSourceDirtyState()
    {
        _sourceDirty = !string.Equals(_sources.Text, _loadedSourceText,
            StringComparison.Ordinal);
        if (_applySourceButton != null)
            _applySourceButton.Enabled = _sourceDirty;
        if (_applySourcePanelButton != null)
            _applySourcePanelButton.Enabled = _sourceDirty;
        if (_sourceDirty)
        {
            _summary.Text = "Source has unapplied edits. Press Ctrl+S or Apply source to update the current page.";
        }
    }

    private void OnConsoleUpdated() => RunOnUi(() =>
    {
        if (IsDisposed) return;
        _consoleCoalesce.Stop();
        _consoleCoalesce.Start();
    });

    private void RefreshConsole()
    {
        string filter = _consoleFilter.Text.Trim();
        ConsoleLine[] lines;
        lock (ConsoleLock) lines = ConsoleLines.ToArray();
        _console.BeginUpdate();
        _console.Items.Clear();
        foreach (var line in lines.Where(line => filter.Length == 0 ||
                     line.Message.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                     line.Level.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        {
            var item = new ListViewItem(new[] { line.Timestamp.ToString("HH:mm:ss"), line.Level.ToUpperInvariant(), line.Message });
            item.ForeColor = line.Level.Equals("error", StringComparison.OrdinalIgnoreCase) ? Color.FromArgb(176, 42, 42) :
                             line.Level.Equals("warn", StringComparison.OrdinalIgnoreCase) ? Color.FromArgb(151, 92, 0) :
                             _console.ForeColor;
            _console.Items.Add(item);
        }
        _console.EndUpdate();
        if (_console.Items.Count > 0) _console.Items[^1].EnsureVisible();
    }

    private async void ApplySource()
    {
        UpdateSourceDirtyState();
        if (!_sourceDirty)
        {
            _summary.Text = "There are no source edits to apply.";
            return;
        }

        _sourceDirty = false;
        _applyingSource = true;
        bool applied;
        string error;
        try
        {
            if (_frame == null)
                applied = _canvas.ApplyEditedSource(_sources.Text, out error);
            else
            {
                error = await _canvas.ApplyFrameSourceAsync(_frame, _sources.Text);
                applied = error.Length == 0;
            }
            if (IsDisposed) return;
        }
        finally
        {
            _applyingSource = false;
        }

        if (applied)
        {
            if (_applySourceButton != null) _applySourceButton.Enabled = false;
            if (_applySourcePanelButton != null) _applySourcePanelButton.Enabled = false;
            _current = null;
            _sourceLoaded = false;
            _sourceDocument = null;
            _inspectedDocument = null;
            BuildTree();
            LoadPageSource();
            RefreshToolTab(1);
            RefreshToolTab(3);
            string title = InspectedPage?.Title ?? "";
            _summary.Text = $"Source applied and page repainted — {(title.Length > 0 ? title : "Untitled")}.";
        }
        else
        {
            _sourceDirty = true;
            _summary.Text = "Source could not be applied.";
            MessageBox.Show(this, $"The edited source could not be applied to the current document.\r\n\r\n{error}",
                "Source editor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private string BuildPageSource()
    {
        var doc = InspectedPage;
        if (doc == null) return "No document loaded.";
        var sb = new StringBuilder();
        foreach (var node in doc.Children) AppendSource(sb, node);
        return FormatHtml(sb.ToString());
    }

    private static void AppendSource(StringBuilder sb, DomNode root)
    {
        var stack = new Stack<(DomNode Node, bool Closing)>();
        stack.Push((root, false));

        while (stack.Count > 0)
        {
            var (node, closing) = stack.Pop();
            if (node is DomElement element)
            {
                if (closing)
                {
                    sb.Append("</").Append(element.TagName).Append('>');
                    continue;
                }

                sb.Append('<').Append(element.TagName);
                foreach (var attr in element.Attrs.OrderBy(a => a.Key))
                    sb.Append(' ').Append(attr.Key).Append("=\"").Append(EscapeAttr(attr.Value)).Append('"');

                sb.Append('>');
                if (VoidElements.Contains(element.TagName))
                {
                    continue;
                }

                stack.Push((element, true));
                for (int i = element.Children.Count - 1; i >= 0; i--)
                    stack.Push((element.Children[i], false));
            }
            else if (node is DomText text)
            {
                string value = text.Data ?? "";
                var parent = text.Parent as DomElement;
                sb.Append(parent?.TagName is "script" or "style" ? value : EscapeText(value));
            }
            else if (node is DomComment comment)
            {
                // "--" is illegal inside an HTML comment — it would truncate
                // the comment on reparse.
                string value = (comment.Text ?? "").Replace("--", "- -");
                sb.Append("<!--").Append(value).Append("-->");
            }
        }
    }

    private static string FormatHtml(string html)
    {
        var document = new HtmlParser().ParseDocument(html);
        var builder = new StringBuilder(Math.Max(html.Length + 64, 256));
        using var writer = new StringWriter(builder, CultureInfo.InvariantCulture);
        document.ToHtml(writer, new PrettyMarkupFormatter
        {
            Indentation = "  ",
            NewLine = Environment.NewLine
        });
        return builder.ToString().TrimEnd('\r', '\n');
    }

    private static string EscapeText(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string EscapeAttr(string? value) =>
        (value ?? "").Replace("&", "&amp;").Replace("<", "&lt;")
                     .Replace(">", "&gt;").Replace("\"", "&quot;");

    private void OnPageChanged() => RunOnUi(OnPageChangedCore);

    private void OnPageChangedCore()
    {
        if (IsDisposed) return;

        RefreshFrameList();
        bool documentChanged = !ReferenceEquals(_inspectedDocument, InspectedPage);
        bool editingSource = !_applyingSource && _sourceDirty;
        if (documentChanged && !editingSource)
        {
            // FIX: _current pointed at an element of the OLD document —
            // BuildTree's trailing SelectElement(_current) then rendered the
            // previous page's element summary/attrs/style after navigation.
            _current = null;

            _sourceDirty = false;
            _sourceLoaded = false;
            _sourceDocument = null;
            BuildTree();
            RefreshToolTab(1);
            RefreshToolTab(2);
            RefreshToolTab(3);
        }
        else if (_current != null)
        {
            ShowElement(_current);
        }
    }

    private void RefreshInspector()
    {
        _canvas.Invalidate();
        RefreshFrameList();
        if (!ReferenceEquals(_inspectedDocument, InspectedPage)) ReloadDocumentViews();
        BuildTree();
        RefreshToolTab(1);
        RefreshToolTab(2);
        RefreshToolTab(3);
        if (_current != null) ShowElement(_current);
    }

    private void BuildTree()
    {
        _inspectedDocument = InspectedPage;
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        _elementCount = 0;
        var doc = InspectedPage;
        var html = doc?.ElementChildren().FirstOrDefault(e => e.TagName == "html")
                ?? doc?.ElementChildren().FirstOrDefault();
        if (html != null)
        {
            var root = MakeNode(html);
            _tree.Nodes.Add(root);
            AddChildren(html, root);
            root.Expand();
            foreach (TreeNode child in root.Nodes) child.Expand();
        }
        _tree.EndUpdate();
        _selectionLabel.Text = $"{_elementCount} elements";
        if (_current != null) SelectElement(_current);
        else ClearDetails();
    }

    private void ClearDetails()
    {
        _summary.Text = "No element selected.";
        _crumbs.Text = "";
        _attrs.BeginUpdate();
        _attrs.Items.Clear();
        _attrs.EndUpdate();
        _computed.Clear();
        _boxInfo.Clear();
        _source.Clear();
    }

    private TreeNode MakeNode(DomElement element)
    {
        _elementCount++;
        // FIX: no eager ToolTipText — see the NodeMouseHover handler in the
        // ctor (the eager Describe() made BuildTree O(n²)).
        return new TreeNode(LabelFor(element)) { Tag = element };
    }

    /// <summary>FIX: iterative — deep tag soup overflowed the recursive version.</summary>
    private void AddChildren(DomElement rootElement, TreeNode rootNode)
    {
        var pending = new Stack<(DomElement Element, TreeNode Node)>();
        pending.Push((rootElement, rootNode));
        while (pending.Count > 0)
        {
            var (element, node) = pending.Pop();
            foreach (var child in element.ElementChildren())
            {
                var childNode = MakeNode(child);
                node.Nodes.Add(childNode);
                pending.Push((child, childNode));
            }
        }
    }

    private static string LabelFor(DomElement element)
    {
        var label = "<" + element.TagName;
        var id = element.GetAttr("id");
        if (!string.IsNullOrWhiteSpace(id)) label += " #" + id;
        var cls = element.GetAttr("class");
        if (!string.IsNullOrWhiteSpace(cls)) label += " ." + cls.Replace(' ', '.');
        return label + ">";
    }

    private static string Describe(DomElement element)
    {
        // FIX: InnerText is nullable (every other consumer uses ?? "") —
        // this was a NullReferenceException on text-less elements.
        var text = (element.InnerText ?? "").Trim().Replace(Environment.NewLine, " ");
        return text.Length == 0 ? LabelFor(element) : LabelFor(element) + " - " + (text.Length > 80 ? text[..80] + "..." : text);
    }

    private static string CssPath(DomElement element)
    {
        var parts = new List<string>();
        for (DomNode? node = element; node is DomElement current; node = current.Parent)
        {
            string part = current.TagName;
            string? id = current.GetAttr("id");
            if (!string.IsNullOrWhiteSpace(id))
                part += "#" + id;
            else if (current.Parent is DomElement parent)
            {
                int index = parent.ElementChildren().TakeWhile(child => !ReferenceEquals(child, current)).Count() + 1;
                part += $":nth-child({index})";
            }
            parts.Add(part);
        }
        parts.Reverse();
        return string.Join(" > ", parts);
    }

    private void SelectElement(DomElement? element)
    {
        if (element == null) return;
        _current = element;
        var node = FindNode(_tree.Nodes, element);
        if (node != null)
        {
            _tree.SelectedNode = node;
            node.EnsureVisible();
        }
        ShowElement(element);
    }

    /// <summary>FIX: iterative — same deep-tree hardening.</summary>
    private static TreeNode? FindNode(TreeNodeCollection nodes, DomElement element)
    {
        var stack = new Stack<TreeNodeCollection>();
        stack.Push(nodes);
        while (stack.Count > 0)
        {
            var col = stack.Pop();
            foreach (TreeNode node in col)
            {
                if (ReferenceEquals(node.Tag, element)) return node;
                stack.Push(node.Nodes);
            }
        }
        return null;
    }

    private void FindInTree(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        string needle = text.Trim();
        var match = InspectedPage?.ElementDescendants().FirstOrDefault(e =>
        {
            if (LabelFor(e).Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
            // FIX: null-safe — InnerText is null for text-less elements.
            var inner = e.InnerText;
            return inner != null && inner.Contains(needle, StringComparison.OrdinalIgnoreCase);
        });
        if (match != null) SelectElement(match);
    }

    private void ShowElement(DomElement? element)
    {
        if (element == null) return;
        _current = element;
        var box = FindBox(element);
        var style = element.Style;
        // FIX: null-safe InnerText (was element.InnerText.Trim()).
        var text = (element.InnerText ?? "").Trim();
        var childCount = element.ElementChildren().Count();
        _summary.Text = $"{LabelFor(element)}\r\n{childCount} child elements   |   {element.Attrs.Count} attributes   |   " +
                        $"{(box == null ? "not laid out" : $"{box.BoxType} box {box.BorderRect.Width:0.#} x {box.BorderRect.Height:0.#}")}";
        _crumbs.Text = BuildBreadcrumbs(element);

        _attrs.BeginUpdate();
        _attrs.Items.Clear();
        foreach (var attr in element.Attrs.OrderBy(a => a.Key))
            _attrs.Items.Add(new ListViewItem(new[] { attr.Key, attr.Value }));
        _attrs.EndUpdate();

        _computed.Text = style == null ? "No computed style is available." : BuildStyleInfo(style);
        _boxInfo.Text = box == null ? "This element has no layout box (it may be display:none or not laid out yet)." : BuildBoxInfo(box);
        _source.Text = BuildDomInfo(element, text);
    }

    private static string BuildBreadcrumbs(DomElement element)
    {
        var parts = new List<string>();
        for (DomNode? node = element; node is DomElement current; node = current.Parent)
            parts.Add(LabelFor(current));
        parts.Reverse();
        return string.Join("  >  ", parts);
    }

    private static string BuildStyleInfo(ComputedStyle style)
    {
        var sb = new StringBuilder();
        sb.AppendLine("TYPOGRAPHY");
        sb.AppendLine($"  font-family       {string.Join(", ", style.FontFamily)}");
        sb.AppendLine($"  font-size         {style.FontSize:0.##} px");
        sb.AppendLine($"  font-weight       {style.FontWeight}    style: {style.FontStyle}");
        sb.AppendLine($"  color             {ColorName(style.Color)}");
        sb.AppendLine($"  text-align        {style.TextAlign}    white-space: {style.WhiteSpace}");
        sb.AppendLine($"  line-height       {style.LineHeight:0.##}");
        sb.AppendLine();
        sb.AppendLine("LAYOUT");
        sb.AppendLine($"  display           {style.Display}    visibility: {style.Visibility}");
        sb.AppendLine($"  position          {style.Position}    float: {style.Float}    z-index: " +
            $"{(style.ZIndexAuto ? "auto" : style.ZIndex.ToString(CultureInfo.InvariantCulture))}");
        sb.AppendLine($"  width / height    {Length(style.Width)} / {Length(style.Height)}");
        sb.AppendLine();
        sb.AppendLine("PAINT");
        sb.AppendLine($"  background        {ColorName(style.BackgroundColor)}");
        sb.AppendLine($"  background image  {style.BackgroundImage ?? "none"}");
        return sb.ToString();
    }

    private static string BuildBoxInfo(LayoutBox box)
    {
        var sb = new StringBuilder();
        sb.AppendLine("RECTANGLES (document coordinates)");
        AppendRect(sb, "margin", box.MarginRect);
        AppendRect(sb, "border", box.BorderRect);
        AppendRect(sb, "padding", box.PaddingRect);
        AppendRect(sb, "content", box.ContentRect);
        sb.AppendLine();
        sb.AppendLine("SPACING");
        sb.AppendLine($"  margin    {Edges(box.MarginTop, box.MarginRight, box.MarginBottom, box.MarginLeft)}");
        sb.AppendLine($"  border    {Edges(box.BorderTop, box.BorderRight, box.BorderBottom, box.BorderLeft)}");
        sb.AppendLine($"  padding   {Edges(box.PaddingTop, box.PaddingRight, box.PaddingBottom, box.PaddingLeft)}");
        sb.AppendLine();
        sb.AppendLine($"type      {box.BoxType}");
        sb.AppendLine($"float     {(box.IsFloated ? box.FloatSide.ToString() : "none")}");
        sb.AppendLine($"position  {(box.IsAbsolutelyPositioned ? "absolute" : "normal")}");
        return sb.ToString();
    }

    private static void AppendRect(StringBuilder sb, string name, EngRectangleF rect) =>
        sb.AppendLine($"  {name,-9} X={rect.X:0.##}, Y={rect.Y:0.##}, W={rect.Width:0.##}, H={rect.Height:0.##}");

    private static string BuildDomInfo(DomElement element, string text)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ELEMENT");
        sb.AppendLine($"  tag          {element.TagName}");
        sb.AppendLine($"  parent       {(element.Parent as DomElement)?.TagName ?? "(document)"}");
        sb.AppendLine($"  child nodes  {element.Children.Count}");
        sb.AppendLine($"  event hooks  {(element.EventHandlers.Count == 0 ? "none" : string.Join(", ", element.EventHandlers.Keys))}");
        sb.AppendLine();
        sb.AppendLine("INNER TEXT");
        sb.AppendLine(text.Length == 0 ? "(empty)" : text);
        return sb.ToString();
    }

    private void CopyDetails()
    {
        if (_current == null) return;
        SafeSetClipboard(_source.Text + "\r\n" + _computed.Text + "\r\n" + _boxInfo.Text);
    }

    private LayoutBox? FindBox(DomElement element)
    {
        var root = _frame?.RootBox ?? _canvas.RootBox;
        if (root == null) return null;
        if (ReferenceEquals(root.Element, element)) return root;
        // FIX: uses the shared hit-tester primitive the canvas uses, instead
        // of a private linear scan (consistent behaviour, one implementation).
        return Engine.Layout.HitTester.BoxForElement(root, element);
    }

    /// <summary>
    /// FIX: the clipboard is routinely held by other processes — bare
    /// Clipboard.SetText calls (copy selector, console copy, network copy)
    /// could throw an unhandled exception into the UI.
    /// </summary>
    private static void SafeSetClipboard(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); }
        catch { /* clipboard busy — drop silently */ }
    }

    private static string ColorName(EngColor color) =>
        color == EngColor.Transparent ? "transparent" : EngColorTranslator.ToHtml(color);

    private static string Length(float? value) => value.HasValue ? value.Value.ToString("0.##") + " px" : "auto";

    private static string Edges(float top, float right, float bottom, float left) =>
        $"top {top:0.##}, right {right:0.##}, bottom {bottom:0.##}, left {left:0.##}";
}