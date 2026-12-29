using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Layout;
using EngColor = Retro96.Drawing.Color;
using EngColorTranslator = Retro96.Drawing.ColorTranslator;
using EngRectangleF = Retro96.Drawing.RectangleF;

namespace Retro96;

/// <summary>Right-hand side of the Elements tab: selection header, box model and property tabs.</summary>
internal sealed class ElementDetailsPane : UserControl
{
    private sealed record StyleRow(string Group, string Name, string Value, EngColor? Swatch = null);

    private readonly Label _tag = new();
    private readonly Label _facts = new();
    private readonly BoxModelView _boxModel = new() { Dock = DockStyle.Fill };
    private readonly TextBox _styleFilter = new();
    private readonly ListView _styles = new();
    private readonly ListView _attributes = new();
    private readonly TextBox _text = new();
    private readonly ImageList _swatches = new() { ImageSize = new Size(12, 12), ColorDepth = ColorDepth.Depth32Bit };
    private readonly ContextMenuStrip _copyMenu = new();
    private readonly Font _tagFont;
    private IReadOnlyList<StyleRow> _styleRows = Array.Empty<StyleRow>();
    private DomElement? _element;
    private LayoutBox? _box;

    public ElementDetailsPane(Font monoFont, Action<string> copy)
    {
        Dock = DockStyle.Fill;
        BackColor = Color.White;
        _tagFont = new Font(monoFont.FontFamily, 11f, FontStyle.Bold);

        _tag.Dock = DockStyle.Top;
        _tag.Height = 28;
        _tag.Font = _tagFont;
        _tag.ForeColor = InspectorColors.Tag;
        _tag.Padding = new Padding(8, 6, 8, 0);
        _tag.AutoEllipsis = true;
        _tag.UseMnemonic = false;

        _facts.Dock = DockStyle.Top;
        _facts.Height = 22;
        _facts.ForeColor = InspectorColors.Muted;
        _facts.Padding = new Padding(8, 0, 8, 0);
        _facts.AutoEllipsis = true;
        _facts.UseMnemonic = false;

        ConfigureList(_styles, monoFont, "Property", "Value");
        _styles.ShowGroups = true;
        _styles.SmallImageList = _swatches;
        ConfigureList(_attributes, monoFont, "Name", "Value");

        _styleFilter.Dock = DockStyle.Top;
        _styleFilter.PlaceholderText = "Filter properties";
        _styleFilter.TextChanged += (s, e) => ShowStyleRows();

        _text.Dock = DockStyle.Fill;
        _text.Multiline = true;
        _text.ReadOnly = true;
        _text.ScrollBars = ScrollBars.Vertical;
        _text.BorderStyle = BorderStyle.None;
        _text.BackColor = Color.White;
        _text.Font = monoFont;

        _copyMenu.Items.Add("Copy value", null, (s, e) =>
        {
            if (_copyMenu.SourceControl is ListView { SelectedItems.Count: > 0 } list)
                copy(list.SelectedItems[0].SubItems[1].Text);
        });
        _copyMenu.Items.Add("Copy line", null, (s, e) =>
        {
            if (_copyMenu.SourceControl is ListView { SelectedItems.Count: > 0 } list)
                copy($"{list.SelectedItems[0].Text}: {list.SelectedItems[0].SubItems[1].Text}");
        });

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(MakePage("Styles", _styles, _styleFilter));
        tabs.TabPages.Add(MakePage("Attributes", _attributes));
        tabs.TabPages.Add(MakePage("Text", _text));

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            // Extra height from a maximised window goes to the property lists, not the diagram.
            FixedPanel = FixedPanel.Panel1
        };
        split.Panel1.Controls.Add(_boxModel);
        split.Panel2.Controls.Add(tabs);

        Controls.Add(split);
        Controls.Add(_facts);
        Controls.Add(_tag);

        Load += (s, e) =>
        {
            int minBox = Font.Height * 9, minTabs = Font.Height * 7;
            // SplitContainer throws if the minimums don't fit its current size.
            if (split.Height < minBox + minTabs + split.SplitterWidth) return;
            split.Panel1MinSize = minBox;
            split.Panel2MinSize = minTabs;
            split.SplitterDistance = Math.Min(Font.Height * 13, split.Height - minTabs - split.SplitterWidth);
        };

        ShowNothing();
    }

    public void ShowNothing()
    {
        _element = null;
        _box = null;
        _tag.Text = "No element selected";
        _facts.Text = "Pick a node in the tree.";
        _styleRows = Array.Empty<StyleRow>();
        ShowStyleRows();
        _attributes.Items.Clear();
        _text.Clear();
        _boxModel.ShowBox(null);
    }

    public void ShowElement(DomElement element, LayoutBox? box)
    {
        _element = element;
        _box = box;

        _tag.Text = PageInspector.LabelFor(element);
        int children = element.ElementChildren().Count();
        string size = box == null ? "not laid out" : $"{box.BorderRect.Width:0.#} × {box.BorderRect.Height:0.#}";
        string events = element.EventHandlers.Count == 0 ? "" : "  ·  events: " + string.Join(", ", element.EventHandlers.Keys);
        _facts.Text = $"{size}  ·  {children} {(children == 1 ? "child" : "children")}  ·  {element.Attrs.Count} {(element.Attrs.Count == 1 ? "attribute" : "attributes")}{events}";

        _styleRows = element.Style is { } style ? RowsFor(style) : Array.Empty<StyleRow>();
        ShowStyleRows();

        _attributes.BeginUpdate();
        _attributes.Items.Clear();
        foreach (var attr in element.Attrs.OrderBy(a => a.Key))
            _attributes.Items.Add(new ListViewItem(new[] { attr.Key, attr.Value }));
        _attributes.EndUpdate();

        _text.Text = (element.InnerText ?? "").Trim();
        _boxModel.ShowBox(box);
    }

    public string ToPlainText()
    {
        if (_element == null) return "";
        var sb = new StringBuilder();
        sb.AppendLine(PageInspector.LabelFor(_element));
        sb.AppendLine(_facts.Text);

        foreach (var group in _styleRows.GroupBy(r => r.Group))
        {
            sb.AppendLine().AppendLine(group.Key);
            foreach (var row in group) sb.AppendLine($"  {row.Name}: {row.Value}");
        }

        if (_box != null)
        {
            sb.AppendLine().AppendLine("Box (document coordinates)");
            AppendRect(sb, "margin", _box.MarginRect);
            AppendRect(sb, "border", _box.BorderRect);
            AppendRect(sb, "padding", _box.PaddingRect);
            AppendRect(sb, "content", _box.ContentRect);
        }

        sb.AppendLine().AppendLine("Text").AppendLine(_text.Text);
        return sb.ToString();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _copyMenu.Dispose();
            _swatches.Dispose();
            _tagFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private static void AppendRect(StringBuilder sb, string name, EngRectangleF rect) =>
        sb.AppendLine($"  {name}: x={rect.X:0.##}, y={rect.Y:0.##}, w={rect.Width:0.##}, h={rect.Height:0.##}");

    private static IReadOnlyList<StyleRow> RowsFor(ComputedStyle style)
    {
        static string Css(EngColor color) =>
            color == EngColor.Transparent ? "transparent" : EngColorTranslator.ToHtml(color);
        static string Px(float? value) => value.HasValue ? $"{value.Value:0.##}px" : "auto";

        return new StyleRow[]
        {
            new("Typography", "font-family", string.Join(", ", style.FontFamily)),
            new("Typography", "font-size", $"{style.FontSize:0.##}px"),
            new("Typography", "font-weight", ((int)style.FontWeight).ToString(CultureInfo.InvariantCulture)),
            new("Typography", "font-style", style.FontStyle.ToString()),
            new("Typography", "color", Css(style.Color), style.Color),
            new("Typography", "text-align", style.TextAlign.ToString()),
            new("Typography", "white-space", style.WhiteSpace.ToString()),
            new("Typography", "line-height", style.LineHeightMode switch
            {
                LineHeightMode.Number => style.LineHeight.ToString("0.##", CultureInfo.InvariantCulture),
                LineHeightMode.Absolute => Px(style.LineHeightPixels),
                _ => "normal"
            }),
            new("Layout", "display", style.Display.ToString()),
            new("Layout", "visibility", style.Visibility.ToString()),
            new("Layout", "position", style.Position.ToString()),
            new("Layout", "float", style.Float.ToString()),
            new("Layout", "z-index", style.ZIndexAuto ? "auto" : style.ZIndex.ToString(CultureInfo.InvariantCulture)),
            new("Layout", "width", Px(style.Width)),
            new("Layout", "height", Px(style.Height)),
            new("Paint", "background-color", Css(style.BackgroundColor), style.BackgroundColor),
            new("Paint", "background-image", style.BackgroundImage ?? "none"),
        };
    }

    private void ShowStyleRows()
    {
        string needle = _styleFilter.Text.Trim();
        _styles.BeginUpdate();
        _styles.Items.Clear();
        _styles.Groups.Clear();
        foreach (var row in _styleRows)
        {
            if (!row.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                !row.Value.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;

            var group = _styles.Groups[row.Group] ?? _styles.Groups.Add(row.Group, row.Group);
            var item = new ListViewItem(new[] { row.Name, row.Value }, group);
            if (row.Swatch is { } color) item.ImageKey = SwatchKey(color);
            _styles.Items.Add(item);
        }
        _styles.EndUpdate();
    }

    private string SwatchKey(EngColor color)
    {
        string key = $"{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
        if (_swatches.Images.ContainsKey(key)) return key;

        // ImageList copies the bitmap once its handle exists, and keeps a reference until then.
        _ = _swatches.Handle;
        using var bitmap = new Bitmap(12, 12);
        using (var g = Graphics.FromImage(bitmap))
        {
            using var fill = new SolidBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
            g.Clear(Color.White);
            g.FillRectangle(fill, 0, 0, 12, 12);
            g.DrawRectangle(Pens.Gray, 0, 0, 11, 11);
        }
        _swatches.Images.Add(key, bitmap);
        return key;
    }

    private void ConfigureList(ListView list, Font font, string first, string second)
    {
        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.MultiSelect = false;
        list.BorderStyle = BorderStyle.None;
        list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        list.Font = font;
        list.ContextMenuStrip = _copyMenu;
        list.Columns.Add(first, 160);
        list.Columns.Add(second, 360);
        // -2 stretches the last column across whatever width is left.
        list.ClientSizeChanged += (s, e) => list.Columns[1].Width = -2;
    }

    private static TabPage MakePage(string title, Control content, Control? header = null)
    {
        var page = new TabPage(title) { BackColor = Color.White, Padding = new Padding(4) };
        page.Controls.Add(content);
        if (header != null) page.Controls.Add(header);
        return page;
    }
}
