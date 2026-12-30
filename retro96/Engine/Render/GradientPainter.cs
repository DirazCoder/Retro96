using System;
using System.Collections.Generic;
using System.Globalization;
using Retro96.Engine.Css;
using SkiaSharp;

namespace Retro96.Engine.Render;

/// <summary>
/// Paints CSS linear and radial gradient backgrounds, including comma-separated
/// layers tiled by background-size, background-position and background-repeat.
/// Radial gradients are always centred circles reaching the farthest corner, so
/// shape and "at x y" arguments are ignored. Angles in turn/rad/grad, lengths
/// other than px and %, and corner directions' "magic angle" are not handled.
/// </summary>
internal static class GradientPainter
{
    private const int MaxTiles = 10000;

    public static void Paint(SKCanvas canvas, SKRect area, ComputedStyle style)
    {
        if (style.BackgroundGradient is not { } source || area.Width <= 0 || area.Height <= 0)
            return;

        var layers = SplitCommas(source);
        var sizes = SplitCommas(style.BackgroundSize ?? "");
        var positions = SplitCommas(style.BackgroundPositionList ?? "");

        int state = canvas.Save();
        canvas.ClipRect(area);
        // The first layer listed sits on top, so paint from the last one.
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            var (width, height) = Pair(sizes, i, area.Width, area.Height, area.Width, area.Height);
            if (width < 1f || height < 1f) continue;
            var (x, y) = Pair(positions, i, area.Width - width, area.Height - height, 0f, 0f);

            using var shader = CreateShader(layers[i], width, height);
            if (shader == null) continue;
            using var paint = new SKPaint { Shader = shader, IsAntialias = false };
            Tile(canvas, paint, area.Left + x, area.Top + y, width, height, style.BackgroundRepeat);
        }
        canvas.RestoreToCount(state);
    }

    private static void Tile(SKCanvas canvas, SKPaint paint, float x, float y,
        float width, float height, BackgroundRepeat repeat)
    {
        // Only tiles that can show are drawn, however long the page is.
        var visible = canvas.LocalClipBounds;
        bool acrossX = repeat is BackgroundRepeat.Repeat or BackgroundRepeat.RepeatX;
        bool acrossY = repeat is BackgroundRepeat.Repeat or BackgroundRepeat.RepeatY;
        float startX = acrossX ? x + MathF.Floor((visible.Left - x) / width) * width : x;
        float startY = acrossY ? y + MathF.Floor((visible.Top - y) / height) * height : y;
        float endX = acrossX ? visible.Right : x + 1f;
        float endY = acrossY ? visible.Bottom : y + 1f;

        int drawn = 0;
        for (float top = startY; top < endY && drawn < MaxTiles; top += height)
            for (float left = startX; left < endX && drawn < MaxTiles; left += width, drawn++)
            {
                int state = canvas.Save();
                canvas.Translate(left, top);
                canvas.DrawRect(0, 0, width, height, paint);
                canvas.RestoreToCount(state);
            }
    }

    private static SKShader? CreateShader(string layer, float width, float height)
    {
        int open = layer.IndexOf('(');
        if (open < 0 || !layer.EndsWith(')')) return null;
        string name = layer[..open].Trim().ToLowerInvariant();
        bool repeating = name.StartsWith("repeating-", StringComparison.Ordinal);
        if (repeating) name = name["repeating-".Length..];
        bool radial = name == "radial-gradient";
        if (!radial && name != "linear-gradient") return null;

        var args = SplitCommas(layer[(open + 1)..^1]);
        if (args.Count == 0) return null;

        float degrees = 180f;
        int firstStop = 0;
        string head = args[0].Trim().ToLowerInvariant();
        if (!radial && head.EndsWith("deg", StringComparison.Ordinal) &&
            float.TryParse(head[..^3], NumberStyles.Float, CultureInfo.InvariantCulture, out float angle))
        {
            degrees = angle;
            firstStop = 1;
        }
        else if (!radial && head.StartsWith("to ", StringComparison.Ordinal))
        {
            float dx = head.Contains("right") ? 1f : head.Contains("left") ? -1f : 0f;
            float dy = head.Contains("bottom") ? 1f : head.Contains("top") ? -1f : 0f;
            degrees = MathF.Atan2(dx, -dy) * 180f / MathF.PI;
            firstStop = 1;
        }
        else if (radial && (head.StartsWith("circle") || head.StartsWith("ellipse") ||
                 head.StartsWith("closest") || head.StartsWith("farthest") || head.StartsWith("at ")))
        {
            firstStop = 1;
        }

        float radians = degrees * MathF.PI / 180f;
        float ux = MathF.Sin(radians), uy = -MathF.Cos(radians);
        float length = radial
            ? MathF.Sqrt(width * width + height * height) / 2f
            : MathF.Abs(width * ux) + MathF.Abs(height * uy);

        if (!TryReadStops(args, firstStop, length, out var colors, out var offsets))
            return null;

        float first = radial ? 0f : offsets[0];
        float span = Math.Max(offsets[^1] - first, 0.01f);
        var normalized = new float[offsets.Length];
        for (int i = 0; i < offsets.Length; i++)
            normalized[i] = Math.Clamp((offsets[i] - first) / span, 0f, 1f);
        var mode = repeating ? SKShaderTileMode.Repeat : SKShaderTileMode.Clamp;

        if (radial)
            return SKShader.CreateRadialGradient(new SKPoint(width / 2f, height / 2f),
                span, colors, normalized, mode);

        float startX = width / 2f + ux * (first - length / 2f);
        float startY = height / 2f + uy * (first - length / 2f);
        return SKShader.CreateLinearGradient(new SKPoint(startX, startY),
            new SKPoint(startX + ux * span, startY + uy * span), colors, normalized, mode);
    }

    private static bool TryReadStops(List<string> args, int from, float length,
        out SKColor[] colors, out float[] offsets)
    {
        var stops = new List<(SKColor Color, float? Offset)>();
        for (int i = from; i < args.Count; i++)
        {
            var parts = CssParser.SplitTopLevel(args[i].Trim());
            colors = Array.Empty<SKColor>();
            offsets = Array.Empty<float>();
            if (parts.Count == 0) return false;

            SKColor color;
            if (parts[0].Equals("transparent", StringComparison.OrdinalIgnoreCase))
                color = SKColors.Transparent;
            else if (ComputedStyle.TryParseColor(parts[0], out var parsed))
                color = new SKColor(parsed.R, parsed.G, parsed.B, parsed.A);
            else
                return false;

            if (parts.Count == 1) stops.Add((color, null));
            for (int p = 1; p < parts.Count; p++)
                stops.Add((color, Length(parts[p], length)));
        }

        colors = new SKColor[stops.Count];
        offsets = new float[stops.Count];
        if (stops.Count < 2) return false;

        // CSS defaults: ends at 0 and 100%, gaps spread evenly, never backwards.
        float previous = stops[0].Offset ?? 0f;
        offsets[0] = previous;
        for (int i = 1; i < stops.Count; i++)
        {
            float? given = stops[i].Offset;
            if (given == null && i == stops.Count - 1) given = length;
            if (given == null)
            {
                int next = i + 1;
                while (next < stops.Count - 1 && stops[next].Offset == null) next++;
                float target = Math.Max(stops[next].Offset ?? length, previous);
                given = previous + (target - previous) / (next - i + 1);
            }
            offsets[i] = previous = Math.Max(given.Value, previous);
        }

        for (int i = 0; i < stops.Count; i++)
        {
            var color = stops[i].Color;
            // Skia blends unpremultiplied, so a clear stop borrows its
            // neighbour's hue to avoid fading through black.
            if (color.Alpha == 0)
                color = stops[i > 0 ? i - 1 : i + 1].Color.WithAlpha(0);
            colors[i] = color;
        }
        return true;
    }

    private static (float, float) Pair(List<string> list, int index,
        float basisX, float basisY, float defaultX, float defaultY)
    {
        if (list.Count == 0) return (defaultX, defaultY);
        var parts = CssParser.SplitTopLevel(list[index % list.Count].Trim());
        float x = parts.Count > 0 ? Length(parts[0], basisX) ?? defaultX : defaultX;
        float y = parts.Count > 1 ? Length(parts[1], basisY) ?? defaultY : defaultY;
        return (x, y);
    }

    private static float? Length(string token, float basis)
    {
        var text = token.Trim().ToLowerInvariant();
        bool percent = text.EndsWith('%');
        if (percent) text = text[..^1];
        else if (text.EndsWith("px", StringComparison.Ordinal)) text = text[..^2];
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
            return null;
        return percent ? basis * value / 100f : value;
    }

    private static List<string> SplitCommas(string value)
    {
        var items = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '(') depth++;
            else if (value[i] == ')') depth--;
            else if (value[i] == ',' && depth == 0)
            {
                items.Add(value[start..i].Trim());
                start = i + 1;
            }
        }
        var last = value[start..].Trim();
        if (last.Length > 0) items.Add(last);
        return items;
    }
}
