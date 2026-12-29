using System;
using System.Collections.Generic;
using Retro96.Drawing;
using SkiaSharp;
using System.Globalization;
using System.Text;

namespace Retro96.Engine.Render;

/// <summary>
/// Resolves and caches Retro96.Drawing.Font objects over SkiaSharp. Thread-safe: layout
/// runs after async continuations and image prefetches can overlap, so
/// every cache access is serialized.
///
/// FACE= fallback chain per the era: each comma-separated family is tried
/// in order against the installed fonts, generic CSS families map to the shared Skia font catalog
/// generics, missing families are skipped, and the platform default (serif)
/// applies once the list runs out.  Bold/italic variants are resolved or
/// synthesized by SkiaSharp.
/// </summary>
public class FontCache : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Font> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FontFamily> _familyCache =
        new(StringComparer.OrdinalIgnoreCase);
    // Families created via new FontFamily(...) own their Skia typeface and must
    // be disposed on teardown; the Generic* statics are process-wide and
    // never are.
    private readonly HashSet<FontFamily> _ownedFamilies = new();
    private bool _disposed;

    /// <summary>Resolve a font from a CSS/HTML font-family list.</summary>
    public Font Resolve(IEnumerable<string>? familyList, float sizePx, bool bold, bool italic)
        => Resolve(familyList, sizePx, bold ? 700 : 400, italic, false);

    public Font Resolve(IEnumerable<string>? familyList, float sizePx, int weight,
        bool italic, bool oblique = false, SKFontStyleWidth width = SKFontStyleWidth.Normal)
    {
        // The Font constructor throws on non-positive or NaN sizes — a
        // stray unresolved style must not take the whole paint down.
        if (float.IsNaN(sizePx) || sizePx <= 0f) sizePx = 16f;

        lock (_lock)
        {
            string key = BuildKey(familyList, sizePx, weight, italic, oblique, width);
            if (_cache.TryGetValue(key, out var cached))
                return cached;

            FontStyle style = weight >= 700 ? FontStyle.Bold : FontStyle.Regular;
            if (italic) style |= FontStyle.Italic;

            Font? font = null;
            if (familyList != null)
            {
                foreach (var familyName in familyList)
                {
                    var trimmed = familyName?.Trim().Trim('\'', '"');
                    if (string.IsNullOrEmpty(trimmed))
                        continue;

                    try
                    {
                        var family = GetOrCreateFamily(trimmed);
                        font = new Font(family, sizePx, style, GraphicsUnit.Pixel, weight, oblique, width);
                        break;
                    }
                    catch
                    {
                        continue;   // try the next name in the list
                    }
                }
            }

            // Platform default
            font ??= new Font(FontFamily.GenericSerif, sizePx, style, GraphicsUnit.Pixel, weight, oblique, width);

            if (_disposed)
                return font;   // cache is gone (shutdown) — hand out an uncached one

            _cache[key] = font;
            return font;
        }
    }

    public Font ResolveForText(IEnumerable<string>? familyList, float sizePx, int weight,
        bool italic, bool oblique, string text, SKFontStyleWidth width = SKFontStyleWidth.Normal)
    {
        var font = Resolve(familyList, sizePx, weight, italic, oblique, width);
        if (font.SkFont.ContainsGlyphs(text))
            return font;

        foreach (string fallback in new[]
        {
            // Symbols first: CJK faces also carry math signs, but draw them
            // full-width. CJK text skips this face because it lacks the glyphs.
            "Segoe UI Symbol",
            // Era Windows CJK faces, then the names seen on
            // Linux/other hosts so kana/CJK text still renders when the
            // licensed originals are absent (FontCatalog maps unknown
            // names to the platform default, which has no CJK glyphs).
            "Yu Gothic", "MS Gothic", "Meiryo", "Noto Sans CJK JP",
            "Noto Sans JP", "Arial Unicode MS", "IPAGothic", "IPAPGothic",
            "Noto Sans SC", "Noto Serif SC", "WenQuanYi Zen Hei", "Unifont-JP",
            // Symbols the CJK faces lack (ceil/floor brackets).
            "DejaVu Sans",
            // Georgian list markers.
            "Sylfaen", "Noto Sans Georgian"
        })
        {
            var candidate = Resolve([fallback], sizePx, weight, italic, oblique, width);
            if (candidate.SkFont.ContainsGlyphs(text))
                return candidate;
        }

        return font;
    }

    public Font ResolveForCss(IEnumerable<string>? familyList, float sizePx, int weight,
        bool italic, bool oblique, float? fontSizeAdjust, string? fontStretch,
        string? text = null)
    {
        var width = FontStretchWidth(fontStretch);
        var font = text == null
            ? Resolve(familyList, sizePx, weight, italic, oblique, width)
            : ResolveForText(familyList, sizePx, weight, italic, oblique, text, width);

        if (fontSizeAdjust is not > 0f || sizePx <= 0f || !float.IsFinite(sizePx))
            return font;

        float xHeight = font.SkFont.Metrics.XHeight;
        if (!float.IsFinite(xHeight) || xHeight <= 0f)
            return font;

        float aspect = xHeight / sizePx;
        if (!float.IsFinite(aspect) || aspect <= 0f)
            return font;

        float adjustedSize = sizePx * fontSizeAdjust.Value / aspect;
        return text == null
            ? Resolve(familyList, adjustedSize, weight, italic, oblique, width)
            : ResolveForText(familyList, adjustedSize, weight, italic, oblique, text, width);
    }

    // CSS picks a narrower or wider face of the family and never distorts
    // glyphs; a family without one keeps its nearest face.
    private static SKFontStyleWidth FontStretchWidth(string? stretch) =>
        stretch?.ToLowerInvariant() switch
        {
            "ultra-condensed" => SKFontStyleWidth.UltraCondensed,
            "extra-condensed" => SKFontStyleWidth.ExtraCondensed,
            "condensed" => SKFontStyleWidth.Condensed,
            "semi-condensed" => SKFontStyleWidth.SemiCondensed,
            "semi-expanded" => SKFontStyleWidth.SemiExpanded,
            "expanded" => SKFontStyleWidth.Expanded,
            "extra-expanded" => SKFontStyleWidth.ExtraExpanded,
            "ultra-expanded" => SKFontStyleWidth.UltraExpanded,
            _ => SKFontStyleWidth.Normal
        };

    // caller holds _lock
    private FontFamily GetOrCreateFamily(string name)
    {
        if (_familyCache.TryGetValue(name, out var cached))
            return cached;

        var family = ResolveFamily(name);
        _familyCache[name] = family;
        return family;
    }

    // caller holds _lock
    private FontFamily ResolveFamily(string name)
    {
        switch (name.ToLowerInvariant())
        {
            case "serif":
                return FontFamily.GenericSerif;
            case "sans-serif":
                return FontFamily.GenericSansSerif;
            case "helvetica":
                return FontFamily.GenericSansSerif;
            case "verdana":
                return TryOwnedFamily("Verdana") ?? FontFamily.GenericSansSerif;
            case "tahoma":
                return TryOwnedFamily("Tahoma") ?? FontFamily.GenericSansSerif;
            case "arial":
                // The REAL Arial, not GenericSansSerif (MS Sans Serif on
                // Windows — a bitmap-strike family whose drawn baseline
                // does not track FontFamily.GetCellAscent math, which put
                // neighbouring words a couple of pixels apart on
                // Arial-styled pages).  Falls back to the generic when the
                // family is absent (stock Win3.1/NT boxes).
                return TryOwnedFamily("Arial") ?? FontFamily.GenericSansSerif;
            case "monospace":
            case "mono":
            case "fixed":
                return FontFamily.GenericMonospace;
            case "courier":
            case "courier new":
                return TryOwnedFamily("Courier New") ?? FontFamily.GenericMonospace;
            case "times":
            case "times new roman":
                return TryOwnedFamily("Times New Roman") ?? FontFamily.GenericSerif;
            case "cursive":
            case "comic sans ms":
                return TryOwnedFamily("Comic Sans MS") ?? FontFamily.GenericSerif;
            case "fantasy":
            case "impact":
                return TryOwnedFamily("Impact") ?? FontFamily.GenericSerif;
            default:
                // Throws for a missing family, so Resolve moves on to the
                // next name in the list instead of settling for a guess.
                return OwnedFamily(name);
        }
    }

    // caller holds _lock
    private FontFamily OwnedFamily(string name)
    {
        var family = new FontFamily(name);   // throws when the family is absent
        _ownedFamilies.Add(family);
        return family;
    }

    // caller holds _lock
    private FontFamily? TryOwnedFamily(string name)
    {
        try { return OwnedFamily(name); }
        catch { return null; }
    }

    private static string BuildKey(IEnumerable<string>? familyList, float sizePx, int weight,
        bool italic, bool oblique, SKFontStyleWidth width)
    {
        var sb = new System.Text.StringBuilder();
        if (familyList != null)
            foreach (var f in familyList) sb.Append(f).Append(',');
        sb.Append('|').Append(sizePx.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))
          .Append('|').Append((int)width)
          .Append('|').Append(Math.Clamp(weight, 100, 900))
          .Append(italic ? 'i' : ' ')
          .Append(oblique ? 'o' : ' ');
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var font in _cache.Values)
                font.Dispose();
            _cache.Clear();

            foreach (var family in _ownedFamilies)
                family.Dispose();
            _ownedFamilies.Clear();

            // Whatever remains in the family cache is a Generic* static —
            // process-wide, never disposed.
            _familyCache.Clear();
        }
    }
}