using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Retro96.Engine.Dom;
using Retro96.Engine.Network;

namespace Retro96.Engine.Css;

/// <summary>
/// A parsed CSS1 selector.  Parts are stored left-to-right; matching runs
/// RIGHT-TO-LEFT (rightmost simple selector matches the element, combinators
/// walk up/across the tree) — the same shape as real engines, which makes
/// descendant / child / sibling selectors actually work.
/// </summary>
public record CssSelector(IReadOnlyList<SelectorPart> Parts)
{
    public string? PseudoElementName =>
        GetPseudoElementName();

    private string? GetPseudoElementName()
    {
        foreach (var part in Parts)
            if (part.Kind == PartType.PseudoElement)
                return part.Value;
        return null;
    }

    /// <summary>
    /// Specificity (b, c, d): b = IDs, c = classes/attributes/pseudo-classes,
    /// d = types/pseudo-elements.
    /// </summary>
    public (int b, int c, int d) Specificity
    {
        get
        {
            int b = 0, c = 0, d = 0;
            foreach (var part in Parts)
            {
                switch (part.Kind)
                {
                    case PartType.Id: b++; break;
                    case PartType.Class:
                    case PartType.PseudoClass:
                    case PartType.Attribute: c++; break;
                    case PartType.Type:
                    case PartType.PseudoElement: d++; break;
                }
            }
            return (b, c, d);
        }
    }

    /// <summary>
    /// Parse a selector string (used by querySelector / querySelectorAll).
    /// Supports type, .class, #id, [attr], :pseudo, ::pseudo-element, and
    /// the combinators ' ', '&gt;', '+', '~'.
    /// </summary>
    public static List<CssSelector> ParseSelector(string selector)
    {
        var selectors = new List<CssSelector>();
        if (string.IsNullOrWhiteSpace(selector))
            return selectors;

        int start = 0;
        int bracketDepth = 0;
        int parenthesisDepth = 0;
        char quote = '\0';
        bool escaped = false;
        for (int i = 0; i <= selector.Length; i++)
        {
            char current = i < selector.Length ? selector[i] : ',';
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (current == '\\')
            {
                escaped = true;
                continue;
            }
            if (quote != '\0')
            {
                if (current == quote)
                    quote = '\0';
                continue;
            }
            if (current is ('\'' or '"') &&
                (bracketDepth > 0 || parenthesisDepth > 0))
            {
                quote = current;
                continue;
            }
            if (current == '[')
                bracketDepth++;
            else if (current == ']' && bracketDepth > 0)
                bracketDepth--;
            else if (bracketDepth == 0 && current == '(')
                parenthesisDepth++;
            else if (bracketDepth == 0 && current == ')' && parenthesisDepth > 0)
                parenthesisDepth--;
            else if (current == ',' && bracketDepth == 0 && parenthesisDepth == 0)
            {
                var parts = ParseOneSelector(selector[start..i]);
                if (parts.Count > 0 && !HasInvalidIdentifier(parts))
                    selectors.Add(new CssSelector(parts));
                start = i + 1;
            }
        }
        return selectors;
    }

    private static bool HasInvalidIdentifier(IReadOnlyList<SelectorPart> parts) =>
        parts.Any(part =>
            (part.Kind is PartType.Type or PartType.Class or PartType.Id) &&
            part.Value == null);

    private static List<SelectorPart> ParseOneSelector(string selector)
    {
        var parts = new List<SelectorPart>();
        int i = 0;

        while (i < selector.Length)
        {
            char c = selector[i];

            if (char.IsWhiteSpace(c))
            {
                while (i < selector.Length && char.IsWhiteSpace(selector[i]))
                    i++;
                if (i < selector.Length && selector[i] is '>' or '+' or '~')
                    continue;
                if (parts.Count > 0 &&
                    parts[^1].Kind is not (PartType.Descendant or PartType.Child or
                        PartType.AdjacentSibling or PartType.GeneralSibling) &&
                    i < selector.Length)
                    parts.Add(new SelectorPart(PartType.Descendant, null));
                continue;
            }

            if (c is '>' or '+' or '~')
            {
                if (parts.Count == 0 || parts[^1].Kind is PartType.Descendant or
                    PartType.Child or PartType.AdjacentSibling or PartType.GeneralSibling)
                    return InvalidSelector();
                parts.Add(new SelectorPart(
                    c == '>' ? PartType.Child :
                    c == '+' ? PartType.AdjacentSibling :
                              PartType.GeneralSibling, null));
                i++;
                continue;
            }

            if (c == '[')
            {
                int contentStart = ++i;
                char attributeQuote = '\0';
                bool attributeEscape = false;
                while (i < selector.Length)
                {
                    char attributeChar = selector[i];
                    if (attributeEscape)
                        attributeEscape = false;
                    else if (attributeChar == '\\')
                        attributeEscape = true;
                    else if (attributeQuote != '\0')
                    {
                        if (attributeChar == attributeQuote)
                            attributeQuote = '\0';
                    }
                    else if (attributeChar is '\'' or '"')
                        attributeQuote = attributeChar;
                    else if (attributeChar == ']')
                        break;
                    i++;
                }
                if (i >= selector.Length)
                    return InvalidSelector();
                parts.Add(new SelectorPart(
                    PartType.Attribute, selector[contentStart..i].Trim()));
                i++;
                continue;
            }

            if (c is '.' or '#')
            {
                char marker = c;
                int identifierStart = ++i;
                string identifier = ReadIdentifier(selector, ref i, out bool valid);
                if (i == identifierStart)
                    return InvalidSelector();
                parts.Add(new SelectorPart(
                    marker == '.' ? PartType.Class : PartType.Id,
                    valid ? identifier : null));
                continue;
            }

            if (c == ':')
            {
                bool isElement = i + 1 < selector.Length && selector[i + 1] == ':';
                i += isElement ? 2 : 1;
                int nameStart = i;
                string name = ReadIdentifier(selector, ref i, out bool valid);
                if (i == nameStart || !valid)
                    return InvalidSelector();

                if (i < selector.Length && selector[i] == '(')
                {
                    int argumentStart = ++i;
                    int depth = 1;
                    char argumentQuote = '\0';
                    bool argumentEscape = false;
                    while (i < selector.Length && depth > 0)
                    {
                        char argumentChar = selector[i];
                        if (argumentEscape)
                            argumentEscape = false;
                        else if (argumentChar == '\\')
                            argumentEscape = true;
                        else if (argumentQuote != '\0')
                        {
                            if (argumentChar == argumentQuote)
                                argumentQuote = '\0';
                        }
                        else if (argumentChar is '\'' or '"')
                            argumentQuote = argumentChar;
                        else if (argumentChar == '(')
                            depth++;
                        else if (argumentChar == ')')
                            depth--;
                        i++;
                    }
                    if (depth != 0)
                        return InvalidSelector();
                    name += "(" + selector[argumentStart..(i - 1)] + ")";
                }

                bool legacyPseudoElement = !isElement &&
                    IsPseudoElementName(name);
                parts.Add(new SelectorPart(
                    isElement || legacyPseudoElement
                        ? PartType.PseudoElement
                        : PartType.PseudoClass,
                    name.ToLowerInvariant()));
                continue;
            }

            if (c == '*')
            {
                parts.Add(new SelectorPart(PartType.Universal, null));
                i++;
                continue;
            }

            int typeStart = i;
            string type = ReadIdentifier(selector, ref i, out bool validType);
            if (i == typeStart)
                return InvalidSelector();
            if (!validType)
                return InvalidSelector();
            parts.Add(new SelectorPart(PartType.Type, type.ToLowerInvariant()));
        }

        if (parts.Count == 0 || parts[^1].Kind is PartType.Descendant or
            PartType.Child or PartType.AdjacentSibling or PartType.GeneralSibling)
            return InvalidSelector();
        return parts;
    }

    private static List<SelectorPart> InvalidSelector() =>
        [new SelectorPart(PartType.Class, null)];

    private static string ReadIdentifier(string text, ref int index, out bool valid)
    {
        var decoded = new System.Text.StringBuilder();
        valid = true;
        bool first = true;
        bool startsWithHyphen = false;
        while (index < text.Length)
        {
            char c = text[index];
            if (c == '\\')
            {
                index++;
                if (index >= text.Length || text[index] is '\r' or '\n' or '\f')
                {
                    valid = false;
                    break;
                }

                int hexStart = index;
                while (index < text.Length && index - hexStart < 6 &&
                    Uri.IsHexDigit(text[index]))
                    index++;
                if (index > hexStart)
                {
                    if (index < text.Length && char.IsWhiteSpace(text[index]))
                        index++;
                    if (int.TryParse(text[hexStart..(index > hexStart &&
                            char.IsWhiteSpace(text[index - 1]) ? index - 1 : index)],
                            System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out int codePoint) &&
                        Rune.IsValid(codePoint))
                        decoded.Append(new Rune(codePoint).ToString());
                    else
                        decoded.Append('\uFFFD');
                }
                else
                {
                    decoded.Append(text[index++]);
                }
                first = false;
                continue;
            }

            if (!IsIdentifierStart(c) && c != '-' &&
                !(first == false && char.IsAsciiDigit(c)))
                break;

            if (first)
            {
                startsWithHyphen = c == '-';
                if (char.IsAsciiDigit(c))
                    valid = false;
            }
            else if (startsWithHyphen && decoded.Length == 1 &&
                char.IsAsciiDigit(c))
            {
                valid = false;
            }

            decoded.Append(c);
            first = false;
            index++;
        }

        if (decoded.Length == 0 || decoded.ToString() == "-")
            valid = false;
        return decoded.ToString();
    }

    /// <summary>CSS1/CSS2 pseudo-element names — single-colon spelling
    /// routes to PartType.PseudoElement.</summary>
    private static bool IsPseudoElementName(string name)
    {
        string n = name.ToLowerInvariant();
        return n is "first-line" or "first-letter" or "before" or "after";
    }

    // ─────────────────────────────────────────────────────────────────────
    // Matching (right to left)
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>Whether the element fits everything, apart from dynamic
    /// states, in a compound that uses :<paramref name="state"/>. Errs
    /// towards true: combinators are ignored.</summary>
    internal bool StateCompoundFits(DomElement element, string state)
    {
        bool fits = true, usesState = false;
        for (int i = 0; i <= Parts.Count; i++)
        {
            var part = i < Parts.Count ? Parts[i] : null;
            if (part == null || part.Kind is PartType.Descendant or PartType.Child or
                    PartType.AdjacentSibling or PartType.GeneralSibling)
            {
                if (usesState && fits) return true;
                fits = true;
                usesState = false;
            }
            else if (part.Kind == PartType.PseudoClass &&
                     part.Value?.ToLowerInvariant() is "active" or "focus" or "hover")
                usesState |= part.Value.Equals(state, StringComparison.OrdinalIgnoreCase);
            else
                fits &= PartMatches(element, part);
        }
        return false;
    }

    public bool Matches(DomElement element)
    {
        if (element == null || Parts == null || Parts.Count == 0)
            return false;

        // Most selectors fail on the subject itself, so test it before
        // allocating the backtracking memo.
        int index = Parts.Count - 1;
        for (; index >= 0; index--)
        {
            var part = Parts[index];
            if (part.Kind is PartType.Descendant or PartType.Child or
                PartType.AdjacentSibling or PartType.GeneralSibling)
                break;
            if (!PartMatches(element, part))
                return false;
        }

        // No combinators: the subject was the whole selector.
        return index < 0 ||
            MatchRight(element, index, new Dictionary<(DomElement, int), bool>());
    }

    private bool MatchRight(
        DomElement element, int partIdx, Dictionary<(DomElement, int), bool> matched)
    {
        // Walked off the left edge — everything matched.
        if (partIdx < 0)
            return true;

        if (matched.TryGetValue((element, partIdx), out bool cached))
            return cached;

        var part = Parts[partIdx];
        bool result = part.Kind switch
        {
            PartType.Type or PartType.Class or PartType.Id or PartType.Attribute or
                PartType.PseudoClass or PartType.PseudoElement or PartType.Universal =>
                PartMatches(element, part) &&
                MatchRight(element, partIdx - 1, matched),
            PartType.Descendant => MatchAncestor(element.Parent as DomElement),
            PartType.Child => element.Parent is DomElement parent &&
                MatchRight(parent, partIdx - 1, matched),
            PartType.AdjacentSibling =>
                PreviousElementSibling(element) is { } previous &&
                MatchRight(previous, partIdx - 1, matched),
            PartType.GeneralSibling => MatchSibling(PreviousElementSibling(element)),
            _ => false
        };
        matched[(element, partIdx)] = result;
        return result;

        bool MatchAncestor(DomElement? ancestor)
        {
            while (ancestor != null)
            {
                if (MatchRight(ancestor, partIdx - 1, matched))
                    return true;
                ancestor = ancestor.Parent as DomElement;
            }
            return false;
        }

        bool MatchSibling(DomElement? sibling)
        {
            while (sibling != null)
            {
                if (MatchRight(sibling, partIdx - 1, matched))
                    return true;
                sibling = PreviousElementSibling(sibling);
            }
            return false;
        }
    }

    private static DomElement? PreviousElementSibling(DomElement element)
    {
        if (element.Parent == null) return null;
        DomElement? prev = null;
        foreach (var child in element.Parent.Children)
        {
            if (ReferenceEquals(child, element))
                return prev;
            if (child is DomElement de)
                prev = de;
        }
        return null;
    }

    private static bool PartMatches(DomElement element, SelectorPart part)
    {
        return part.Kind switch
        {
            PartType.Type =>
                part.Value == null ||
                element.TagName.Equals(part.Value, StringComparison.OrdinalIgnoreCase),
            PartType.Class =>
                part.Value != null &&
                HasClass(element.GetAttr("class"), part.Value),
            PartType.Id =>
                part.Value != null &&
                element.HasAttr("id") &&
                element.GetAttr("id")!.Equals(part.Value, StringComparison.Ordinal),
            PartType.Attribute =>
                MatchesAttribute(element, part.Value),
            PartType.PseudoClass =>
                MatchesPseudoClass(element, part.Value),
            PartType.PseudoElement =>
                true, // attached to the element's own box
            PartType.Universal => true,
            _ => false
        };
    }

    // Scans in place: this runs per element per rule, so no Split().
    internal static bool HasClass(string? classList, string? className)
    {
        if (string.IsNullOrEmpty(classList) || string.IsNullOrEmpty(className))
            return false;

        int start = 0;
        while (start < classList.Length)
        {
            while (start < classList.Length && char.IsWhiteSpace(classList[start]))
                start++;
            int end = start;
            while (end < classList.Length && !char.IsWhiteSpace(classList[end]))
                end++;
            if (end > start &&
                classList.AsSpan(start, end - start).SequenceEqual(className))
                return true;
            start = end;
        }
        return false;
    }

    private static bool IsIdentifierStart(char value) =>
        value == '_' || char.IsAsciiLetter(value) || value >= 0x80;

    private static bool MatchesAttribute(DomElement element, string? attrExpr)
    {
        if (string.IsNullOrEmpty(attrExpr))
            return false;

        // [attr]
        int eq = IndexOfTopLevelEquals(attrExpr);
        if (eq < 0)
            return element.HasAttr(UnescapeCss(attrExpr.Trim()));

        string attrName = UnescapeCss(attrExpr[..eq].Trim());
        string opAndValue = attrExpr[(eq + 1)..].TrimStart();

        char op = '=';
        if (attrName.EndsWith('~') || attrName.EndsWith('|') ||
            attrName.EndsWith('^') || attrName.EndsWith('$') || attrName.EndsWith('*'))
        {
            op = attrName[^1];
            attrName = attrName[..^1];
        }

        string attrValue;
        if (opAndValue.Length > 0 && opAndValue[0] is '"' or '\'')
        {
            char quote = opAndValue[0];
            int i = 1;
            bool escaped = false;
            for (; i < opAndValue.Length; i++)
            {
                char current = opAndValue[i];
                if (escaped)
                    escaped = false;
                else if (current == '\\')
                    escaped = true;
                else if (current == quote)
                    break;
            }
            attrValue = UnescapeCss(opAndValue[1..i]);
        }
        else
        {
            attrValue = UnescapeCss(opAndValue.Trim());
        }

        if (attrName.Length == 0)
            return false;
        if (!element.HasAttr(attrName))
            return false;

        string? elemValue = element.GetAttr(attrName);
        if (elemValue == null)
            return false;

        return op switch
        {
            '=' => elemValue.Equals(attrValue, StringComparison.Ordinal),
            '~' => attrValue.Length > 0 &&
                   elemValue.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                       .Contains(attrValue, StringComparer.Ordinal),
            '|' => elemValue.Equals(attrValue, StringComparison.Ordinal) ||
                    elemValue.StartsWith(attrValue + "-", StringComparison.Ordinal),
            '^' => attrValue.Length > 0 && elemValue.StartsWith(attrValue, StringComparison.Ordinal),
            '$' => attrValue.Length > 0 && elemValue.EndsWith(attrValue, StringComparison.Ordinal),
            '*' => attrValue.Length > 0 && elemValue.Contains(attrValue, StringComparison.Ordinal),
            _ => false
        };
    }

    private static string UnescapeCss(string value)
    {
        var result = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 >= value.Length)
            {
                result.Append(value[i]);
                continue;
            }

            int hexStart = i + 1;
            int hexEnd = hexStart;
            while (hexEnd < value.Length && hexEnd - hexStart < 6 &&
                Uri.IsHexDigit(value[hexEnd]))
                hexEnd++;
            if (hexEnd > hexStart)
            {
                if (int.TryParse(value[hexStart..hexEnd],
                    System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out int codePoint) && Rune.IsValid(codePoint))
                    result.Append(new Rune(codePoint).ToString());
                else
                    result.Append('\uFFFD');
                i = hexEnd - 1;
                if (i + 1 < value.Length && char.IsWhiteSpace(value[i + 1]))
                    i++;
            }
            else
            {
                result.Append(value[++i]);
            }
        }
        return result.ToString();
    }

    private static int IndexOfTopLevelEquals(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '=') return i;
            if (c is '"' or '\'')
            {
                char quote = c;
                i++;
                while (i < s.Length)
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        i += 2;
                        continue;
                    }
                    if (s[i] == quote)
                        break;
                    i++;
                }
            }
        }
        return -1;
    }

    private static bool MatchesPseudoClass(DomElement element, string? pseudoClass)
    {
        if (string.IsNullOrEmpty(pseudoClass))
            return false;

        string pc = pseudoClass.ToLowerInvariant();

        // :lang(xx) — CSS2: the element's language (its own lang attribute
        // or the nearest ancestor's) matches the argument as a case-
        // insensitive hyphen-separated prefix (:lang(en) matches "en"
        // and "en-US", not "enx").
        if (pc.StartsWith("lang(") && pc.EndsWith(")"))
        {
            string arg = pc[5..^1].Trim().Trim('\'', '"');
            return MatchesLang(element, arg);
        }

        switch (pc)
        {
            case "link":
                return element.TagName == "a" && element.HasAttr("href") &&
                       !IsVisited(element);
            case "visited":
                return element.TagName == "a" && element.HasAttr("href") &&
                       IsVisited(element);
            case "hover":
                return IsDynamicStateFor(element, element.OwnerDocument()?.HoveredElement);
            case "active":
                return IsDynamicStateFor(element, element.OwnerDocument()?.ActiveElement);
            case "focus":
                return IsDynamicStateFor(element, element.OwnerDocument()?.FocusedElement);
            case "first-child":
                // CSS2: the element is the first ELEMENT child of its parent
                // (text/comment siblings do not count).
                return element.Parent is DomElement &&
                       PreviousElementSibling(element) == null;
            default:
                return false;
        }
    }

    private static bool MatchesLang(DomElement element, string arg)
    {
        if (string.IsNullOrEmpty(arg))
            return false;

        for (DomNode? node = element; node != null; node = node.Parent)
        {
            if (node is DomElement e)
            {
                string? lang = e.GetAttr("lang") ?? e.GetAttr("xml:lang");
                if (!string.IsNullOrEmpty(lang))
                {
                    string value = lang.Trim();
                    return value.Equals(arg, StringComparison.OrdinalIgnoreCase) ||
                           (value.Length > arg.Length &&
                            value[arg.Length] == '-' &&
                            value.StartsWith(arg, StringComparison.OrdinalIgnoreCase));
                }
            }
        }
        return false;
    }

    private static bool IsDynamicStateFor(DomElement selectorElement, DomElement? stateElement)
    {
        if (stateElement == null) return false;
        if (ReferenceEquals(selectorElement, stateElement)) return true;

        // :hover/:active/:focus apply to an ancestor while a descendant is
        // the actual hit/focus target. Walk the target upward through the
        // DOM so a:hover still matches for nested spans/images.
        for (DomNode? node = stateElement.Parent; node != null; node = node.Parent)
        {
            if (ReferenceEquals(node, selectorElement)) return true;
        }
        return false;
    }

    internal static bool IsVisited(DomElement element)
    {
        if (element.TagName != "a" || !element.HasAttr("href"))
            return false;

        var doc = element.OwnerDocument();
        if (doc == null)
            return false;

        string href = element.GetAttr("href")!;
        if (string.IsNullOrEmpty(href))
            return false;

        // A link to this document, with or without a fragment, is already
        // visited even when its frame URL is not present in browser history.
        try
        {
            if (doc.BaseUrl != null)
            {
                ParsedUrl target = doc.BaseUrl.Scheme.Equals(
                    "file", StringComparison.OrdinalIgnoreCase)
                    ? ParsedUrl.Parse(FileUrls.Resolve(doc.BaseUrl, href))
                    : doc.BaseUrl.Resolve(href);
                if (IsSameDocument(target, doc.BaseUrl))
                    return true;

                string resolvedAbsolute = target.ToAbsolute();
                return doc.VisitedUrls.Contains(resolvedAbsolute) ||
                       doc.VisitedUrls.Contains(href);
            }

            return doc.VisitedUrls.Contains(href);
        }
        catch
        {
            return doc.VisitedUrls.Contains(href);
        }
    }

    private static bool IsSameDocument(ParsedUrl target, ParsedUrl document) =>
        target.Scheme.Equals(document.Scheme, StringComparison.OrdinalIgnoreCase) &&
        target.Host.Equals(document.Host, StringComparison.OrdinalIgnoreCase) &&
        target.Port == document.Port &&
        target.Path.Equals(document.Path, StringComparison.Ordinal) &&
        target.Query.Equals(document.Query, StringComparison.Ordinal);
}

public enum PartType
{
    Type, Class, Id, PseudoClass, PseudoElement, Universal,
    Descendant, Child, AdjacentSibling, GeneralSibling, Attribute
}

public record SelectorPart(PartType Kind, string? Value);