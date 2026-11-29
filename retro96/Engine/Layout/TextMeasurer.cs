using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Retro96.Drawing;

namespace Retro96.Engine.Layout;

/// <summary>
/// SkiaSharp font cache + word-wrap helper. Generic CSS families
/// (serif / sans-serif / monospace / cursive / fantasy) map to the shared
/// families; every other family is tried in order and falls back to the
/// platform default — the FACE= fallback chain behaviour of 1996 engines.
/// Measurement uses the same GenericTypographic format as the renderer and
/// InlineLayout so all widths agree.
/// </summary>
public class TextMeasurer : IDisposable
{
    private const int MaxCachedFonts = 4096;

    private static readonly StringFormat _sf = new(StringFormat.GenericTypographic)
    {
        FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces,
        Trimming    = StringTrimming.None
    };

    private readonly Dictionary<string, Font> _fontCache = new(StringComparer.OrdinalIgnoreCase);
    // Only families created via new FontFamily(name) — the Generic* statics
    // must never be disposed.
    private readonly Dictionary<string, FontFamily> _familyCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _familyMisses = new(StringComparer.OrdinalIgnoreCase);

    private readonly Graphics _measureGfx;
    private bool _disposed;

    public TextMeasurer()
    {
        _measureGfx = Graphics.CreateMeasurementContext();
        _measureGfx.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
        _measureGfx.SmoothingMode = SmoothingMode.None;
        _measureGfx.PixelOffsetMode = PixelOffsetMode.None;
    }

    /// <summary>Resolve and cache a Font from a CSS font-family list.</summary>
    public Font Resolve(IEnumerable<string>? familyList, float sizePx, bool bold, bool italic)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(TextMeasurer));

        if (!float.IsFinite(sizePx) || sizePx <= 0f)
            sizePx = 16f;
        else if (sizePx > 2048f)
            sizePx = 2048f;

        var style = FontStyle.Regular;
        if (bold) style |= FontStyle.Bold;
        if (italic) style |= FontStyle.Italic;

        string sizeKey = sizePx.ToString("0.###", CultureInfo.InvariantCulture);

        if (familyList != null)
        {
            foreach (var family in familyList)
            {
                if (string.IsNullOrWhiteSpace(family)) continue;

                string key = $"{family}|{sizeKey}|{(int)style}";
                if (_fontCache.TryGetValue(key, out var cached))
                    return cached;

                var fontFamily = ResolveFamily(family);
                if (fontFamily != null)
                {
                    try
                    {
                        var font = new Font(fontFamily, sizePx, style, GraphicsUnit.Pixel);
                        CacheFont(key, font);
                        return font;
                    }
                    catch
                    {
                        // fall through to next family
                    }
                }
            }
        }

        // Platform default
        string fallbackKey = $"__default__|{sizeKey}|{(int)style}";
        if (_fontCache.TryGetValue(fallbackKey, out var fb))
            return fb;
        var fallbackFont = new Font(FontFamily.GenericSerif, sizePx, style, GraphicsUnit.Pixel);
        CacheFont(fallbackKey, fallbackFont);
        return fallbackFont;
    }

    private void CacheFont(string key, Font font)
    {
        if (_fontCache.Count >= MaxCachedFonts)
        {
            foreach (var existing in _fontCache.Values)
                existing.Dispose();
            _fontCache.Clear();
        }
        _fontCache[key] = font;
    }

    private FontFamily? ResolveFamily(string family)
    {
        string name = family.Trim().Trim('\'', '"');
        if (name.Length == 0) return null;

        switch (name.ToLowerInvariant())
        {
            case "serif":      return FontFamily.GenericSerif;
            case "sans-serif": return FontFamily.GenericSansSerif;
            case "monospace":  return FontFamily.GenericMonospace;
            case "cursive":
            case "fantasy":    return FontFamily.GenericSerif;
        }

        if (_familyCache.TryGetValue(name, out var cached))
            return cached;
        if (_familyMisses.Contains(name))
            return null;

        FontFamily? resolved = null;
        try { resolved = new FontFamily(name); }
        catch { }

        if (resolved != null)
        {
            _familyCache[name] = resolved;
            return resolved;
        }

        // Name matching heuristics for the era's common families.
        string lower = name.ToLowerInvariant();
        FontFamily? guess =
            lower.Contains("mono") || lower.Contains("courier") ? FontFamily.GenericMonospace :
            lower.Contains("sans") || lower.Contains("arial") || lower.Contains("helvetica") ||
            lower.Contains("verdana") || lower.Contains("tahoma") ? FontFamily.GenericSansSerif :
            lower.Contains("serif") || lower.Contains("times") || lower.Contains("georgia")
                ? FontFamily.GenericSerif : null;

        if (guess != null)
            _familyCache[name] = guess;
        else
            _familyMisses.Add(name); // don't retry an unknown name forever
        return guess;
    }

    public SizeF Measure(string text, Font font)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(TextMeasurer));
        if (string.IsNullOrEmpty(text) || font == null)
            return SizeF.Empty;
        return _measureGfx.MeasureString(text, font, int.MaxValue, _sf);
    }

    public float LineHeight(Font font, float lineHeightMultiplier) =>
        font.GetHeight(_measureGfx) * lineHeightMultiplier;

    /// <summary>
    /// Break text into lines that fit maxWidth. Explicit line breaks (\n) are
    /// preserved, the space between words counts toward line width, and a
    /// single word wider than maxWidth is broken at character level.
    /// </summary>
    public List<string> WordWrap(string text, Font font, float maxWidth, bool noWrap = false)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text))
            return lines;

        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] paragraphs = normalized.Split('\n');

        if (noWrap || maxWidth <= 0f)
        {
            lines.AddRange(paragraphs);
            return lines;
        }

        float spaceW = Measure(" ", font).Width;

        foreach (string paragraph in paragraphs)
        {
            if (paragraph.Length == 0)
            {
                lines.Add(string.Empty);
                continue;
            }

            var current = new StringBuilder();
            float currentW = 0f;

            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                float wordW = Measure(word, font).Width;

                if (wordW > maxWidth)
                {
                    if (current.Length > 0)
                    {
                        lines.Add(current.ToString());
                        current.Clear();
                        currentW = 0f;
                    }
                    AppendOversizedWord(word, font, maxWidth, lines);
                    continue;
                }

                if (current.Length == 0)
                {
                    current.Append(word);
                    currentW = wordW;
                }
                else if (currentW + spaceW + wordW <= maxWidth)
                {
                    current.Append(' ').Append(word);
                    currentW += spaceW + wordW;
                }
                else
                {
                    lines.Add(current.ToString());
                    current.Clear().Append(word);
                    currentW = wordW;
                }
            }

            if (current.Length > 0)
                lines.Add(current.ToString());
        }

        return lines;
    }

    private void AppendOversizedWord(string word, Font font, float maxWidth, List<string> lines)
    {
        var part = new StringBuilder();
        float w = 0f;
        Span<char> singleChar = stackalloc char[1];
        foreach (var ch in word)
        {
            singleChar[0] = ch;
            float cw = Measure(new string(singleChar), font).Width;
            if (w + cw > maxWidth && part.Length > 0)
            {
                lines.Add(part.ToString());
                part.Clear();
                w = 0f;
            }
            part.Append(ch);
            w += cw;
        }
        if (part.Length > 0)
            lines.Add(part.ToString());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Fonts first, then the families they were created from — disposing
        // a FontFamily while fonts derived from it are alive is undefined.
        _measureGfx?.Dispose();
        foreach (var font in _fontCache.Values)
            font.Dispose();
        _fontCache.Clear();
        foreach (var ff in _familyCache.Values)
            ff.Dispose();
        _familyCache.Clear();
        _familyMisses.Clear();
    }
}