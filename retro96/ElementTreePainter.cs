using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Retro96.Engine.Dom;

namespace Retro96;

internal static class InspectorColors
{
    public static readonly Color Tag = Color.FromArgb(136, 18, 128);
    public static readonly Color Id = Color.FromArgb(153, 69, 0);
    public static readonly Color Class = Color.FromArgb(26, 26, 166);
    public static readonly Color Muted = Color.FromArgb(105, 112, 122);
    public static readonly Color Selection = Color.FromArgb(207, 232, 252);
    public static readonly Color Margin = Color.FromArgb(249, 204, 157);
    public static readonly Color Border = Color.FromArgb(253, 221, 155);
    public static readonly Color Padding = Color.FromArgb(195, 222, 183);
    public static readonly Color Content = Color.FromArgb(155, 194, 230);
}

/// <summary>Syntax-colours DOM tree nodes whose Tag is a <see cref="DomElement"/>.</summary>
internal static class ElementTreePainter
{
    private const TextFormatFlags Flags =
        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;

    public static void Attach(TreeView tree, Font font)
    {
        tree.Font = font;
        tree.ItemHeight = font.Height + 6;
        tree.Indent = 16;
        tree.ShowLines = false;
        tree.BorderStyle = BorderStyle.None;
        tree.DrawMode = TreeViewDrawMode.OwnerDrawText;
        tree.DrawNode += Draw;
    }

    // The native control sizes each node's bounds from this text, so it has to cover everything Draw paints.
    public static string NodeText(DomElement element) => PageInspector.LabelFor(element) + Preview(element);

    private static string Preview(DomElement element)
    {
        if (element.ElementChildren().Any()) return "";
        string text = (element.InnerText ?? "").Trim();
        if (text.Length > 200) text = text[..200];
        text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) return "";
        return "  " + (text.Length > 40 ? text[..40] + "…" : text);
    }

    private static void Draw(object? sender, DrawTreeNodeEventArgs e)
    {
        // WinForms raises DrawNode with empty bounds for nodes that aren't actually on screen.
        if (sender is not TreeView tree || e.Node?.Tag is not DomElement element || e.Bounds.IsEmpty)
        {
            e.DrawDefault = true;
            return;
        }

        bool selected = (e.State & TreeNodeStates.Selected) != 0;
        using (var background = new SolidBrush(selected ? InspectorColors.Selection : tree.BackColor))
            e.Graphics.FillRectangle(background, e.Bounds);

        int x = e.Bounds.X + 2;
        void Write(string part, Color color)
        {
            var size = TextRenderer.MeasureText(e.Graphics, part, tree.Font, Size.Empty, Flags);
            TextRenderer.DrawText(e.Graphics, part, tree.Font,
                new Rectangle(x, e.Bounds.Y, size.Width, e.Bounds.Height), color, Flags);
            x += size.Width;
        }

        Write("<" + element.TagName, InspectorColors.Tag);
        string? id = element.GetAttr("id");
        if (!string.IsNullOrWhiteSpace(id)) Write(" #" + id, InspectorColors.Id);
        string? cls = element.GetAttr("class");
        if (!string.IsNullOrWhiteSpace(cls)) Write(" ." + cls.Replace(' ', '.'), InspectorColors.Class);
        Write(">", InspectorColors.Tag);
        Write(Preview(element), InspectorColors.Muted);
    }
}
