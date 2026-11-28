using System.Drawing;
using System.Windows.Forms;

namespace Retro96;

public partial class Form1
{
    private sealed record MenuEntry(string? Text, Action? Action, bool Enabled = true, string? ToolTip = null)
    {
        public bool IsSeparator => Text == null;
        public override string ToString() => Text ?? "";
    }

    private sealed class CompactMenuList : ListBox
    {
        private readonly Form1 _form;
        private readonly ToolStripDropDownButton _menu;
        private readonly IReadOnlyList<MenuEntry> _entries;
        private readonly ToolTip _toolTip = new();
        private int _hoveredIndex = -1;
        private int _activeIndex = -1;

        public CompactMenuList(
            Form1 form,
            ToolStripDropDownButton menu,
            IReadOnlyList<MenuEntry> entries,
            Size size,
            int rowHeight)
        {
            _form = form;
            _menu = menu;
            _entries = entries;
            Size = size;
            DrawMode = DrawMode.OwnerDrawFixed;
            ItemHeight = rowHeight;
            BorderStyle = BorderStyle.None;
            IntegralHeight = false;
            SelectionMode = SelectionMode.None;
            BackColor = SystemColors.Menu;
            ForeColor = SystemColors.MenuText;
            TabStop = true;
            foreach (var entry in entries) Items.Add(entry);

            DrawItem += (_, e) =>
            {
                if ((uint)e.Index >= (uint)_entries.Count) return;
                var entry = _entries[e.Index];
                bool selected = !entry.IsSeparator &&
                    (e.Index == _hoveredIndex || e.Index == _activeIndex);
                using (var background = new SolidBrush(
                    selected ? SystemColors.Highlight : BackColor))
                    e.Graphics.FillRectangle(background, e.Bounds);
                if (entry.IsSeparator)
                {
                    using var pen = new Pen(SystemColors.ControlDark);
                    int y = e.Bounds.Top + e.Bounds.Height / 2;
                    e.Graphics.DrawLine(pen, e.Bounds.Left + 8, y, e.Bounds.Right - 8, y);
                }
                else
                {
                    Color color = !entry.Enabled ? SystemColors.GrayText :
                        selected ? SystemColors.HighlightText : SystemColors.MenuText;
                    var bounds = Rectangle.Inflate(e.Bounds, -10, 0);
                    TextRenderer.DrawText(e.Graphics, entry.Text!, Font, bounds, color,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
                        TextFormatFlags.NoPrefix);
                }
            };
            MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left) Activate(IndexFromPoint(e.Location));
            };
            MouseMove += (_, e) =>
            {
                int index = IndexFromPoint(e.Location);
                if (_hoveredIndex != index)
                {
                    if (_hoveredIndex >= 0) Invalidate(GetItemRectangle(_hoveredIndex));
                    _hoveredIndex = index;
                    if (_hoveredIndex >= 0) Invalidate(GetItemRectangle(_hoveredIndex));
                }
                _toolTip.SetToolTip(this,
                    (uint)index < (uint)_entries.Count ? _entries[index].ToolTip : null);
            };
            MouseLeave += (_, _) =>
            {
                if (_hoveredIndex < 0) return;
                Invalidate(GetItemRectangle(_hoveredIndex));
                _hoveredIndex = -1;
            };
            KeyDown += (_, e) =>
            {
                if (e.KeyCode is Keys.Enter or Keys.Space)
                {
                    Activate(_activeIndex);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                else if (e.KeyCode is Keys.Up or Keys.Down)
                {
                    MoveActiveIndex(e.KeyCode == Keys.Up ? -1 : 1);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                else if (e.KeyCode == Keys.Escape)
                {
                    _menu.DropDown.Close(ToolStripDropDownCloseReason.Keyboard);
                    e.Handled = true;
                }
            };
            Disposed += (_, _) => _toolTip.Dispose();
        }

        private void Activate(int index)
        {
            if ((uint)index >= (uint)_entries.Count) return;
            var entry = _entries[index];
            if (entry.IsSeparator || !entry.Enabled || entry.Action == null) return;
            _menu.DropDown.Close(ToolStripDropDownCloseReason.ItemClicked);
            _form.BeginInvoke(entry.Action);
        }

        private void MoveActiveIndex(int direction)
        {
            int index = _activeIndex < 0
                ? (direction > 0 ? -1 : _entries.Count)
                : _activeIndex;
            while (true)
            {
                index += direction;
                if ((uint)index >= (uint)_entries.Count) return;
                if (_entries[index].IsSeparator || !_entries[index].Enabled) continue;
                if (_activeIndex >= 0) Invalidate(GetItemRectangle(_activeIndex));
                _activeIndex = index;
                Invalidate(GetItemRectangle(_activeIndex));
                return;
            }
        }
    }

    private readonly ToolStripDropDownButton _bookmarksMenu = new("Bookmarks");
    private readonly ToolStripDropDownButton _historyMenu = new("History");
    private readonly BookmarkStore _bookmarkStore = new();
    private readonly HistoryStore _historyStore = new();
    private ToolStripControlHost? _bookmarksMenuHost;
    private ToolStripControlHost? _historyMenuHost;

    private void InitializeBookmarksAndHistory()
    {
        _bookmarksMenu.DropDown.Padding = Padding.Empty;
        _historyMenu.DropDown.Padding = Padding.Empty;
        _bookmarksMenu.DropDownOpened += (_, _) => _bookmarksMenuHost?.Control.Focus();
        _historyMenu.DropDownOpened += (_, _) => _historyMenuHost?.Control.Focus();
        BuildBookmarksMenu();
        BuildHistoryMenu();
    }

    private void BuildBookmarksMenu()
    {
        var entries = new List<MenuEntry>();
        bool bookmarked = _currentPageUrl != null && _bookmarkStore.Contains(_currentPageUrl);
        entries.Add(new MenuEntry(
            bookmarked ? "Remove Bookmark" : "Add Bookmark",
            () =>
            {
                if (_currentPageUrl == null) return;
                _bookmarkStore.Toggle(PluginCurrentTitle, _currentPageUrl);
                BuildBookmarksMenu();
            },
            !string.IsNullOrWhiteSpace(_currentPageUrl)));

        var bookmarks = _bookmarkStore.Items.OrderByDescending(x => x.Added).Take(30).ToArray();
        if (bookmarks.Length > 0)
        {
            entries.Add(new MenuEntry(null, null));
            foreach (var bookmark in bookmarks)
                entries.Add(new MenuEntry(bookmark.Title, () => NavigateTo(bookmark.Url), ToolTip: bookmark.Url));
        }
        entries.Add(new MenuEntry(null, null));
        entries.Add(new MenuEntry("Manage Bookmarks…", OpenBookmarksManager));
        ReplaceMenuContent(_bookmarksMenu, CreateMenuList(_bookmarksMenu, entries),
            ref _bookmarksMenuHost);
    }

    private ListBox CreateMenuList(ToolStripDropDownButton menu, IReadOnlyList<MenuEntry> entries)
    {
        int rowHeight = Math.Max(28, Font.Height + 10);
        int width = entries
            .Where(entry => !entry.IsSeparator)
            .Select(entry => TextRenderer.MeasureText(entry.Text!, Font).Width + 32)
            .DefaultIfEmpty(260)
            .Max();
        width = Math.Clamp(width, 260, 480);
        int height = entries.Count * rowHeight;
        int maxHeight = Math.Max(rowHeight * 2,
            Math.Min(420, Screen.FromControl(this).WorkingArea.Height - 80));
        return new CompactMenuList(this, menu, entries,
            new Size(width, Math.Min(height, maxHeight)), rowHeight);
    }

    private static void ReplaceMenuContent(
        ToolStripDropDownButton menu,
        Control content,
        ref ToolStripControlHost? host)
    {
        menu.DropDown.Close();
        if (host != null)
        {
            menu.DropDownItems.Remove(host);
            Control oldControl = host.Control;
            host.Dispose();
            if (!oldControl.IsDisposed) oldControl.Dispose();
        }

        menu.DropDownItems.Clear();
        host = new ToolStripControlHost(content)
        {
            AutoSize = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Size = content.Size
        };
        menu.DropDownItems.Add(host);
    }

    private void AddCurrentPageBookmark()
    {
        if (string.IsNullOrWhiteSpace(_currentPageUrl))
        {
            MessageBox.Show(this, "There is no page to bookmark.", "Bookmarks",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (_bookmarkStore.Contains(_currentPageUrl))
        {
            MessageBox.Show(this, "This page is already bookmarked.", "Bookmarks",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string title = PluginCurrentTitle;
        _bookmarkStore.Toggle(title, _currentPageUrl);
        BuildBookmarksMenu();
        MessageBox.Show(this, $"Bookmark added for {title}.", "Bookmarks",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void BuildHistoryMenu()
    {
        var entries = new List<MenuEntry>
        {
            new("Clear History", () =>
            {
                if (MessageBox.Show(this, "Clear all browsing history?", "Retro96",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    _historyStore.Clear();
                    BuildHistoryMenu();
                }
            })
        };
        var history = _historyStore.Items.Take(20).ToArray();
        if (history.Length > 0)
        {
            entries.Add(new MenuEntry(null, null));
            foreach (var item in history)
                entries.Add(new MenuEntry(item.Title, () => NavigateTo(item.Url), ToolTip: item.Url));
        }
        entries.Add(new MenuEntry(null, null));
        entries.Add(new MenuEntry("Show All History…", OpenHistoryManager));
        ReplaceMenuContent(_historyMenu, CreateMenuList(_historyMenu, entries),
            ref _historyMenuHost);
    }

    private void OpenBookmarksManager()
    {
        using var dialog = new BookmarkManagerDialog(_bookmarkStore);
        dialog.ShowDialog(this);
        BuildBookmarksMenu();
    }

    private void OpenHistoryManager()
    {
        using var dialog = new HistoryManagerDialog(_historyStore);
        if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Tag is string url) NavigateTo(url);
        BuildHistoryMenu();
    }
}
