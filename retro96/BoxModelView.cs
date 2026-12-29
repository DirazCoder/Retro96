using System;
using System.Drawing;
using System.Windows.Forms;
using Retro96.Engine.Layout;

namespace Retro96;

/// <summary>Nested margin / border / padding / content diagram for one layout box.</summary>
internal sealed class BoxModelView : Control
{
    private LayoutBox? _box;

    public BoxModelView()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.White;
        AccessibleName = "Box model";
    }

    public void ShowBox(LayoutBox? box)
    {
        _box = box;
        AccessibleDescription = box == null
            ? "No layout box"
            : $"Content {box.ContentRect.Width:0.##} by {box.ContentRect.Height:0.##}, " +
              $"margin {box.MarginTop:0.##} {box.MarginRight:0.##} {box.MarginBottom:0.##} {box.MarginLeft:0.##}, " +
              $"border {box.BorderTop:0.##} {box.BorderRight:0.##} {box.BorderBottom:0.##} {box.BorderLeft:0.##}, " +
              $"padding {box.PaddingTop:0.##} {box.PaddingRight:0.##} {box.PaddingBottom:0.##} {box.PaddingLeft:0.##}";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;

        if (_box is not { } box)
        {
            DrawCentered(g, "No layout box (display:none or not laid out yet)", ClientRectangle, InspectorColors.Muted);
            return;
        }

        int line = Font.Height;
        var footer = new Rectangle(0, Height - line - 6, Width, line);
        // Capped and centred: stretched across a wide window the bands are mostly empty space.
        int areaWidth = Math.Min(Width - 16, line * 22);
        int areaHeight = Math.Min(footer.Top - 10, line * 12);
        var area = new Rectangle((Width - areaWidth) / 2, 6, areaWidth, areaHeight);
        footer.Y = area.Bottom + 4;
        int bandY = Math.Clamp((area.Height - line * 2) / 6, line, line * 2);
        int bandX = Math.Clamp(area.Width / 10, line * 2, line * 3);
        if (area.Width <= bandX * 6 || area.Height <= bandY * 6) return;

        DrawBand(g, area, InspectorColors.Margin, "margin", bandX, bandY,
            box.MarginTop, box.MarginRight, box.MarginBottom, box.MarginLeft);
        area.Inflate(-bandX, -bandY);
        DrawBand(g, area, InspectorColors.Border, "border", bandX, bandY,
            box.BorderTop, box.BorderRight, box.BorderBottom, box.BorderLeft);
        area.Inflate(-bandX, -bandY);
        DrawBand(g, area, InspectorColors.Padding, "padding", bandX, bandY,
            box.PaddingTop, box.PaddingRight, box.PaddingBottom, box.PaddingLeft);
        area.Inflate(-bandX, -bandY);

        using (var content = new SolidBrush(InspectorColors.Content))
            g.FillRectangle(content, area);
        DrawCentered(g, $"{box.ContentRect.Width:0.##} × {box.ContentRect.Height:0.##}", area, ForeColor);

        string floated = box.IsFloated ? $"  ·  float {box.FloatSide}" : "";
        string positioned = box.IsAbsolutelyPositioned ? "  ·  absolute" : "";
        DrawCentered(g, $"{box.BoxType} at {box.BorderRect.X:0.##}, {box.BorderRect.Y:0.##}{floated}{positioned}",
            footer, InspectorColors.Muted);
    }

    private void DrawBand(Graphics g, Rectangle outer, Color fill, string name, int bandX, int bandY,
        float top, float right, float bottom, float left)
    {
        using (var brush = new SolidBrush(fill))
            g.FillRectangle(brush, outer);
        using (var pen = new Pen(ControlPaint.Dark(fill, 0.05f)))
            g.DrawRectangle(pen, outer.X, outer.Y, outer.Width - 1, outer.Height - 1);

        TextRenderer.DrawText(g, name, Font, new Point(outer.X + 3, outer.Y + 1), InspectorColors.Muted);
        DrawCentered(g, Edge(top), new Rectangle(outer.X, outer.Y, outer.Width, bandY), ForeColor);
        DrawCentered(g, Edge(bottom), new Rectangle(outer.X, outer.Bottom - bandY, outer.Width, bandY), ForeColor);
        DrawCentered(g, Edge(left), new Rectangle(outer.X, outer.Y, bandX, outer.Height), ForeColor);
        DrawCentered(g, Edge(right), new Rectangle(outer.Right - bandX, outer.Y, bandX, outer.Height), ForeColor);
    }

    private static string Edge(float value) => value == 0 ? "–" : value.ToString("0.##");

    private void DrawCentered(Graphics g, string text, Rectangle bounds, Color color) =>
        TextRenderer.DrawText(g, text, Font, bounds, color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
}
