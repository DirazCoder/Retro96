using System;
using System.Collections.Generic;
using System.Linq;
using Retro96.Drawing;

namespace Retro96.Engine.Render;

/// <summary>
/// Geometry-only helpers for page text selection. Keeping the span merge here
/// lets the shell paint the result while the actual selection contract can be
/// regression-tested without a WinForms BrowserCanvas.
/// </summary>
public static class SelectionOverlay
{
    private const float LineTolerance = 1.5f;
    private const float JoinTolerance = 2f;

    public static List<RectangleF> MergeSpans(IEnumerable<RectangleF>? spans)
    {
        if (spans == null)
            return [];

        var ordered = new List<RectangleF>();
        foreach (var rect in spans)
        {
            if (!float.IsFinite(rect.X) || !float.IsFinite(rect.Y) ||
                !float.IsFinite(rect.Width) || !float.IsFinite(rect.Height))
                continue;
            if (rect.Width <= 0f || rect.Height <= 0f)
                continue;
            ordered.Add(rect);
        }

        if (ordered.Count == 0)
            return [];

        ordered.Sort((a, b) =>
        {
            int y = a.Y.CompareTo(b.Y);
            return y != 0 ? y : a.X.CompareTo(b.X);
        });

        var merged = new List<RectangleF>(ordered.Count);
        RectangleF current = ordered[0];
        float lineY = current.Y;
        float lineHeight = current.Height;

        for (int i = 1; i < ordered.Count; i++)
        {
            var next = ordered[i];
            bool sameLine = Math.Abs(next.Y - lineY) <= LineTolerance &&
                            Math.Abs(next.Height - lineHeight) <= LineTolerance;
            bool touching = next.X <= current.Right + JoinTolerance;

            if (sameLine && touching)
            {
                float right = Math.Max(current.Right, next.Right);
                float top = Math.Min(current.Y, next.Y);
                float bottom = Math.Max(current.Bottom, next.Bottom);
                current = new RectangleF(current.X, top,
                    Math.Max(0f, right - current.X), Math.Max(0f, bottom - top));
            }
            else
            {
                merged.Add(current);
                current = next;
                lineY = current.Y;
                lineHeight = current.Height;
            }
        }

        merged.Add(current);
        return merged;
    }
}