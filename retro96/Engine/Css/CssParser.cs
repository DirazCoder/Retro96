using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Retro96.Engine.Css;

public record CssDeclaration(string Property, string Value, bool Important);

public record CssRule(IReadOnlyList<CssSelector> Selectors,
               IReadOnlyList<CssDeclaration> Declarations);

public record CssFontFaceRule(IReadOnlyDictionary<string, string> Descriptors);

public record CssPageRule(
    string? Name, string? PseudoClass, IReadOnlyList<CssDeclaration> Declarations);

public record CssStylesheet(
    IReadOnlyList<CssRule> Rules,
    IReadOnlyList<CssImportRule> ImportRules,
    IReadOnlyList<CssFontFaceRule> FontFaceRules,
    IReadOnlyList<CssPageRule> PageRules);

/// <summary>
/// CSS2 @import record.  Media is the comma-separated media descriptor
/// ("@import url(a.css) screen, print;"); null/empty means the sheet
/// applies to ALL media per CSS2 §7.2.2.  The import-expansion layer
/// (Form1.ExpandCssImportsAsync — outside the CSS engine's ownership)
/// keeps media descriptors so the stylesheet loader can preserve them when
/// expanding imported rules.
/// </summary>
public record CssImportRule(string Url, IReadOnlyList<string>? Media = null)
{
    /// <summary>True when this import applies to the given media type
    /// (an absent media descriptor means all media).</summary>
    public bool AppliesTo(string mediaType)
    {
        if (Media is not { Count: > 0 })
            return true;
        return Media.Any(m =>
            m.Equals("all", StringComparison.OrdinalIgnoreCase) ||
            m.Equals(mediaType, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// CSS1/CSS2 parser. Selector lists remain grouped in each rule, with
/// shorthands expanded into individual declarations where applicable.
/// Unknown properties and malformed values do not affect the rest of a rule.
/// </summary>
public static class CssParser
{
    private static readonly HashSet<string> FontFaceDescriptors =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "font-family", "font-style", "font-variant", "font-weight",
            "font-stretch", "font-size", "unicode-range", "units-per-em",
            "src", "panose-1", "stemv", "stemh", "slope", "cap-height",
            "x-height", "ascent", "descent", "widths", "bbox", "definition-src"
        };

    /// <summary>
    /// Resolves url() references in a stylesheet against that stylesheet's
    /// own URL. Comments and quoted strings are copied unchanged.
    /// </summary>
    public static string RewriteUrls(string css, Func<string, string> resolveUrl)
    {
        ArgumentNullException.ThrowIfNull(resolveUrl);
        if (string.IsNullOrEmpty(css))
            return css;

        var output = new StringBuilder(css.Length);
        int pos = 0;
        while (pos < css.Length)
        {
            if (pos + 1 < css.Length && css[pos] == '/' && css[pos + 1] == '*')
            {
                int commentEnd = css.IndexOf("*/", pos + 2, StringComparison.Ordinal);
                int end = commentEnd < 0 ? css.Length : commentEnd + 2;
                output.Append(css, pos, end - pos);
                pos = end;
                continue;
            }

            if (css[pos] is '\'' or '"')
            {
                char quote = css[pos];
                int end = pos + 1;
                while (end < css.Length)
                {
                    if (css[end] == '\\' && end + 1 < css.Length)
                        end += 2;
                    else if (css[end++] == quote)
                        break;
                }
                output.Append(css, pos, end - pos);
                pos = end;
                continue;
            }

            if (!IsUrlFunctionAt(css, pos, out int openParen))
            {
                output.Append(css[pos++]);
                continue;
            }

            int contentStart = openParen + 1;
            while (contentStart < css.Length && char.IsWhiteSpace(css[contentStart]))
                contentStart++;

            int contentEnd;
            int functionEnd;
            string rawUrl;
            if (contentStart < css.Length && css[contentStart] is '\'' or '"')
            {
                char quote = css[contentStart];
                int quoteEnd = contentStart + 1;
                while (quoteEnd < css.Length)
                {
                    if (css[quoteEnd] == '\\' && quoteEnd + 1 < css.Length)
                        quoteEnd += 2;
                    else if (css[quoteEnd++] == quote)
                        break;
                }

                int closeParen = quoteEnd;
                while (closeParen < css.Length && char.IsWhiteSpace(css[closeParen]))
                    closeParen++;
                if (quoteEnd == css.Length || css[quoteEnd - 1] != quote ||
                    closeParen >= css.Length || css[closeParen] != ')')
                {
                    output.Append(css[pos++]);
                    continue;
                }
                contentEnd = quoteEnd - 1;
                functionEnd = closeParen + 1;
                rawUrl = css[(contentStart + 1)..contentEnd];
            }
            else
            {
                contentEnd = contentStart;
                while (contentEnd < css.Length &&
                       (css[contentEnd] != ')' ||
                        (contentEnd > contentStart && css[contentEnd - 1] == '\\')))
                    contentEnd++;
                if (contentEnd >= css.Length)
                {
                    output.Append(css[pos++]);
                    continue;
                }
                rawUrl = css[contentStart..contentEnd].Trim();
                functionEnd = contentEnd + 1;
            }

            string resolved = rawUrl.Length == 0 || HasExplicitScheme(rawUrl)
                ? rawUrl
                : resolveUrl(rawUrl);
            output.Append("url(\"")
                .Append(resolved.Replace("\\", "\\\\", StringComparison.Ordinal)
                    .Replace("\"", "\\\"", StringComparison.Ordinal)
                    .Replace("\r", "\\d ", StringComparison.Ordinal)
                    .Replace("\n", "\\a ", StringComparison.Ordinal))
                .Append("\")");
            pos = functionEnd;
        }

        return output.ToString();
    }

    private static bool IsUrlFunctionAt(string css, int pos, out int openParen)
    {
        openParen = -1;
        if (pos > 0 && (char.IsLetterOrDigit(css[pos - 1]) || css[pos - 1] is '-' or '_'))
            return false;
        if (pos + 3 > css.Length ||
            !css.AsSpan(pos, 3).Equals("url", StringComparison.OrdinalIgnoreCase))
            return false;

        int cursor = pos + 3;
        while (cursor < css.Length && char.IsWhiteSpace(css[cursor]))
            cursor++;
        if (cursor >= css.Length || css[cursor] != '(')
            return false;
        openParen = cursor;
        return true;
    }

    private static bool HasExplicitScheme(string url)
    {
        int colon = url.IndexOf(':');
        if (colon <= 0 || !char.IsAsciiLetter(url[0]))
            return false;
        for (int i = 1; i < colon; i++)
            if (!char.IsAsciiLetterOrDigit(url[i]) && url[i] is not ('+' or '.' or '-'))
                return false;
        return true;
    }

    public static (List<CssRule> Rules, List<CssImportRule> ImportRules) Parse(
        string css, string mediaType = "screen", float viewportWidth = 800f,
        float viewportHeight = 600f)
    {
        var stylesheet = ParseStylesheet(css, mediaType, viewportWidth, viewportHeight);
        return (stylesheet.Rules.ToList(), stylesheet.ImportRules.ToList());
    }

    public static CssStylesheet ParseStylesheet(
        string css, string mediaType = "screen", float viewportWidth = 800f,
        float viewportHeight = 600f)
    {
        var rules = new List<CssRule>();
        var importRules = new List<CssImportRule>();
        var fontFaceRules = new List<CssFontFaceRule>();
        var pageRules = new List<CssPageRule>();
        if (string.IsNullOrEmpty(css))
            return new CssStylesheet(rules, importRules, fontFaceRules, pageRules);

        css = RemoveComments(css);

        int pos = 0;
        bool importsAllowed = true;
        while (pos < css.Length)
        {
            SkipWhitespace(css, ref pos);
            if (pos >= css.Length)
                break;

            if (css[pos] == '@')
            {
                importsAllowed = HandleAtRule(
                    css, ref pos, rules, importRules, fontFaceRules, pageRules, mediaType,
                    viewportWidth, viewportHeight, importsAllowed);
                continue;
            }

            var selectors = ParseSelectorList(css, ref pos);
            if (selectors == null || selectors.Count == 0)
            {
                // Nothing usable — make sure we still make progress.
                if (pos < css.Length && css[pos] == '{')
                {
                    // Stray block (e.g. a leading '{' or a selector we
                    // could not read anything from) — skip the whole block.
                    // The old code left pos ON the '{' here and looped
                    // forever on such input.
                    SkipToMatchingBrace(css, ref pos);
                }
                else if (pos < css.Length)
                {
                    pos++;
                }
                continue;
            }

            importsAllowed = false;
            var declarations = ParseDeclarationBlock(css, ref pos);
            // Keep the full selector list together so cascade specificity is
            // evaluated against every matching selector in the rule.

            rules.Add(new CssRule(selectors, declarations));
        }

        return new CssStylesheet(rules, importRules, fontFaceRules, pageRules);
    }

    /// <summary>Parse an inline STYLE="…" attribute value.</summary>
    public static List<CssDeclaration> ParseInlineStyle(string style)
    {
        var declarations = new List<CssDeclaration>();
        if (string.IsNullOrWhiteSpace(style))
            return declarations;

        int pos = 0;
        ParseDeclarations(RemoveComments(style), ref pos, declarations, requireBraces: false);
        return declarations;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Lexical helpers
    // ─────────────────────────────────────────────────────────────────────

    private static string RemoveComments(string css)
    {
        var sb = new StringBuilder(css.Length);
        int pos = 0;
        char quote = '\0';
        while (pos < css.Length)
        {
            if (quote != '\0')
            {
                sb.Append(css[pos]);
                if (css[pos] == '\\' && pos + 1 < css.Length) { sb.Append(css[++pos]); }
                else if (css[pos] == quote) quote = '\0';
                pos++; continue;
            }
            if (css[pos] == '\'' || css[pos] == '"') { quote = css[pos]; sb.Append(css[pos++]); continue; }
            if (pos + 1 < css.Length && css[pos] == '/' && css[pos + 1] == '*')
            {
                pos += 2;
                while (pos < css.Length)
                {
                    if (pos + 1 < css.Length && css[pos] == '*' && css[pos + 1] == '/')
                    {
                        pos += 2;
                        break;
                    }
                    pos++;
                }
                sb.Append(' ');
            }
            else if (pos + 3 < css.Length &&
                     css[pos] == '<' && css[pos + 1] == '!' &&
                     css[pos + 2] == '-' && css[pos + 3] == '-')
            {
                pos += 4;
            }
            else if (pos + 2 < css.Length &&
                     css[pos] == '-' && css[pos + 1] == '-' && css[pos + 2] == '>')
            {
                pos += 3;
            }
            else
            {
                sb.Append(css[pos]);
                pos++;
            }
        }
        return sb.ToString();
    }

    private static void SkipWhitespace(string css, ref int pos)
    {
        while (pos < css.Length && char.IsWhiteSpace(css[pos]))
            pos++;
    }

    // ─────────────────────────────────────────────────────────────────────
    // @-rules
    // ─────────────────────────────────────────────────────────────────────

    private static bool HandleAtRule(string css, ref int pos,
        List<CssRule> rules, List<CssImportRule> importRules,
        List<CssFontFaceRule> fontFaceRules, List<CssPageRule> pageRules,
        string mediaType,
        float viewportWidth, float viewportHeight, bool importsAllowed)
    {
        pos++; // skip '@'

        var nameSb = new StringBuilder();
        while (pos < css.Length && !char.IsWhiteSpace(css[pos]) &&
               css[pos] != '(' && css[pos] != ';' && css[pos] != '{' &&
               css[pos] is not ('\'' or '"'))
        {
            nameSb.Append(char.ToLowerInvariant(css[pos]));
            pos++;
        }
        string name = nameSb.ToString();

        switch (name)
        {
            case "import":
                {
                    SkipWhitespace(css, ref pos);
                    string url = ParseUrlOrString(css, ref pos);
                    // CSS2: optional media descriptor after the URL
                    // ("@import url(a.css) screen, print;").
                    int mediaStart = pos;
                    SkipToSemicolonOrBrace(css, ref pos);
                    var media = ParseMediaList(css[mediaStart..pos]);
                    if (importsAllowed)
                        importRules.Add(new CssImportRule(url, media));
                    return importsAllowed;
                }

            case "charset":
                SkipToSemicolon(css, ref pos);
                return importsAllowed;

            case "media":
                {
                    SkipWhitespace(css, ref pos);
                    string media = ReadUntil(css, ref pos, '{');
                    bool apply = MediaQueryListApplies(
                        media, mediaType, viewportWidth, viewportHeight);

                    if (pos < css.Length && css[pos] == '{')
                    {
                        pos++;
                        int braceDepth = 1;
                        var mediaCss = new StringBuilder();
                        char quote = '\0';
                        bool escaped = false;
                        while (pos < css.Length && braceDepth > 0)
                        {
                            char current = css[pos];
                            if (escaped)
                                escaped = false;
                            else if (current == '\\')
                                escaped = true;
                            else if (quote != '\0')
                            {
                                if (current == quote)
                                    quote = '\0';
                            }
                            else if (current is '\'' or '"')
                                quote = current;
                            else if (current == '{')
                                braceDepth++;
                            else if (current == '}')
                                braceDepth--;

                            if (braceDepth > 0)
                                mediaCss.Append(current);
                            pos++;
                        }

                        if (apply)
                        {
                            var nested = ParseStylesheet(
                                mediaCss.ToString(), mediaType, viewportWidth, viewportHeight);
                            rules.AddRange(nested.Rules);
                            fontFaceRules.AddRange(nested.FontFaceRules);
                            pageRules.AddRange(nested.PageRules);
                        }
                    }
                    return false;
                }

            case "font-face":
                {
                    SkipWhitespace(css, ref pos);
                    if (pos >= css.Length || css[pos] != '{')
                    {
                        SkipToMatchingBrace(css, ref pos);
                        return false;
                    }

                    var declarations = ParseDeclarationBlock(
                        css, ref pos, expandShorthands: false);
                    var descriptors = new Dictionary<string, string>(
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var declaration in declarations)
                    {
                        if (!declaration.Important &&
                            FontFaceDescriptors.Contains(declaration.Property))
                            descriptors[declaration.Property] = declaration.Value;
                    }
                    fontFaceRules.Add(new CssFontFaceRule(descriptors));
                    return false;
                }

            case "page":
                {
                    string prelude = ReadUntil(css, ref pos, '{').Trim();
                    if (pos >= css.Length || css[pos] != '{')
                    {
                        SkipToMatchingBrace(css, ref pos);
                        return false;
                    }

                    var declarations = ParseDeclarationBlock(css, ref pos)
                        .Where(IsValidPageDeclaration)
                        .ToArray();
                    if (TryParsePageSelector(prelude, out string? pageName,
                            out string? pseudoClass))
                        pageRules.Add(new CssPageRule(pageName, pseudoClass, declarations));
                    return false;
                }

            default:
                // Unknown @-rules are ignored, but their blocks must be
                // consumed so the following stylesheet rules remain parseable.
                SkipToMatchingBrace(css, ref pos);
                return false;
        }
    }

    private static bool TryParsePageSelector(
        string prelude, out string? name, out string? pseudoClass)
    {
        name = null;
        pseudoClass = null;
        int colon = -1;
        bool escaped = false;
        for (int i = 0; i < prelude.Length; i++)
        {
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (prelude[i] == '\\')
                escaped = true;
            else if (prelude[i] == ':')
            {
                colon = i;
                break;
            }
        }

        string nameToken = (colon < 0 ? prelude : prelude[..colon]).Trim();
        string pseudoToken = colon < 0 ? string.Empty : prelude[(colon + 1)..].Trim();
        if (nameToken.Length > 0)
        {
            var parsedName = CssSelector.ParseSelector(nameToken);
            if (parsedName.Count != 1 || parsedName[0].Parts.Count != 1 ||
                parsedName[0].Parts[0].Kind != PartType.Type)
                return false;
            name = nameToken;
        }

        if (pseudoToken.Length > 0)
        {
            pseudoToken = pseudoToken.ToLowerInvariant();
            if (pseudoToken.Contains(':') ||
                pseudoToken is not ("left" or "right" or "first"))
                return false;
            pseudoClass = pseudoToken;
        }
        else if (colon >= 0)
        {
            return false;
        }

        return true;
    }

    private static bool IsValidPageDeclaration(CssDeclaration declaration)
    {
        string value = declaration.Value.Trim();
        var parts = SplitTopLevel(value);
        switch (declaration.Property.ToLowerInvariant())
        {
            case "size":
                if (parts.Count == 1 &&
                    parts[0].ToLowerInvariant() is "auto" or "portrait" or "landscape")
                    return true;
                return parts.Count is 1 or 2 && parts.All(IsPositivePageLength);

            case "marks":
                if (parts.Count == 1 && parts[0].Equals(
                        "none", StringComparison.OrdinalIgnoreCase))
                    return true;
                return parts.Count is 1 or 2 &&
                    parts.All(part => part.Equals("crop", StringComparison.OrdinalIgnoreCase) ||
                                      part.Equals("cross", StringComparison.OrdinalIgnoreCase)) &&
                    parts.Select(part => part.ToLowerInvariant()).Distinct().Count() == parts.Count;

            case "page":
                return value.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                       IsCssIdentifier(value);

            case "page-break-before":
            case "page-break-after":
                return value.ToLowerInvariant() is
                    "auto" or "always" or "avoid" or "left" or "right";

            case "page-break-inside":
                return value.ToLowerInvariant() is "auto" or "avoid";

            case "orphans":
            case "widows":
                return int.TryParse(value, System.Globalization.NumberStyles.None,
                           System.Globalization.CultureInfo.InvariantCulture, out int count) &&
                       count > 0;

            default:
                return true;
        }
    }

    private static bool IsPositivePageLength(string value)
    {
        string token = value.Trim().ToLowerInvariant();
        if (token == "0")
            return false;
        foreach (string unit in new[] { "px", "pt", "pc", "in", "cm", "mm", "em", "ex" })
        {
            if (!token.EndsWith(unit, StringComparison.Ordinal))
                continue;
            return double.TryParse(token[..^unit.Length],
                       System.Globalization.NumberStyles.Float,
                       System.Globalization.CultureInfo.InvariantCulture,
                       out double length) &&
                   double.IsFinite(length) && length > 0;
        }
        return false;
    }

    internal static bool IsCssIdentifier(string value)
    {
        var parsed = CssSelector.ParseSelector(value);
        return parsed.Count == 1 && parsed[0].Parts.Count == 1 &&
               parsed[0].Parts[0].Kind == PartType.Type;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Selectors
    // ─────────────────────────────────────────────────────────────────────

    private static List<CssSelector>? ParseSelectorList(string css, ref int pos)
    {
        int start = pos;
        int bracketDepth = 0;
        int parenthesisDepth = 0;
        char quote = '\0';
        bool escaped = false;

        while (pos < css.Length)
        {
            char current = css[pos];
            if (escaped)
                escaped = false;
            else if (current == '\\')
                escaped = true;
            else if (quote != '\0')
            {
                if (current == quote)
                    quote = '\0';
            }
            // Quotes are only legitimate inside [attr="…"] / :lang("…") —
            // a quote at TOP LEVEL (as in the selector ".b'") is already a
            // parse error. Entering quote state there swallowed the rest
            // of the stylesheet: every rule after the bad one died.
            // Record it as invalid instead; CssSelector.ParseSelector
            // drops that one selector and later rules keep working
            // (era recovery: a bad rule never poisons the sheet).
            else if (current is ('\'' or '"') &&
                     (bracketDepth > 0 || parenthesisDepth > 0))
                quote = current;
            else if (current == '[')
                bracketDepth++;
            else if (current == ']' && bracketDepth > 0)
                bracketDepth--;
            else if (bracketDepth == 0 && current == '(')
                parenthesisDepth++;
            else if (bracketDepth == 0 && current == ')' && parenthesisDepth > 0)
                parenthesisDepth--;
            else if (current == '{' && bracketDepth == 0 && parenthesisDepth == 0)
                break;
            pos++;
        }

        var parsed = CssSelector.ParseSelector(css[start..pos]);
        var selectors = parsed
            .Where(selector => IsValidPseudoElementPlacement(selector.Parts))
            .ToList();
        return selectors.Count > 0 ? selectors : null;
    }

    private static bool IsValidPseudoElementPlacement(
        IReadOnlyList<SelectorPart> parts)
    {
        int pseudoElementIndex = -1;
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i].Kind != PartType.PseudoElement)
                continue;

            if (pseudoElementIndex >= 0)
                return false;
            pseudoElementIndex = i;
        }

        return pseudoElementIndex < 0 || pseudoElementIndex == parts.Count - 1;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Declarations
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Parse a comma-separated CSS2 media list ("screen, print") into
    /// lowercase tokens.  Empty/whitespace → null (all media).
    /// </summary>
    private static IReadOnlyList<string>? ParseMediaList(string descriptor)
    {
        if (string.IsNullOrWhiteSpace(descriptor))
            return null;
        var parts = SplitByTopLevelComma(descriptor)
            .Select(p => p.Trim().Trim(';', '}').Trim())
            .Where(p => p.Length > 0)
            .Select(p => p.ToLowerInvariant())
            .ToList();
        return parts.Count > 0 ? parts : null;
    }

    internal static bool MediaQueryListApplies(
        string mediaList, string mediaType, float viewportWidth, float viewportHeight) =>
        SplitByTopLevelComma(mediaList).Any(query =>
            MediaQueryApplies(query, mediaType, viewportWidth, viewportHeight));

    private static bool MediaQueryApplies(
        string query, string mediaType, float viewportWidth, float viewportHeight)
    {
        var tokens = SplitTopLevel(query.Trim());
        if (tokens.Count == 0)
            return true;

        bool negate = tokens[0].Equals("not", StringComparison.OrdinalIgnoreCase);
        int index = negate || tokens[0].Equals("only", StringComparison.OrdinalIgnoreCase)
            ? 1 : 0;
        bool hasMediaType = index < tokens.Count && !tokens[index].StartsWith('(');
        // Era recovery: a media NAME stops at the first character that
        // cannot be part of one ("screen%" → "screen", "screen 49327409
        // invalid" → the junk after "screen" is not a feature either).
        // HTML 4.01 style/link media attributes were routinely written
        // as free text ("all or nothing"), and IE5/NS4.7 matched by the
        // leading valid media name only — a strict token compare made
        // every such sheet dead. Media FEATURES (the parenthesised part)
        // still parse strictly; the truncation only repairs the type.
        string type = hasMediaType ? TruncateMediaName(tokens[index++]) : "all";
        bool applies = type is "all" || type.Equals(mediaType, StringComparison.OrdinalIgnoreCase);

        while (applies && index < tokens.Count)
        {
            // Era recovery part 2: anything after the media name that is not
            // a strict "and (feature)" chain ("all or nothing", "screen
            // 49327409 invalid") is IGNORED — IE5/NS4.7 decided the sheet
            // on the leading media name alone. Real CSS2 feature expressions
            // still evaluate strictly.
            if (tokens[index].Equals("and", StringComparison.OrdinalIgnoreCase) &&
                index + 1 < tokens.Count)
            {
                if (!TryEvaluateMediaFeature(tokens[index + 1], viewportWidth, viewportHeight))
                {
                    applies = false;
                    break;
                }
                index += 2;
                continue;
            }
            index++;
        }

        return negate ? !applies : applies;
    }

    /// <summary>Longest leading run of media-name characters
    /// ([a-zA-Z0-9-]), lowercased — "screen%" → "screen".</summary>
    private static string TruncateMediaName(string raw)
    {
        int length = 0;
        while (length < raw.Length &&
               (char.IsAsciiLetterOrDigit(raw[length]) || raw[length] == '-'))
            length++;
        return raw[..length].ToLowerInvariant();
    }

    private static bool TryEvaluateMediaFeature(
        string token, float viewportWidth, float viewportHeight)
    {
        string feature = token.Trim();
        if (feature.Length < 3 || feature[0] != '(' || feature[^1] != ')')
            return false;
        feature = feature[1..^1].Trim();
        int colon = feature.IndexOf(':');
        if (colon < 0)
            return feature.Equals("color", StringComparison.OrdinalIgnoreCase);

        string name = feature[..colon].Trim().ToLowerInvariant();
        string value = feature[(colon + 1)..].Trim();
        float? dimension = name.EndsWith("-width", StringComparison.Ordinal)
            ? viewportWidth
            : name.EndsWith("-height", StringComparison.Ordinal) ? viewportHeight : null;
        if (dimension == null)
            return false;

        float expected = ComputedStyle.ParseLength(
            value, 16f, viewportWidth, float.NaN);
        if (!float.IsFinite(expected))
            return false;

        return name switch
        {
            "width" or "height" => Math.Abs(dimension.Value - expected) < 0.01f,
            "min-width" or "min-height" => dimension.Value >= expected,
            "max-width" or "max-height" => dimension.Value <= expected,
            _ => false
        };
    }

    private static List<string> SplitByTopLevelComma(string value)
    {
        var result = new List<string>();
        int start = 0;
        int depth = 0;
        char quote = '\0';
        bool escaped = false;
        for (int i = 0; i <= value.Length; i++)
        {
            char current = i < value.Length ? value[i] : ',';
            if (escaped)
                escaped = false;
            else if (current == '\\')
                escaped = true;
            else if (quote != '\0')
            {
                if (current == quote)
                    quote = '\0';
            }
            else if (current is '\'' or '"')
                quote = current;
            else if (current == '(' || current == '[')
                depth++;
            else if ((current == ')' || current == ']') && depth > 0)
                depth--;
            else if (current == ',' && depth == 0)
            {
                result.Add(value[start..i]);
                start = i + 1;
            }
        }
        return result;
    }

    private static List<CssDeclaration> ParseDeclarationBlock(
        string css, ref int pos, bool expandShorthands = true)
    {
        var declarations = new List<CssDeclaration>();
        ParseDeclarations(css, ref pos, declarations, requireBraces: true,
            expandShorthands: expandShorthands);
        return declarations;
    }

    private static void ParseDeclarations(string css, ref int pos,
        List<CssDeclaration> declarations, bool requireBraces,
        bool expandShorthands = true)
    {
        if (requireBraces)
        {
            SkipWhitespace(css, ref pos);
            if (pos >= css.Length || css[pos] != '{')
                return;
            pos++;
        }

        while (pos < css.Length)
        {
            SkipWhitespace(css, ref pos);
            if (pos >= css.Length)
                break;

            char c = css[pos];

            if (c == ';')
            {
                pos++;
                continue;
            }

            if (c == '}')
            {
                pos++;
                break;
            }

            // Property name
            int nameStart = pos;
            while (pos < css.Length &&
                   css[pos] != ':' && !char.IsWhiteSpace(css[pos]) &&
                   css[pos] != ';' && css[pos] != '}')
            {
                pos++;
            }
            if (pos >= css.Length) break;

            string property = css[nameStart..pos].ToLowerInvariant().Trim();
            if (property.Length == 0)
            {
                pos++;
                continue;
            }

            SkipWhitespace(css, ref pos);

            if (pos >= css.Length || css[pos] != ':')
            {
                SkipToSemicolonOrBrace(css, ref pos);
                continue;
            }
            pos++; // ':'

            SkipWhitespace(css, ref pos);

            // Value: up to ';' or '}' at paren-depth 0
            var valueSb = new StringBuilder();
            int parenDepth = 0;
            char quote = '\0';
            bool invalidValue = false;
            while (pos < css.Length)
            {
                char v = css[pos];
                if (quote != '\0')
                {
                    valueSb.Append(v);
                    if (v == '\\' && pos + 1 < css.Length) valueSb.Append(css[++pos]);
                    else if (v == quote) quote = '\0';
                    pos++;
                    continue;
                }
                if (v is '\'' or '"') { quote = v; valueSb.Append(v); pos++; continue; }
                if ((v == ';' || v == '}') && parenDepth == 0) break;
                if (v == ':' && parenDepth == 0)
                    invalidValue = true;
                if (v == '(') parenDepth++;
                else if (v == ')') parenDepth = Math.Max(0, parenDepth - 1);
                valueSb.Append(v); pos++;
            }

            if (pos < css.Length && css[pos] == ';')
                pos++;

            if (invalidValue)
                continue;

            string value = valueSb.ToString().Trim();

            // !important
            bool important = false;
            int bang = value.LastIndexOf('!');
            if (bang >= 0)
            {
                var afterBang = value[(bang + 1)..].Trim();
                if (afterBang.Equals("important", StringComparison.OrdinalIgnoreCase))
                {
                    important = true;
                    value = value[..bang].Trim();
                }
            }

            if (value.Length == 0)
                continue;

            // Shorthand expansion → individual declarations.  Unknown
            // properties pass through unexpanded; ComputedStyle ignores them.
            if (expandShorthands)
            {
                foreach (var (prop, val) in ExpandShorthand(property, value))
                    declarations.Add(new CssDeclaration(prop, val, important));
            }
            else
            {
                declarations.Add(new CssDeclaration(property, value, important));
            }
        }
    }

    /// <summary>
    /// Expand shorthand properties into (property, value) pairs.  Everything
    /// else returns a single (property, value) entry.
    /// </summary>
    private static IEnumerable<(string Prop, string Val)> ExpandShorthand(string property, string value)
    {
        // CSS2 'inherit' on a shorthand must NOT be split into longhands —
        // ComputedStyle.ApplyInherit copies every sub-property from the
        // parent as a unit (border: inherit pulls the parent's computed
        // width/style/color for all four sides).  Expanding here would
        // keep only the pieces the per-shorthand expansion happens to
        // recognise and reset the rest to initial values.
        if (value.Trim().Equals("inherit", StringComparison.OrdinalIgnoreCase))
            return new[] { (property, value) };

        switch (property)
        {
            case "border-width":
            case "border-top-width":
            case "border-right-width":
            case "border-bottom-width":
            case "border-left-width":
                return IsValidBorderWidthList(value)
                    ? new[] { (property, value) }
                    : Array.Empty<(string, string)>();

            case "margin":
                return ExpandBox(property, value);

            case "padding":
                return ExpandBox(property, value);

            case "border":
                {
                    if (!TryParseBorderComponents(value,
                        out string width, out string style, out string color))
                        return Array.Empty<(string, string)>();

                    return ExpandBorderSides(
                        new[] { "top", "right", "bottom", "left" }, width, style, color);
                }

            // Per-side border shorthands (CSS1 core): border-bottom: 2px
            // solid #000080 — the "horizontal rule under a heading" idiom.
            // These used to fall through to the default branch and VANISH
            // entirely (no expansion, no longhands, nothing painted), so
            // every CSS page that underlined its headings with a bottom
            // border rendered without the rule.
            case "border-top":
            case "border-right":
            case "border-bottom":
            case "border-left":
                {
                    string side = property["border-".Length..];
                    if (!TryParseBorderComponents(value,
                        out string width, out string style, out string color))
                        return Array.Empty<(string, string)>();

                    return ExpandBorderSides(new[] { side }, width, style, color);
                }

            case "font":
                return ExpandFont(value);

            case "list-style":
                {
                    string type = "disc";
                    string position = "outside";
                    string image = "none";
                    bool hasType = false;
                    foreach (var part in SplitTopLevel(value))
                    {
                        var lower = part.ToLowerInvariant();
                        if (lower != "none" && IsListStyleType(lower))
                        {
                            type = part;
                            hasType = true;
                        }
                        else if (lower is "inside" or "outside")
                            position = part;
                        else if (lower.StartsWith("url("))
                            image = part;
                        else if (lower == "none")
                        {
                            if (!hasType)
                            {
                                type = "none";
                                hasType = true;
                            }
                            image = "none";
                        }
                        else
                            return Array.Empty<(string, string)>();
                    }
                    return new[]
                    {
                        ("list-style-type", type),
                        ("list-style-position", position),
                        ("list-style-image", image)
                    };
                }

            default:
                // background and other multi-value properties are handled
                // whole by ComputedStyle.Apply.
                return new[] { (property, value) };
        }
    }

    private static bool IsValidBorderWidthList(string value)
    {
        var parts = SplitTopLevel(value);
        if (parts.Count is < 1 or > 4)
            return false;

        return parts.All(IsValidBorderWidth);
    }

    private static bool IsValidBorderWidth(string value)
    {
        string token = value.Trim().ToLowerInvariant();
        if (token is "thin" or "medium" or "thick")
            return true;

        string number = token;
        bool hasUnit = false;
        foreach (string unit in new[] { "px", "pt", "pc", "in", "cm", "mm", "em", "ex" })
        {
            if (!token.EndsWith(unit, StringComparison.Ordinal))
                continue;
            number = token[..^unit.Length];
            hasUnit = true;
            break;
        }

        if (!hasUnit && token != "0")
            return false;

        return double.TryParse(number,
                   System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture,
                   out double parsed) &&
               double.IsFinite(parsed) && parsed >= 0;
    }

    private static IEnumerable<(string, string)> ExpandBox(string property, string value)
    {
        var parts = SplitTopLevel(value);
        if (parts.Count is < 1 or > 4 ||
            parts.Any(part => !IsValidLengthOrPercent(part, property == "margin") ||
                (property == "padding" && !IsNonNegativeLengthOrPercent(part))))
            return Array.Empty<(string, string)>();

        string[] box = parts.Count switch
        {
            1 => new[] { parts[0], parts[0], parts[0], parts[0] },
            2 => new[] { parts[0], parts[1], parts[0], parts[1] },
            3 => new[] { parts[0], parts[1], parts[2], parts[1] },
            _ => new[] { parts[0], parts[1], parts[2], parts[3] }
        };

        return new[]
        {
            (property + "-top",    box[0]),
            (property + "-right",  box[1]),
            (property + "-bottom", box[2]),
            (property + "-left",   box[3])
        };
    }

    private static IEnumerable<(string, string)> ExpandFont(string value)
    {
        var parts = SplitTopLevel(value);

        // CSS2 system fonts — font: caption | icon | menu | message-box |
        // small-caption | status-bar.  Mapped to plausible Win98 desktop
        // values (MS Sans Serif at the era control sizes).
        if (parts.Count == 1)
        {
            string? sysSize = parts[0].ToLowerInvariant() switch
            {
                "caption" or "icon" or "menu" => "13px",
                "message-box" => "14px",
                "small-caption" => "11px",
                "status-bar" => "12px",
                _ => null
            };
            if (sysSize != null)
            {
                return new[]
                {
                    ("font-style", "normal"),
                    ("font-variant", "normal"),
                    ("font-weight", "normal"),
                    ("font-size", sysSize),
                    ("font-family", "MS Sans Serif, sans-serif")
                };
            }
        }

        string fontStyle = "normal", fontVariant = "normal", fontWeight = "normal";
        string? size = null, lineHeight = null, family = null;

        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var lower = part.ToLowerInvariant();

            if (size != null)
                break;

            if (lower is "italic" or "oblique") { fontStyle = part; continue; }
            if (lower == "small-caps") { fontVariant = part; continue; }
            if (lower is "bold" or "bolder" or "lighter" ||
                (lower.Length == 3 && int.TryParse(lower, out _)))
            { fontWeight = part; continue; }

            // "12px/1.5" — size and line-height glued together (no spaces).
            // The old code only recognised a separate "/1.5" token, so the
            // common glued form silently lost BOTH size and family.
            if (part.Contains('/'))
            {
                var bits = part.Split('/', 2);
                if (LooksLikeSize(bits[0].ToLowerInvariant()))
                {
                    size = bits[0];
                    if (bits.Length > 1)
                        lineHeight = bits[1];
                    if (i + 1 < parts.Count)
                        family = string.Join(" ", parts.Skip(i + 1));
                    break;
                }
            }

            if (LooksLikeSize(lower))
            {
                size = part;
                if (i + 1 < parts.Count && parts[i + 1].StartsWith("/"))
                {
                    lineHeight = parts[i + 1][1..];
                    i++;
                }
                if (i + 1 < parts.Count)
                    family = string.Join(" ", parts.Skip(i + 1));
                break;
            }
        }

        if (size == null || family == null)
            return Array.Empty<(string, string)>();

        var result = new List<(string, string)>
        {
            ("font-style", fontStyle),
            ("font-variant", fontVariant),
            ("font-weight", fontWeight)
        };
        if (size != null) result.Add(("font-size", size));
        if (lineHeight != null) result.Add(("line-height", lineHeight));
        if (family != null) result.Add(("font-family", family));
        return result;

        static bool LooksLikeSize(string p) =>
            IsFontSizeLength(p) ||
            p is "xx-small" or "x-small" or "small" or "medium"
                   or "large" or "x-large" or "xx-large";
    }

    /// <summary>Any token usable as a length: px/pt/em or a bare number.</summary>
    internal static bool IsLengthToken(string s)
    {
        string token = s.Trim().ToLowerInvariant();
        foreach (string unit in new[] { "px", "pt", "pc", "in", "cm", "mm", "em", "ex" })
            if (token.EndsWith(unit, StringComparison.Ordinal))
                return IsFiniteNumber(token[..^unit.Length]);
        return IsFiniteNumber(token);
    }

    private static bool IsFontSizeLength(string value)
    {
        string token = value.ToLowerInvariant();
        if (token == "0")
            return true;
        if (token.EndsWith('%'))
            return IsFiniteNumber(token[..^1]);
        foreach (string unit in new[] { "px", "pt", "pc", "in", "cm", "mm", "em", "ex" })
            if (token.EndsWith(unit, StringComparison.Ordinal))
                return IsFiniteNumber(token[..^unit.Length]);
        return false;
    }

    private static bool IsFiniteNumber(string value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double parsed) &&
        double.IsFinite(parsed);

    private static bool IsValidLengthOrPercent(string value, bool allowAuto)
    {
        string token = value.Trim().ToLowerInvariant();
        if (allowAuto && token == "auto")
            return true;
        if (token.EndsWith('%'))
            return IsFiniteNumber(token[..^1]);

        foreach (string unit in new[] { "px", "pt", "pc", "in", "cm", "mm", "em", "ex" })
            if (token.EndsWith(unit, StringComparison.Ordinal))
                return IsFiniteNumber(token[..^unit.Length]);

        return token == "0";
    }

    private static bool IsNonNegativeLengthOrPercent(string value)
    {
        string token = value.Trim().ToLowerInvariant();
        string number = token;
        if (token.EndsWith('%'))
            number = token[..^1];
        else
        {
            foreach (string unit in new[] { "px", "pt", "pc", "in", "cm", "mm", "em", "ex" })
            {
                if (!token.EndsWith(unit, StringComparison.Ordinal))
                    continue;
                number = token[..^unit.Length];
                break;
            }
        }

        return double.TryParse(number,
                   System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture,
                   out double parsed) &&
               double.IsFinite(parsed) && parsed >= 0;
    }

    internal static bool TryParseBorderComponents(
        string value, out string width, out string style, out string color)
    {
        width = "medium";
        style = "none";
        color = "currentColor";
        bool hasWidth = false, hasStyle = false, hasColor = false;

        foreach (string part in SplitTopLevel(value))
        {
            string lower = part.ToLowerInvariant();
            if (lower is "none" or "hidden" or "dotted" or "dashed" or "solid" or
                "double" or "groove" or "ridge" or "inset" or "outset")
            {
                if (hasStyle) return false;
                style = part;
                hasStyle = true;
            }
            else if (IsValidBorderWidth(part))
            {
                if (hasWidth) return false;
                width = part;
                hasWidth = true;
            }
            else if (!hasColor && (lower == "currentcolor" ||
                     ComputedStyle.ParseColor(part, Retro96.Drawing.Color.Empty) !=
                     Retro96.Drawing.Color.Empty))
            {
                color = part;
                hasColor = true;
            }
            else
                return false;
        }

        return true;
    }

    private static IEnumerable<(string, string)> ExpandBorderSides(
        IEnumerable<string> sides, string width, string style, string color)
    {
        var result = new List<(string, string)>();
        foreach (string side in sides)
        {
            result.Add(($"border-{side}-width", width));
            result.Add(($"border-{side}-style", style));
            result.Add(($"border-{side}-color", color));
        }
        return result;
    }

    private static bool IsListStyleType(string value) =>
        value is "disc" or "circle" or "square" or "decimal" or "decimal-leading-zero" or
            "lower-alpha" or "lower-latin" or "upper-alpha" or "upper-latin" or
            "lower-greek" or "lower-roman" or "upper-roman" or "armenian" or
            "georgian" or "hebrew" or "hiragana" or "katakana" or "hiragana-iroha" or
            "katakana-iroha" or "cjk-ideographic" or "a" or "A" or "i" or "I" or "none";

    // ─────────────────────────────────────────────────────────────────────
    // Shared utilities
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>Split on whitespace, keeping parenthesised groups intact.</summary>
    internal static List<string> SplitTopLevel(string value)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        int depth = 0;
        char quote = '\0';
        bool escaped = false;
        foreach (char c in value)
        {
            if (escaped)
            {
                sb.Append(c);
                escaped = false;
                continue;
            }
            if (c == '\\')
            {
                sb.Append(c);
                escaped = true;
                continue;
            }
            if (quote != '\0')
            {
                sb.Append(c);
                if (c == quote)
                    quote = '\0';
                continue;
            }
            if (c is '\'' or '"')
            {
                quote = c;
                sb.Append(c);
                continue;
            }
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']' && depth > 0) depth--;

            if (depth == 0 && char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) { parts.Add(sb.ToString()); sb.Clear(); }
            }
            else
            {
                sb.Append(c);
            }
        }
        if (sb.Length > 0) parts.Add(sb.ToString());
        return parts;
    }

    private static string ParseUrlOrString(string css, ref int pos)
    {
        SkipWhitespace(css, ref pos);
        if (pos >= css.Length)
            return "";

        // url(...)
        if (pos + 3 < css.Length &&
            (css[pos] is 'u' or 'U') && (css[pos + 1] is 'r' or 'R') &&
            (css[pos + 2] is 'l' or 'L') && css[pos + 3] == '(')
        {
            pos += 4;
            SkipWhitespace(css, ref pos);
            var sb = new StringBuilder();
            int depth = 1;
            char quote = '\0';
            while (pos < css.Length && depth > 0)
            {
                char current = css[pos];
                if (current == '\\')
                {
                    AppendCssEscape(css, ref pos, sb);
                    continue;
                }
                if (quote != '\0')
                {
                    if (current == quote)
                        quote = '\0';
                }
                else if (current is '\'' or '"')
                    quote = current;
                else if (current == '(')
                    depth++;
                else if (current == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        pos++;
                        break;
                    }
                }
                sb.Append(current);
                pos++;
            }
            return sb.ToString().Trim().Trim('\'', '"');
        }

        // Quoted string
        if (css[pos] is '"' or '\'')
        {
            char quote = css[pos];
            pos++;
            var sb = new StringBuilder();
            while (pos < css.Length)
            {
                if (css[pos] == '\\')
                {
                    AppendCssEscape(css, ref pos, sb);
                    continue;
                }
                else if (css[pos] == quote)
                    break;
                sb.Append(css[pos]);
                pos++;
            }
            if (pos < css.Length) pos++;
            return sb.ToString();
        }

        // Bare token
        var bareSb = new StringBuilder();
        while (pos < css.Length && !char.IsWhiteSpace(css[pos]) && css[pos] != ')' && css[pos] != ';')
        {
            bareSb.Append(css[pos]);
            pos++;
        }
        return bareSb.ToString();
    }

    private static void AppendCssEscape(string css, ref int pos, StringBuilder output)
    {
        pos++;
        if (pos >= css.Length)
        {
            output.Append('\uFFFD');
            return;
        }

        if (css[pos] is '\r' or '\n' or '\f')
        {
            if (css[pos] == '\r' && pos + 1 < css.Length && css[pos + 1] == '\n')
                pos++;
            pos++;
            return;
        }

        int hexStart = pos;
        while (pos < css.Length && pos - hexStart < 6 &&
               Uri.IsHexDigit(css[pos]))
            pos++;

        if (pos > hexStart)
        {
            if (int.TryParse(css.AsSpan(hexStart, pos - hexStart),
                    System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out int codePoint) &&
                Rune.IsValid(codePoint) && codePoint != 0)
            {
                output.Append(new Rune(codePoint).ToString());
            }
            else
            {
                output.Append('\uFFFD');
            }

            if (pos < css.Length && char.IsWhiteSpace(css[pos]))
            {
                if (css[pos] == '\r' && pos + 1 < css.Length && css[pos + 1] == '\n')
                    pos++;
                pos++;
            }
            return;
        }

        output.Append(css[pos]);
        pos++;
    }

    private static string ReadUntil(string css, ref int pos, char terminator)
    {
        int start = pos;
        char quote = '\0';
        bool escaped = false;
        int depth = 0;
        while (pos < css.Length)
        {
            char current = css[pos];
            if (escaped)
                escaped = false;
            else if (current == '\\')
                escaped = true;
            else if (quote != '\0')
            {
                if (current == quote)
                    quote = '\0';
            }
            else if (current is '\'' or '"')
                quote = current;
            else if (current == '(' || current == '[')
                depth++;
            else if ((current == ')' || current == ']') && depth > 0)
                depth--;
            else if (current == terminator && depth == 0)
                break;
            pos++;
        }
        return css[start..pos];
    }

    private static void SkipToSemicolon(string css, ref int pos)
    {
        SkipToDelimiter(css, ref pos, ';', '\0');
        if (pos < css.Length) pos++;
    }

    private static void SkipToSemicolonOrBrace(string css, ref int pos)
    {
        SkipToDelimiter(css, ref pos, ';', '}');
        if (pos < css.Length && css[pos] == ';')
            pos++;
    }

    private static void SkipToDelimiter(
        string css, ref int pos, char first, char second)
    {
        char quote = '\0';
        bool escaped = false;
        int depth = 0;
        while (pos < css.Length)
        {
            char current = css[pos];
            if (escaped)
                escaped = false;
            else if (current == '\\')
                escaped = true;
            else if (quote != '\0')
            {
                if (current == quote)
                    quote = '\0';
            }
            else if (current is '\'' or '"')
                quote = current;
            else if (current == '(' || current == '[')
                depth++;
            else if ((current == ')' || current == ']') && depth > 0)
                depth--;
            else if (depth == 0 && (current == first || current == second))
                return;
            pos++;
        }
    }

    /// <summary>
    /// Skips a whole { … } block (or up to ';' for blockless rules).
    /// The old version kept scanning after the closing brace until it met
    /// ANOTHER '}' and then skipped that one too — so an unknown @rule
    /// like @font-face consumed the closing brace of the rule after it,
    /// turning that rule's declarations into garbage.
    /// </summary>
    private static void SkipToMatchingBrace(string css, ref int pos)
    {
        // Find the block (or a blockless terminator first)
        while (pos < css.Length && css[pos] != '{' && css[pos] != ';')
        {
            if (char.IsWhiteSpace(css[pos])) { pos++; continue; }
            // Some other construct — bail out; the caller's loop advances.
            return;
        }
        if (pos >= css.Length)
            return;
        if (css[pos] == ';')
        {
            pos++;
            return;
        }

        pos++; // consume '{'
        int depth = 1;
        char quote = '\0';
        bool escaped = false;
        while (pos < css.Length && depth > 0)
        {
            char current = css[pos];
            if (escaped)
                escaped = false;
            else if (current == '\\')
                escaped = true;
            else if (quote != '\0')
            {
                if (current == quote)
                    quote = '\0';
            }
            else if (current is '\'' or '"')
                quote = current;
            else if (current == '{')
                depth++;
            else if (current == '}')
                depth--;
            pos++;
        }
    }
}