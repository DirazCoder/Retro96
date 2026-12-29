using System;
using System.Collections.Generic;
using Retro96.Drawing;
using System.Linq;
using System.Runtime.CompilerServices;
using Retro96.Engine.Dom;

namespace Retro96.Engine.Css;

/// <summary>
/// Walks the DOM tree and fills DomElement.Style on every element.
/// Implements the Netscape Navigator 3 UA defaults plus the 1996 HTML
/// presentational attributes (BODY/FONT/TD/HR/DIV colours, alignment,
/// BASEFONT tracking).
///
/// Cascade order (later wins):
///   1. UA defaults (in code)
///   2. Author stylesheet rules (source order)
///   3. Inline STYLE=
///   4. HTML presentational attributes (applied last — they are the
///      "closest to the content" in 1996 practice)
///
/// Presentational attributes are applied DURING the walk, before an
/// element's children inherit from it — a separate post-pass applied
/// them after every descendant had already copied its inherited values,
/// so <body text=red> and <font color=red> never coloured anything
/// inside them.
/// </summary>
public static class StyleResolver
{
    private sealed record HoverSelectorEntry(CssSelector Selector, bool RequiresLayout);
    private sealed record HoverRuleEntry(
        IReadOnlyList<HoverSelectorEntry> Selectors, long Revision,
        string MediaType, bool StylesDisabled, float ViewportWidth,
        IReadOnlyList<StateSelectorEntry> StateSelectors,
        bool LinkStateRequiresLayout);
    private sealed record StateSelectorEntry(
        CssSelector Selector, bool ReplacesFocusRing, bool RequiresLayout);
    private sealed record AuthorRuleEntry(
        AuthorRuleIndex Index, long Revision, string MediaType,
        bool StylesDisabled, float ViewportWidth);

    private static readonly ConditionalWeakTable<DomDocument, HoverRuleEntry> HoverRuleCache = new();
    private static readonly ConditionalWeakTable<DomDocument, AuthorRuleEntry> AuthorRuleCache = new();
    private static readonly object HoverRuleCacheLock = new();

    /// <summary>
    /// Returns whether the current hovered element or one of its ancestors
    /// matches an author :hover selector. A hover with no matching rule needs
    /// cursor/status updates, not a full document reflow.
    /// </summary>
    internal static bool HasMatchingHoverRule(DomDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        EnsureAuthorRuleCache(doc, out _);
        HoverRuleCache.TryGetValue(doc, out var entry);
        if (entry == null) return false;
        if (doc.HoveredElement == null) return false;

        foreach (var element in HoveredElementAndAncestors(doc.HoveredElement))
        {
            foreach (var entrySelector in entry.Selectors)
                if (entrySelector.Selector.Matches(element))
                    return true;
        }

        return false;
    }

    /// <summary>
    /// Returns whether the current hovered element matches a rule that can
    /// change layout. Paint-only hover changes can update styles and redraw
    /// without rebuilding the document's layout tree.
    /// </summary>
    internal static bool HasLayoutAffectingHoverRule(DomDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        EnsureAuthorRuleCache(doc, out _);
        HoverRuleCache.TryGetValue(doc, out var entry);
        if (entry == null) return false;
        if (doc.HoveredElement == null) return false;

        foreach (var element in HoveredElementAndAncestors(doc.HoveredElement))
        {
            foreach (var entrySelector in entry.Selectors)
                if (entrySelector.RequiresLayout &&
                    entrySelector.Selector.Matches(element))
                    return true;
        }

        return false;
    }

    /// <summary>Whether entering or leaving :active or :focus on this element
    /// can change a computed style.</summary>
    internal static bool StateCanRestyle(DomDocument doc, DomElement? element, string state)
    {
        EnsureAuthorRuleCache(doc, out _);
        if (element == null || !HoverRuleCache.TryGetValue(doc, out var entry)) return false;
        return HoveredElementAndAncestors(element).Any(node =>
            entry.StateSelectors.Any(rule => rule.Selector.StateCompoundFits(node, state)));
    }

    /// <summary>Whether a rule for that state on this element sets anything
    /// that can move boxes.</summary>
    internal static bool StateRequiresLayout(DomDocument doc, DomElement? element, string state)
    {
        EnsureAuthorRuleCache(doc, out _);
        if (element == null || !HoverRuleCache.TryGetValue(doc, out var entry)) return false;
        return HoveredElementAndAncestors(element).Any(node =>
            entry.StateSelectors.Any(rule =>
                rule.RequiresLayout && rule.Selector.StateCompoundFits(node, state)));
    }

    /// <summary>Whether a link turning visited can move boxes.</summary>
    internal static bool LinkStateRequiresLayout(DomDocument doc)
    {
        EnsureAuthorRuleCache(doc, out _);
        return HoverRuleCache.TryGetValue(doc, out var entry) && entry.LinkStateRequiresLayout;
    }

    /// <summary>Whether an author :focus rule draws its own outline or border
    /// on this element. Reads only the cached rules, so the UI thread can ask
    /// before the focus restyle has run.</summary>
    internal static bool FocusRuleReplacesRing(DomDocument doc, DomElement element) =>
        HoverRuleCache.TryGetValue(doc, out var entry) &&
        entry.StateSelectors.Any(rule =>
            rule.ReplacesFocusRing && rule.Selector.StateCompoundFits(element, "focus"));

    internal static bool HasAnyHoverRule(DomDocument doc)
    {
        EnsureAuthorRuleCache(doc, out _);
        return HoverRuleCache.TryGetValue(doc, out var entry) && entry.Selectors.Any();
    }

    private static IEnumerable<DomElement> HoveredElementAndAncestors(DomElement hovered)
    {
        for (DomNode? node = hovered; node is DomElement element; node = element.Parent)
            yield return element;
    }

    private static List<CssRule> ReadAuthorRules(
        DomDocument doc, float viewportWidth = 800f)
    {
        var rules = new List<CssRule>();
        var fontFaceRules = new List<CssFontFaceRule>();
        var pageRules = new List<CssPageRule>();
        if (doc.AuthorStylesDisabled)
        {
            doc.FontFaceRules = Array.Empty<CssFontFaceRule>();
            doc.PageRules = Array.Empty<CssPageRule>();
            return rules;
        }

        foreach (var element in doc.ElementDescendants())
        {
            if (element.TagName != "style") continue;
            if (!MediaAppliesTo(element.GetAttr("media"), doc.MediaType, viewportWidth)) continue;
            foreach (var text in element.Children.OfType<DomText>())
                if (!string.IsNullOrEmpty(text.Data))
                {
                    var parsed = CssParser.ParseStylesheet(
                        text.Data, doc.MediaType, viewportWidth);
                    rules.AddRange(parsed.Rules);
                    fontFaceRules.AddRange(parsed.FontFaceRules);
                    pageRules.AddRange(parsed.PageRules);
                }
        }

        doc.FontFaceRules = fontFaceRules;
        doc.PageRules = pageRules;
        return rules;
    }

    /// <summary>
    /// CSS2 media matching for &lt;style media=…&gt; attributes: applies when
    /// the list is absent/empty or contains "screen"/"all" (comma lists
    /// count, print-only sheets do not).  Mirrors the CssParser @media
    /// behaviour.
    /// </summary>
    internal static bool MediaAppliesTo(
        string? media, string mediaType, float viewportWidth = 800f)
    {
        if (string.IsNullOrWhiteSpace(media))
            return true;
        return CssParser.MediaQueryListApplies(media, mediaType, viewportWidth, 600f);
    }

    // In ".tip:hover .tip-box" the hovered element is .tip, not the subject,
    // so hover checks match the selector only up to each :hover compound.
    private static IEnumerable<CssSelector> HoveredPrefixes(CssSelector selector)
    {
        var parts = selector.Parts;
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i].Kind != PartType.PseudoClass ||
                !string.Equals(parts[i].Value, "hover", StringComparison.OrdinalIgnoreCase))
                continue;

            int end = i + 1;
            while (end < parts.Count && parts[end].Kind is not (PartType.Descendant or
                       PartType.Child or PartType.AdjacentSibling or PartType.GeneralSibling))
                end++;
            yield return new CssSelector(parts.Take(end).ToList());
        }
    }

    private static HoverRuleEntry CacheHoverRules(
        DomDocument doc, IEnumerable<CssRule> rules, float viewportWidth = 800f)
    {
        var selectors = rules
            .SelectMany(rule => rule.Selectors
                .SelectMany(HoveredPrefixes)
                .Select(selector => new HoverSelectorEntry(
                    selector, rule.Declarations.Any(declaration =>
                        !IsPaintOnlyHoverProperty(declaration.Property)))))
            .ToArray();
        var stateSelectors = rules.SelectMany(rule => rule.Selectors
                .Where(selector => selector.Parts.Any(part =>
                    part.Kind == PartType.PseudoClass &&
                    part.Value?.ToLowerInvariant() is "active" or "focus"))
                .Select(selector => new StateSelectorEntry(
                    selector, rule.Declarations.Any(declaration =>
                        declaration.Property.StartsWith("outline", StringComparison.OrdinalIgnoreCase) ||
                        declaration.Property.StartsWith("border", StringComparison.OrdinalIgnoreCase)),
                    rule.Declarations.Any(declaration =>
                        !IsPaintOnlyHoverProperty(declaration.Property)))))
            .ToArray();
        bool linkStateRequiresLayout = rules.Any(rule =>
            rule.Selectors.Any(selector => selector.Parts.Any(part =>
                part.Kind == PartType.PseudoClass &&
                part.Value?.ToLowerInvariant() is "link" or "visited")) &&
            rule.Declarations.Any(declaration => !IsPaintOnlyHoverProperty(declaration.Property)));
        var entry = new HoverRuleEntry(
            selectors, doc.StyleRulesRevision, doc.MediaType,
            doc.AuthorStylesDisabled, viewportWidth, stateSelectors, linkStateRequiresLayout);
        lock (HoverRuleCacheLock)
        {
            HoverRuleCache.Remove(doc);
            HoverRuleCache.Add(doc, entry);
            return entry;
        }
    }

    private static AuthorRuleEntry EnsureAuthorRuleCache(
        DomDocument doc, out bool refreshed, float? viewportWidth = null)
    {
        AuthorRuleCache.TryGetValue(doc, out var current);
        bool currentMatches =
            current != null &&
            current.Revision == doc.StyleRulesRevision &&
            current.MediaType.Equals(doc.MediaType, StringComparison.OrdinalIgnoreCase) &&
            current.StylesDisabled == doc.AuthorStylesDisabled &&
            (viewportWidth == null || current.ViewportWidth.Equals(viewportWidth.Value));
        if (currentMatches)
        {
            refreshed = false;
            return current!;
        }

        float effectiveViewportWidth =
            viewportWidth ?? current?.ViewportWidth ?? 800f;
        var rules = ReadAuthorRules(doc, effectiveViewportWidth);
        var index = new AuthorRuleIndex(rules);
        CacheHoverRules(doc, rules, effectiveViewportWidth);
        var entry = new AuthorRuleEntry(
            index, doc.StyleRulesRevision, doc.MediaType,
            doc.AuthorStylesDisabled, effectiveViewportWidth);

        lock (HoverRuleCacheLock)
        {
            AuthorRuleCache.Remove(doc);
            AuthorRuleCache.Add(doc, entry);
        }
        refreshed = true;
        return entry;
    }

    private static bool IsAuthorRuleCacheCurrent(
        DomDocument document, AuthorRuleEntry entry) =>
        entry.Revision == document.StyleRulesRevision &&
        entry.MediaType.Equals(document.MediaType, StringComparison.OrdinalIgnoreCase) &&
        entry.StylesDisabled == document.AuthorStylesDisabled;

    private static bool IsPaintOnlyHoverProperty(string property) =>
        property.Trim().ToLowerInvariant() is
            "color" or "background" or "background-color" or "background-image" or
            "background-repeat" or "background-position" or "background-attachment" or
            "text-decoration" or "text-shadow" or "cursor" or "outline" or
            "outline-color" or "outline-style" or "outline-width" or
            "border-color" or "border-top-color" or "border-right-color" or
            "border-bottom-color" or "border-left-color";

    // ── Document colour accessors (used by the Renderer) ─────────────────

    public static Color GetLinkColor(DomDocument doc) =>
        UsableColor(ParseHtmlColor(doc.BodyLinkColor), Color.FromArgb(0x00, 0x00, 0xEE));

    public static Color GetVLinkColor(DomDocument doc) =>
        UsableColor(ParseHtmlColor(doc.BodyVLinkColor), Color.FromArgb(0x55, 0x1A, 0x8B));

    public static Color GetALinkColor(DomDocument doc) =>
        UsableColor(ParseHtmlColor(doc.BodyALinkColor), Color.FromArgb(0xFF, 0x00, 0x00));

    private static Color UsableColor(Color? parsed, Color fallback) =>
        parsed is { } color && color != Color.Empty && color != Color.Transparent
            ? color : fallback;

    internal static Color? ParseHtmlColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string v = value.Trim();
        // HTML 3.x accepted bare 3/6-digit hexadecimal colours in
        // presentational attributes (e.g. LINK="CC3333", TEXT="FFFFFF").
        // CSS requires the '#', so keep this compatibility rule here instead
        // of weakening ComputedStyle.ParseColor for actual CSS.
        if (!v.StartsWith('#') &&
            ((v.Length == 3 || v.Length == 6) &&
             v.All(c => Uri.IsHexDigit(c))))
        {
            v = "#" + v;
        }

        try
        {
            return ComputedStyle.ParseColor(v, Color.Transparent);
        }
        catch
        {
            return null;
        }
    }

    // ── Entry point ──────────────────────────────────────────────────────

    /// <summary>
    /// Resolve styles for the whole document.  viewportWidth is what CSS
    /// percentages resolve against (the old code hardcoded 800 everywhere;
    /// the parameter defaults to that so existing callers compile — pass
    /// the real canvas width for accurate %).
    /// </summary>
    public static void Resolve(DomDocument doc, float viewportWidth = 800f)
    {
        if (doc == null)
            return;

        // One evaluation budget per resolve pass (CSS expression()).
        ComputedStyle.ExpressionsEvaluated = 0;

        // Author rules from every <style> element (including <link
        // rel=stylesheet> sheets that the loader injected as <style> nodes).
        // CSS2: a <style media=…> attribute limits the sheet to the listed
        // media types — non-screen sheets are skipped (the attribute was
        // previously ignored entirely, so print-only <style> blocks
        // applied on screen).
        var authorRules = ReadAuthorRules(doc, viewportWidth);

        CacheHoverRules(doc, authorRules, viewportWidth);
        var ruleIndex = new AuthorRuleIndex(authorRules);
        lock (HoverRuleCacheLock)
        {
            AuthorRuleCache.Remove(doc);
            AuthorRuleCache.Add(doc, new AuthorRuleEntry(
                ruleIndex, doc.StyleRulesRevision, doc.MediaType,
                doc.AuthorStylesDisabled, viewportWidth));
        }
        ResolveDocument(doc, ruleIndex, viewportWidth);
    }

    internal static void ResolveInteractionStyles(DomDocument doc, float viewportWidth = 800f)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var cached = EnsureAuthorRuleCache(doc, out bool refreshed, viewportWidth);
        if (!refreshed)
        {
            ResolveDocument(doc, cached.Index, viewportWidth);
            return;
        }

        ResolveDocument(doc, cached.Index, viewportWidth);
    }

    /// <summary>Restyles the given subtrees.  Returns false when the change
    /// can reach further and the whole document has to be resolved.</summary>
    internal static bool TryResolveSubtrees(
        DomDocument doc, IEnumerable<DomElement> roots, float viewportWidth)
    {
        foreach (var root in roots)
        {
            if (!TryResolveElement(root, doc, viewportWidth)) return false;
            // Generated content is only filled in by a document resolve.
            if (root.ElementDescendants().Prepend(root).Any(element =>
                    element.Style is { } style &&
                    (style.GeneratedBefore != null || style.GeneratedAfter != null)))
                return false;
        }
        return true;
    }

    /// <summary>The subtrees a hover change can restyle: those whose :hover
    /// state flipped, and later siblings a + or ~ rule can reach from them.</summary>
    internal static List<DomElement> HoverRestyleRoots(
        DomDocument doc, DomElement? previous, DomElement? current)
    {
        var roots = HoverChangeRoots(previous, current);
        foreach (var root in roots.ToArray())
        {
            if (root.Parent is DomElement parent && CanAffectSiblings(root, doc))
                roots.AddRange(parent.ElementChildren().SkipWhile(child => child != root).Skip(1));
        }
        // Moving between neighbours lists one of them twice.
        return roots.Distinct().ToList();
    }

    /// <summary>The subtrees an :active or :focus move can restyle. Both also
    /// match ancestors here, so each side starts at the outermost element a
    /// rule for that state fits, which is usually the control itself.</summary>
    internal static List<DomElement> StateRestyleRoots(
        DomDocument doc, DomElement? previous, DomElement? current, string state)
    {
        var roots = new List<DomElement>();
        EnsureAuthorRuleCache(doc, out _);
        if (!HoverRuleCache.TryGetValue(doc, out var entry)) return roots;

        foreach (var element in new[] { previous, current })
        {
            if (element == null) continue;
            var root = HoveredElementAndAncestors(element).LastOrDefault(node =>
                entry.StateSelectors.Any(rule => rule.Selector.StateCompoundFits(node, state)));
            if (root == null) continue;

            roots.Add(root);
            if (root.Parent is DomElement parent && CanAffectSiblings(root, doc))
                roots.AddRange(parent.ElementChildren().SkipWhile(child => child != root).Skip(1));
        }
        return roots.Distinct().ToList();
    }

    /// <summary>The roots of the subtrees whose :hover state differs between
    /// the two elements.</summary>
    internal static List<DomElement> HoverChangeRoots(DomElement? previous, DomElement? current)
    {
        var before = previous == null ? new List<DomElement>() : HoveredElementAndAncestors(previous).ToList();
        var after = current == null ? new List<DomElement>() : HoveredElementAndAncestors(current).ToList();

        // Shared ancestors stay hovered. The outermost element on each side
        // that isn't shared contains everything whose state flipped.
        var roots = new List<DomElement>();
        if (before.LastOrDefault(element => !after.Contains(element)) is { } left)
            roots.Add(left);
        if (after.LastOrDefault(element => !before.Contains(element)) is { } entered)
            roots.Add(entered);
        return roots;
    }

    /// <summary>True when restyling subtrees gives the same result as resolving
    /// the whole document, provided the caller also restyles the siblings
    /// <see cref="CanAffectSiblings"/> points at.</summary>
    internal static bool CanRestyleSubtrees(DomDocument doc, float viewportWidth) =>
        AuthorRuleCache.TryGetValue(doc, out var cached) &&
        IsAuthorRuleCacheCurrent(doc, cached) &&
        cached.ViewportWidth.Equals(viewportWidth) &&
        doc.TextSizeScale == 1f;

    /// <summary>Whether changing this element can restyle a later sibling.</summary>
    internal static bool CanAffectSiblings(DomElement element, DomDocument document) =>
        AuthorRuleCache.TryGetValue(document, out var cached) &&
        cached.Index.CanAffectSiblings(element);

    private static void ResolveDocument(
        DomDocument doc, AuthorRuleIndex ruleIndex, float viewportWidth)
    {
        doc.BaseFontSize = 3;
        int activeBaseFontSize = 3;
        ResolveNode(doc, null, ruleIndex, doc, viewportWidth, ref activeBaseFontSize);
        int quoteDepth = 0;
        ResolveGeneratedContent(
            doc, new Dictionary<string, List<int>>(StringComparer.Ordinal), ref quoteDepth);

        float textSizeScale = float.IsFinite(doc.TextSizeScale)
            ? Math.Clamp(doc.TextSizeScale, 0.5f, 3f)
            : 1f;
        if (textSizeScale != 1f)
        {
            foreach (var element in doc.ElementDescendants())
                if (element.Style != null)
                    element.Style.FontSize *= textSizeScale;
        }
    }

    internal static bool TryResolveElement(
        DomElement element, DomDocument document, float viewportWidth)
    {
        if (!AuthorRuleCache.TryGetValue(document, out var cached))
            return false;
        if (!IsAuthorRuleCacheCurrent(document, cached) ||
            !cached.ViewportWidth.Equals(viewportWidth))
        {
            cached = EnsureAuthorRuleCache(document, out _, viewportWidth);
            ResolveDocument(document, cached.Index, viewportWidth);
            return true;
        }

        var parentStyle = (element.Parent as DomElement)?.Style;
        int activeBaseFontSize = GetActiveBaseFontSizeBefore(element, document);
        int documentBaseFontSize = document.BaseFontSize;
        try
        {
            document.BaseFontSize = activeBaseFontSize;
            ResolveNode(element, parentStyle, cached.Index, document,
                viewportWidth, ref activeBaseFontSize);
        }
        finally
        {
            document.BaseFontSize = documentBaseFontSize;
        }
        return true;
    }

    internal static bool HasMatchingImportantRule(
        DomElement element, DomDocument document, string property)
    {
        var cached = EnsureAuthorRuleCache(document, out _);
        if (!cached.Index.HasImportantDeclaration(property))
            return false;

        foreach (var rule in cached.Index.ForElement(element))
        {
            foreach (var selector in rule.Selectors)
            {
                if (selector.PseudoElementName != null || !selector.Matches(element))
                    continue;
                if (rule.Declarations.Any(declaration =>
                        declaration.Important &&
                        declaration.Property.Equals(property, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
        }
        return false;
    }

    internal static bool HasStyleAttributeSelector(
        DomElement element, DomDocument document)
    {
        var cached = EnsureAuthorRuleCache(document, out _);

        return cached.Index.ForTag(element.TagName)
            .SelectMany(rule => rule.Selectors)
            .SelectMany(selector => selector.Parts)
            .Any(part => part.Kind == PartType.Attribute &&
                part.Value?.StartsWith("style", StringComparison.OrdinalIgnoreCase) == true);
    }

    internal static bool HasSiblingDependentSelector(
        DomElement element, DomDocument document, string newClass)
    {
        var cached = EnsureAuthorRuleCache(document, out _);
        return cached.Index.HasSiblingDependentSelector(element, newClass);
    }

    private static readonly QuotePair[] DefaultQuotes =
    [
        new("\u201c", "\u201d"),
        new("\u2018", "\u2019")
    ];

    private static List<string> ResolveGeneratedContent(
        DomNode node, Dictionary<string, List<int>> counters, ref int quoteDepth)
    {
        if (node is DomElement element)
        {
            var style = element.Style;
            var elementScopes = new List<string>();
            ApplyCounterActions(counters, style?.CounterReset, reset: true, elementScopes);
            ApplyCounterActions(
                counters, style?.CounterIncrement, reset: false, elementScopes);

            var childScopes = ResolvePseudoContent(
                element, style?.GeneratedBefore, counters, ref quoteDepth);
            childScopes = ResolveGeneratedChildren(
                element.Children, counters, ref quoteDepth, childScopes);

            var afterScopes = ResolvePseudoContent(
                element, style?.GeneratedAfter, counters, ref quoteDepth);
            PopCounterScopes(counters, afterScopes);
            PopCounterScopes(counters, childScopes);
            return elementScopes;
        }

        var rootScopes = ResolveGeneratedChildren(
            node.Children, counters, ref quoteDepth);
        PopCounterScopes(counters, rootScopes);
        return new List<string>();
    }

    private static List<string> ResolveGeneratedChildren(
        IEnumerable<DomNode> children, Dictionary<string, List<int>> counters,
        ref int quoteDepth, List<string>? activeScopes = null)
    {
        var scopes = activeScopes ?? new List<string>();
        foreach (var child in children)
        {
            if (child is DomElement element && element.Style?.CounterReset is { } resets)
            {
                foreach (var action in resets)
                    PopSiblingCounterScopes(counters, scopes, action.Name);
            }

            scopes.AddRange(ResolveGeneratedContent(child, counters, ref quoteDepth));
        }
        return scopes;
    }

    private static void PopSiblingCounterScopes(
        Dictionary<string, List<int>> counters, List<string> siblingScopes, string name)
    {
        for (int i = siblingScopes.Count - 1; i >= 0; i--)
        {
            if (!siblingScopes[i].Equals(name, StringComparison.Ordinal))
                continue;
            PopCounterScope(counters, name);
            siblingScopes.RemoveAt(i);
        }
    }

    private static List<string> ResolvePseudoContent(DomElement element, ComputedStyle? pseudo,
        Dictionary<string, List<int>> counters, ref int quoteDepth)
    {
        if (pseudo?.Content == null)
            return new List<string>();

        var resetScopes = new List<string>();
        ApplyCounterActions(counters, pseudo.CounterReset, reset: true, resetScopes);
        ApplyCounterActions(
            counters, pseudo.CounterIncrement, reset: false, resetScopes);

        var text = new System.Text.StringBuilder();
        IReadOnlyList<QuotePair> quotePairs =
            (pseudo.Quotes ?? element.Style?.Quotes) is { Count: > 0 } authoredQuotes
            ? authoredQuotes
            : DefaultQuotes;

        foreach (var token in pseudo.Content)
        {
            switch (token.Type)
            {
                case "string":
                    text.Append(token.Text);
                    break;
                case "attr":
                    text.Append(element.GetAttr(token.Text) ?? string.Empty);
                    break;
                case "counter":
                    {
                        var pieces = token.Text.Split(',', 2);
                        string name = pieces[0].Trim();
                        int value = CurrentCounter(counters, name);
                        string format = pieces.Length > 1 ? pieces[1].Trim() : "decimal";
                        text.Append(FormatCounter(value, format));
                        break;
                    }
                case "counters":
                    {
                        var pieces = token.Text.Split(',', 2);
                        string name = pieces[0].Trim();
                        string separator = pieces.Length > 1
                            ? pieces[1].Trim().Trim('\'', '"')
                            : string.Empty;
                        if (counters.TryGetValue(name, out var values))
                            text.Append(string.Join(separator,
                                values.Select(value => FormatCounter(value, "decimal"))));
                        break;
                    }
                case "open-quote":
                    text.Append(quotePairs[Math.Min(quoteDepth, quotePairs.Count - 1)].Open);
                    quoteDepth++;
                    break;
                case "close-quote":
                    quoteDepth = Math.Max(0, quoteDepth - 1);
                    text.Append(quotePairs[Math.Min(quoteDepth, quotePairs.Count - 1)].Close);
                    break;
                case "no-open-quote":
                    quoteDepth++;
                    break;
                case "no-close-quote":
                    quoteDepth = Math.Max(0, quoteDepth - 1);
                    break;
            }
        }

        pseudo.ResolvedGeneratedContentText = text.ToString();
        return resetScopes;
    }

    private static void ApplyCounterActions(
        Dictionary<string, List<int>> counters, List<CounterAction>? actions,
        bool reset, List<string>? resetScopes = null)
    {
        if (actions == null) return;
        foreach (var action in actions)
        {
            if (reset)
            {
                if (!counters.TryGetValue(action.Name, out var values))
                    counters[action.Name] = values = new List<int>();
                values.Add(action.Value);
                resetScopes?.Add(action.Name);
            }
            else
            {
                if (!counters.TryGetValue(action.Name, out var values) || values.Count == 0)
                {
                    counters[action.Name] = values = new List<int> { 0 };
                    resetScopes?.Add(action.Name);
                }
                values[^1] += action.Value;
            }
        }
    }

    private static int CurrentCounter(Dictionary<string, List<int>> counters, string name) =>
        counters.TryGetValue(name, out var values) && values.Count > 0 ? values[^1] : 0;

    private static void PopCounterScopes(
        Dictionary<string, List<int>> counters, List<string> resetScopes)
    {
        for (int i = resetScopes.Count - 1; i >= 0; i--)
            PopCounterScope(counters, resetScopes[i]);
    }

    private static void PopCounterScope(
        Dictionary<string, List<int>> counters, string name)
    {
        if (!counters.TryGetValue(name, out var values) || values.Count == 0)
            return;
        values.RemoveAt(values.Count - 1);
        if (values.Count == 0)
            counters.Remove(name);
    }

    private static string FormatCounter(int value, string format) =>
        format.ToLowerInvariant() switch
        {
            "upper-roman" => FormatRomanCounter(value, lowercase: false),
            "lower-roman" => FormatRomanCounter(value, lowercase: true),
            "lower-greek" => FormatGreekCounter(value),
            _ => value.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };

    private static string FormatGreekCounter(int value)
    {
        string[] letters =
            ["α", "β", "γ", "δ", "ε", "ζ", "η", "θ", "ι", "κ", "λ", "μ",
             "ν", "ξ", "ο", "π", "ρ", "σ", "τ", "υ", "φ", "χ", "ψ", "ω"];
        if (value <= 0)
            return value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var result = new System.Text.StringBuilder();
        while (value > 0)
        {
            value--;
            result.Insert(0, letters[value % letters.Length]);
            value /= letters.Length;
        }
        return result.ToString();
    }

    private static string FormatRomanCounter(int value, bool lowercase)
    {
        if (value is < 1 or > 3999)
            return value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        ReadOnlySpan<(int Value, string Numeral)> numerals =
        [
            (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"),
            (100, "C"), (90, "XC"), (50, "L"), (40, "XL"),
            (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")
        ];
        var result = new System.Text.StringBuilder();
        foreach (var (amount, numeral) in numerals)
            while (value >= amount)
            {
                result.Append(numeral);
                value -= amount;
            }
        string text = result.ToString();
        return lowercase ? text.ToLowerInvariant() : text;
    }

    private sealed class AuthorRuleIndex
    {
        private readonly (CssRule Rule, HashSet<string>? Tags)[] _rules;
        // Filled on demand: scripts create tags the page didn't have at load.
        private readonly Dictionary<string, CssRule[]> _rulesByTag = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _importantProperties;
        private readonly CssSelector[] _siblingSelectors;
        // Rule positions, bucketed by what each selector's subject requires.
        private readonly Dictionary<string, List<int>> _rulesById = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<int>> _rulesByClass = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<int>> _otherRulesByTag = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<int> _universalRules = new();

        public AuthorRuleIndex(IReadOnlyList<CssRule> rules)
        {
            _siblingSelectors = rules
                .SelectMany(rule => rule.Selectors)
                .Where(selector => selector.Parts.Any(part =>
                    part.Kind is PartType.AdjacentSibling or PartType.GeneralSibling))
                .ToArray();

            _importantProperties = rules
                .SelectMany(rule => rule.Declarations)
                .Where(declaration => declaration.Important)
                .Select(declaration => declaration.Property)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            _rules = rules.Select(rule => (rule, SubjectTags(rule))).ToArray();

            for (int i = 0; i < _rules.Length; i++)
                foreach (var selector in _rules[i].Rule.Selectors)
                    Bucket(selector, i);
        }

        // One bucket per selector, the most selective first: id, class, tag.
        private void Bucket(CssSelector selector, int rule)
        {
            string? id = null, className = null, tag = null;
            for (int i = selector.Parts.Count - 1; i >= 0; i--)
            {
                var part = selector.Parts[i];
                if (part.Kind is PartType.Descendant or PartType.Child or
                    PartType.AdjacentSibling or PartType.GeneralSibling)
                    break;
                if (part.Kind == PartType.Id) id ??= part.Value;
                else if (part.Kind == PartType.Class) className ??= part.Value;
                else if (part.Kind == PartType.Type) tag ??= part.Value;
            }

            if (!string.IsNullOrEmpty(id)) Add(_rulesById, id);
            else if (!string.IsNullOrEmpty(className)) Add(_rulesByClass, className);
            else if (!string.IsNullOrEmpty(tag)) Add(_otherRulesByTag, tag);
            else _universalRules.Add(rule);

            void Add(Dictionary<string, List<int>> buckets, string key)
            {
                if (!buckets.TryGetValue(key, out var list))
                    buckets[key] = list = new();
                list.Add(rule);
            }
        }

        // Every rule that could match this element, in source order. Reads the
        // element's live id and class, so script changes need no invalidation.
        public IEnumerable<CssRule> ForElement(DomElement element)
        {
            var positions = new List<int>(_universalRules);
            if (_otherRulesByTag.TryGetValue(element.TagName, out var byTag))
                positions.AddRange(byTag);
            if (element.GetAttr("id") is { } id && _rulesById.TryGetValue(id, out var byId))
                positions.AddRange(byId);
            if (_rulesByClass.Count > 0 && element.GetAttr("class") is { } classes)
            {
                foreach (var name in classes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (_rulesByClass.TryGetValue(name, out var byClass))
                        positions.AddRange(byClass);
                }
            }

            positions.Sort();
            int previous = -1;
            foreach (int position in positions)
            {
                // A selector list or a repeated class can queue a rule twice.
                if (position == previous) continue;
                previous = position;
                yield return _rules[position].Rule;
            }
        }

        // null means the rule can match any tag.
        private static HashSet<string>? SubjectTags(CssRule rule)
        {
            var subjectTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var selector in rule.Selectors)
            {
                bool hasSubjectType = false;
                for (int i = selector.Parts.Count - 1; i >= 0; i--)
                {
                    var part = selector.Parts[i];
                    if (part.Kind is PartType.Descendant or PartType.Child or
                        PartType.AdjacentSibling or PartType.GeneralSibling)
                        break;

                    if (part.Kind == PartType.Type && !string.IsNullOrEmpty(part.Value))
                    {
                        subjectTags.Add(part.Value);
                        hasSubjectType = true;
                    }
                }

                if (!hasSubjectType)
                    return null;
            }
            return subjectTags;
        }

        // Only the tag is compared: the class or attribute that used to match
        // may be the very thing that was just removed.
        public bool CanAffectSiblings(DomElement element)
        {
            foreach (var selector in _siblingSelectors)
            {
                for (int i = 1; i < selector.Parts.Count; i++)
                {
                    if (selector.Parts[i].Kind is not
                        (PartType.AdjacentSibling or PartType.GeneralSibling))
                        continue;

                    bool tagMatches = true;
                    for (int j = i - 1; j >= 0 && selector.Parts[j].Kind is not
                             (PartType.Descendant or PartType.Child or
                              PartType.AdjacentSibling or PartType.GeneralSibling); j--)
                    {
                        if (selector.Parts[j].Kind == PartType.Type &&
                            !string.Equals(selector.Parts[j].Value, element.TagName,
                                StringComparison.OrdinalIgnoreCase))
                            tagMatches = false;
                    }
                    if (tagMatches) return true;
                }
            }
            return false;
        }

        public bool HasSiblingDependentSelector(DomElement element, string newClass)
        {
            string? currentClass = element.GetAttr("class");
            foreach (var selector in _siblingSelectors)
            {
                for (int i = 1; i < selector.Parts.Count; i++)
                {
                    if (selector.Parts[i].Kind is not
                        (PartType.AdjacentSibling or PartType.GeneralSibling))
                        continue;

                    int start = i - 1;
                    while (start > 0 &&
                        selector.Parts[start - 1].Kind is not
                            (PartType.Descendant or PartType.Child or
                             PartType.AdjacentSibling or PartType.GeneralSibling))
                        start--;

                    bool tagMatches = true;
                    for (int j = start; j < i; j++)
                    {
                        var part = selector.Parts[j];
                        if (part.Kind == PartType.Type &&
                            !string.Equals(part.Value, element.TagName,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            tagMatches = false;
                            break;
                        }
                    }
                    if (!tagMatches)
                        continue;

                    for (int j = start; j < i; j++)
                    {
                        var part = selector.Parts[j];
                        if (part.Kind == PartType.Class &&
                            (CssSelector.HasClass(currentClass, part.Value) ||
                             CssSelector.HasClass(newClass, part.Value)))
                            return true;
                    }
                }
            }
            return false;
        }

        public IReadOnlyList<CssRule> ForTag(string tag)
        {
            if (!_rulesByTag.TryGetValue(tag, out var rules))
                _rulesByTag[tag] = rules = _rules
                    .Where(entry => entry.Tags?.Contains(tag) != false)
                    .Select(entry => entry.Rule)
                    .ToArray();
            return rules;
        }

        public bool HasImportantDeclaration(string property) =>
            _importantProperties.Contains(property);
    }

    private static void ResolveNode(DomNode node, ComputedStyle? parentStyle,
                                    AuthorRuleIndex authorRules, DomDocument doc,
                                    float viewportWidth, ref int activeBaseFontSize)
    {
        if (node is DomElement elem)
        {
            var style = parentStyle != null
                ? ComputedStyle.Inherit(parentStyle, Array.Empty<CssDeclaration>())
                : new ComputedStyle();

            var parentFs = parentStyle?.FontSize ?? 16f;

            // 1. UA defaults in code (baseline).
            ApplyUaDefaults(elem, style, parentFs, doc);

            // 2. Author CSS rules — the CSS1 cascade.  Declarations are
            //    collected across ALL matching rules and applied in
            //    (specificity, source order) so a class rule beats an
            //    element rule regardless of sheet order, and a later rule
            //    only wins at equal specificity.  !important declarations
            //    apply in a second tier AFTER inline STYLE= — a casual
            //    later rule (or inline style) can never stomp an important
            //    one, which the old apply-in-source-order loop allowed.
            List<(CssDeclaration Decl, (int b, int c, int d) Spec, int Order)>? importantDecls = null;
            List<(CssDeclaration Decl, (int b, int c, int d) Spec, int Order)>? normalDecls = null;
            Dictionary<string, List<(CssDeclaration Decl, (int b, int c, int d) Spec, int Order)>>? pseudoNormalDecls = null;
            Dictionary<string, List<(CssDeclaration Decl, (int b, int c, int d) Spec, int Order)>>? pseudoImportantDecls = null;
            int order = 0;
            foreach (var rule in authorRules.ForElement(elem))
            {
                List<CssSelector>? matched = null;
                foreach (var selector in rule.Selectors)
                {
                    if (selector.Matches(elem))
                        (matched ??= new()).Add(selector);
                }
                if (matched == null)
                    continue;

                var matchingSelectors = matched
                    .GroupBy(selector => selector.PseudoElementName ?? "",
                        StringComparer.OrdinalIgnoreCase);
                foreach (var selectorGroup in matchingSelectors)
                {
                    var selectors = selectorGroup.ToArray();
                    if (selectors.Length == 0)
                        continue;
                    string? pseudo = selectors[0].PseudoElementName;
                    var specificity = selectors.Max(selector => selector.Specificity);
                    foreach (var decl in rule.Declarations)
                    {
                        if (pseudo != null)
                        {
                            var target = decl.Important
                                ? pseudoImportantDecls ??= new(StringComparer.OrdinalIgnoreCase)
                                : pseudoNormalDecls ??= new(StringComparer.OrdinalIgnoreCase);
                            if (!target.TryGetValue(pseudo, out var list))
                                target[pseudo] = list = new();
                            list.Add((decl, specificity, order));
                        }
                        else if (decl.Important)
                            (importantDecls ??= new()).Add((decl, specificity, order));
                        else
                            (normalDecls ??= new()).Add((decl, specificity, order));
                        order++;
                    }
                }
            }
            // 3. Inline STYLE= — outranks non-important author rules.
            var inlineStyle = doc.AuthorStylesDisabled ? null : elem.GetAttr("style");
            var inlineDecls = string.IsNullOrEmpty(inlineStyle)
                ? new List<CssDeclaration>()
                : CssParser.ParseInlineStyle(inlineStyle);
            foreach (var decl in inlineDecls)
            {
                if (decl.Important)
                    (importantDecls ??= new()).Add((decl, (1_000_000, 0, 0), int.MaxValue));
            }

            var normalDeclarations = normalDecls?
                .OrderBy(x => x.Spec).ThenBy(x => x.Order)
                .Select(x => x.Decl) ?? Enumerable.Empty<CssDeclaration>();
            var inlineNormalDeclarations = inlineDecls.Where(declaration => !declaration.Important);
            var importantDeclarations = importantDecls?
                .OrderBy(x => x.Spec).ThenBy(x => x.Order)
                .Select(x => x.Decl) ?? Enumerable.Empty<CssDeclaration>();

            foreach (var declaration in normalDeclarations
                .Where(IsFontDependentDeclaration)
                .Concat(inlineNormalDeclarations.Where(IsFontDependentDeclaration))
                .Concat(importantDeclarations.Where(IsFontDependentDeclaration)))
                style.Apply(declaration, parentFs, viewportWidth,
                    parentStyle?.FontWeight ?? FontWeightValue.Normal, parentStyle);

            foreach (var declaration in normalDeclarations
                .Where(declaration => !IsFontDependentDeclaration(declaration))
                .Concat(inlineNormalDeclarations.Where(declaration =>
                    !IsFontDependentDeclaration(declaration)))
                .Concat(importantDeclarations.Where(declaration =>
                    !IsFontDependentDeclaration(declaration)))
                )
            {
                style.Apply(declaration, parentFs, viewportWidth,
                    parentStyle?.FontWeight ?? FontWeightValue.Normal, parentStyle);
            }

            if (activeBaseFontSize != 3 && !style.OwnFontSize &&
                elem.TagName is not ("h1" or "h2" or "h3" or "h4" or "h5" or "h6" or
                                     "pre" or "listing" or "xmp" or "plaintext"))
            {
                style.FontSize = ComputedStyle.FontScaleToPx(activeBaseFontSize);
            }

            elem.Style = style;

            // 4. HTML presentational attributes — BEFORE recursing, so the
            // attributes that INHERIT (BODY text=, FONT color/face/size=)
            // are on the style children copy from.  Document order also
            // keeps BASEFONT ahead of the <font size=+n> elements that
            // read it.
            ApplyHtmlAttributes(elem, style, doc);
            ApplyTableRules(elem, style);
            ResolveCurrentColorBorders(style);

            if (style.BorderTopStyle is BorderStyleValue.None or BorderStyleValue.Hidden)
                style.BorderTopWidth = 0f;
            if (style.BorderRightStyle is BorderStyleValue.None or BorderStyleValue.Hidden)
                style.BorderRightWidth = 0f;
            if (style.BorderBottomStyle is BorderStyleValue.None or BorderStyleValue.Hidden)
                style.BorderBottomWidth = 0f;
            if (style.BorderLeftStyle is BorderStyleValue.None or BorderStyleValue.Hidden)
                style.BorderLeftWidth = 0f;

            if (elem.TagName == "basefont")
                activeBaseFontSize = doc.BaseFontSize;

            style.ResolvePendingLineHeight();

            ApplyPseudoStyle(style, pseudoNormalDecls, pseudoImportantDecls,
                "first-line", viewportWidth, s => style.FirstLineStyle = s);
            ApplyPseudoStyle(style, pseudoNormalDecls, pseudoImportantDecls,
                "first-letter", viewportWidth, s => style.FirstLetterStyle = s);
            // CSS2 generated content — :before/:after declarations land in
            // the GeneratedBefore/GeneratedAfter slots (same clone-apply
            // shape as FirstLineStyle; the renderer lays the content out).
            ApplyPseudoStyle(style, pseudoNormalDecls, pseudoImportantDecls,
                "before", viewportWidth, s => style.GeneratedBefore = s);
            ApplyPseudoStyle(style, pseudoNormalDecls, pseudoImportantDecls,
                "after", viewportWidth, s => style.GeneratedAfter = s);

            int sizeAtStart = activeBaseFontSize;
            foreach (var child in elem.Children)
            {
                ResolveNode(child, style, authorRules, doc, viewportWidth, ref activeBaseFontSize);
                if (child is not DomText text) continue;

                // Elements after the tag get the new size on their own style;
                // loose text shares this element's style, so it needs a copy.
                text.BaseFontStyle = null;
                if (activeBaseFontSize != sizeAtStart &&
                    elem.TagName is not ("h1" or "h2" or "h3" or "h4" or "h5" or "h6" or
                                         "pre" or "listing" or "xmp" or "plaintext"))
                {
                    var sized = style.Clone();
                    sized.FontSize = ComputedStyle.FontScaleToPx(activeBaseFontSize);
                    text.BaseFontStyle = sized;
                }
            }
        }
        else
        {
            // Document / comment / doctype nodes — walk children.
            foreach (var child in node.Children)
                ResolveNode(child, parentStyle, authorRules, doc, viewportWidth, ref activeBaseFontSize);
        }
    }

    private static bool IsFontDependentDeclaration(CssDeclaration declaration) =>
        declaration.Property.Trim().ToLowerInvariant() is
            "font" or "font-family" or "font-size" or "font-weight" or
            "font-style" or "font-variant" or "font-size-adjust" or
            "font-stretch" or "line-height";

    // IE BORDERCOLOR: the element's own value, else the row's or table's.
    // Stops at the nearest table so nested tables don't inherit it.
    private static void ApplyBorderColorAttr(DomElement elem, ComputedStyle style)
    {
        for (DomElement? e = elem; e != null; e = e.Parent as DomElement)
        {
            if (ParseHtmlColor(e.GetAttr("bordercolor")) is { } c)
            {
                style.BorderTopColor = style.BorderRightColor =
                    style.BorderBottomColor = style.BorderLeftColor = c;
                return;
            }
            if (e.TagName == "table") return;
        }
    }

    internal static bool HasTableRules(DomElement table) =>
        table.GetAttr("rules")?.Trim().ToLowerInvariant()
            is "none" or "groups" or "rows" or "cols" or "all";

    // TABLE RULES draws flat 1px lines the way current browsers do, with the
    // outer edge left to FRAME and BORDER. Author borders take precedence.
    // rules=groups only gets its row-group lines.
    private static void ApplyTableRules(DomElement elem, ComputedStyle style)
    {
        if (elem.TagName is not ("table" or "td" or "th")) return;

        DomElement? table = elem;
        while (table != null && table.TagName != "table")
            table = table.Parent as DomElement;
        if (table == null || !HasTableRules(table)) return;

        bool top, right, bottom, left;
        float width = 1f;
        if (elem.TagName == "table")
        {
            string? frame = table.GetAttr("frame")?.Trim().ToLowerInvariant();
            float border = 0f;
            if (table.GetAttr("border") is { } raw &&
                !float.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out border))
                border = 1f;

            if (frame is "void" or "above" or "below" or "hsides" or "lhs" or "rhs"
                    or "vsides" or "box" or "border")
            {
                top = frame is "above" or "hsides" or "box" or "border";
                right = frame is "rhs" or "vsides" or "box" or "border";
                bottom = frame is "below" or "hsides" or "box" or "border";
                left = frame is "lhs" or "vsides" or "box" or "border";
            }
            else
            {
                top = right = bottom = left = border > 0f;
                width = border;
            }
        }
        else
        {
            string rules = table.GetAttr("rules")!.Trim().ToLowerInvariant();
            top = bottom = rules is "all" or "rows";
            left = right = rules is "all" or "cols";

            // Only the lines between row groups; COLGROUP edges aren't drawn.
            if (rules == "groups" && elem.Parent is DomElement { TagName: "tr" } row &&
                row.Parent is DomElement { TagName: "thead" or "tbody" or "tfoot" } group)
            {
                bottom = ReferenceEquals(
                    group.Children.OfType<DomElement>().LastOrDefault(c => c.TagName == "tr"), row);
            }
        }

        bool flatColor = true;
        for (DomElement? e = elem; e != null && flatColor; e = e.Parent as DomElement)
        {
            flatColor = ParseHtmlColor(e.GetAttr("bordercolor")) == null;
            if (e == table) break;
        }

        if (!style.OwnBorderTopStyle)
        {
            style.BorderTopStyle = top ? BorderStyleValue.Solid : BorderStyleValue.None;
            style.OwnBorderTopStyle = true;
            if (!style.OwnBorderTopWidth) { style.BorderTopWidth = width; style.OwnBorderTopWidth = true; }
            if (flatColor) style.BorderTopColor = Color.Black;
        }
        if (!style.OwnBorderRightStyle)
        {
            style.BorderRightStyle = right ? BorderStyleValue.Solid : BorderStyleValue.None;
            style.OwnBorderRightStyle = true;
            if (!style.OwnBorderRightWidth) { style.BorderRightWidth = width; style.OwnBorderRightWidth = true; }
            if (flatColor) style.BorderRightColor = Color.Black;
        }
        if (!style.OwnBorderBottomStyle)
        {
            style.BorderBottomStyle = bottom ? BorderStyleValue.Solid : BorderStyleValue.None;
            style.OwnBorderBottomStyle = true;
            if (!style.OwnBorderBottomWidth) { style.BorderBottomWidth = width; style.OwnBorderBottomWidth = true; }
            if (flatColor) style.BorderBottomColor = Color.Black;
        }
        if (!style.OwnBorderLeftStyle)
        {
            style.BorderLeftStyle = left ? BorderStyleValue.Solid : BorderStyleValue.None;
            style.OwnBorderLeftStyle = true;
            if (!style.OwnBorderLeftWidth) { style.BorderLeftWidth = width; style.OwnBorderLeftWidth = true; }
            if (flatColor) style.BorderLeftColor = Color.Black;
        }
    }

    private static void ResolveCurrentColorBorders(ComputedStyle style)
    {
        if (style.BorderTopColor == Color.Empty) style.BorderTopColor = style.Color;
        if (style.BorderRightColor == Color.Empty) style.BorderRightColor = style.Color;
        if (style.BorderBottomColor == Color.Empty) style.BorderBottomColor = style.Color;
        if (style.BorderLeftColor == Color.Empty) style.BorderLeftColor = style.Color;
    }

    private static int GetActiveBaseFontSizeBefore(
        DomElement element, DomDocument document)
    {
        int activeBaseFontSize = 3;
        if (!document.HasBaseFontElement)
            return activeBaseFontSize;
        foreach (var candidate in document.ElementDescendants())
        {
            if (ReferenceEquals(candidate, element))
                break;
            if (candidate.TagName == "basefont" &&
                candidate.GetAttr("size") is { Length: > 0 } size)
            {
                activeBaseFontSize = Math.Clamp(
                    ParseHtmlFontSize(size, 3, activeBaseFontSize), 1, 7);
            }
        }
        return activeBaseFontSize;
    }

    private static void ApplyPseudoStyle(
        ComputedStyle baseStyle,
        Dictionary<string, List<(CssDeclaration Decl, (int b, int c, int d) Spec, int Order)>>? normal,
        Dictionary<string, List<(CssDeclaration Decl, (int b, int c, int d) Spec, int Order)>>? important,
        string name, float viewportWidth,
        Action<ComputedStyle> assign)
    {
        List<(CssDeclaration Decl, (int b, int c, int d) Spec, int Order)>? normalList = null;
        List<(CssDeclaration Decl, (int b, int c, int d) Spec, int Order)>? importantList = null;
        normal?.TryGetValue(name, out normalList);
        important?.TryGetValue(name, out importantList);
        if (normalList == null && importantList == null)
            return;

        var pseudo = baseStyle.Clone();
        bool applied = false;
        if (normalList != null)
            foreach (var (decl, _, _) in normalList.OrderBy(x => x.Spec).ThenBy(x => x.Order))
                if (IsAllowedPseudoProperty(name, decl.Property))
                {
                    pseudo.Apply(decl, baseStyle.FontSize, viewportWidth,
                        baseStyle.FontWeight, baseStyle);
                    applied = true;
                }
        if (importantList != null)
            foreach (var (decl, _, _) in importantList.OrderBy(x => x.Spec).ThenBy(x => x.Order))
                if (IsAllowedPseudoProperty(name, decl.Property))
                {
                    pseudo.Apply(decl, baseStyle.FontSize, viewportWidth,
                        baseStyle.FontWeight, baseStyle);
                    applied = true;
                }
        if (applied)
            assign(pseudo);
    }

    private static bool IsAllowedPseudoProperty(string pseudo, string property)
    {
        string normalized = property.Trim().ToLowerInvariant();
        bool common = normalized is "font" or "color" or "background" or
            "text-decoration" or "vertical-align" or "text-transform" or
            "line-height" or "text-shadow" or "clear" ||
            normalized.StartsWith("font-", StringComparison.Ordinal) ||
            normalized.StartsWith("background-", StringComparison.Ordinal);

        if (pseudo.Equals("first-line", StringComparison.OrdinalIgnoreCase))
            return common || normalized is "word-spacing" or "letter-spacing";
        if (!pseudo.Equals("first-letter", StringComparison.OrdinalIgnoreCase))
            return true;

        return common ||
            normalized is "float" or "margin" or "padding" or "border" or
                "border-width" or "border-style" or "border-color" ||
            normalized.StartsWith("margin-", StringComparison.Ordinal) ||
            normalized.StartsWith("padding-", StringComparison.Ordinal) ||
            normalized.StartsWith("border-top", StringComparison.Ordinal) ||
            normalized.StartsWith("border-right", StringComparison.Ordinal) ||
            normalized.StartsWith("border-bottom", StringComparison.Ordinal) ||
            normalized.StartsWith("border-left", StringComparison.Ordinal);
    }

    // ─────────────────────────────────────────────────────────────────────
    // UA defaults (Netscape Navigator 3)
    // ─────────────────────────────────────────────────────────────────────

    private static void ApplyUaDefaults(DomElement elem, ComputedStyle style, float parentFontSize,
                                        DomDocument? doc = null)
    {
        switch (elem.TagName)
        {
            // Root / body
            case "html":
                style.Display = DisplayValue.Block;
                style.FontFamily = ["Times New Roman", "serif"];
                style.FontSize = 16f;
                style.Color = Color.Black;
                style.BackgroundColor = Color.White;
                break;
            case "body":
                style.Display = DisplayValue.Block;
                // Checklist §9: IE's default body margins are 10px left/right
                // and 15px top/bottom; Navigator kept 8px. Persona-gated so
                // the strict historical profiles match their screenshots.
                bool ieBodyMargins = BrowserRuntime.IsInternetExplorer3 || BrowserRuntime.IsInternetExplorer5;
                style.MarginTop = style.MarginBottom = ieBodyMargins ? 15f : 8f;
                style.MarginLeft = style.MarginRight = ieBodyMargins ? 10f : 8f;
                style.BackgroundColor = Color.White;
                break;

            // Headings
            case "h1": Heading(2.00f, 0.67f); break;
            case "h2": Heading(1.50f, 0.83f); break;
            case "h3": Heading(1.17f, 1.00f); break;
            case "h4": Heading(1.00f, 1.33f); break;
            case "h5": Heading(0.83f, 1.67f); break;
            case "h6": Heading(0.67f, 2.33f); break;

            // Blocks
            case "p":
                style.Display = DisplayValue.Block;
                style.MarginTop = style.MarginBottom = parentFontSize;
                break;
            case "div":
            case "article":
            case "section":
            case "aside":
            case "header":
            case "footer":
            case "main":
            case "nav":
            case "figure":
            case "figcaption":
                style.Display = DisplayValue.Block;
                break;
            case "fieldset":
                style.Display = DisplayValue.Block;
                style.BorderTopWidth = style.BorderRightWidth =
                    style.BorderBottomWidth = style.BorderLeftWidth = 2f;
                style.BorderTopStyle = style.BorderRightStyle =
                    style.BorderBottomStyle = style.BorderLeftStyle = BorderStyleValue.Groove;
                style.PaddingTop = parentFontSize * 0.35f;
                style.PaddingLeft = style.PaddingRight = parentFontSize * 0.75f;
                style.PaddingBottom = parentFontSize * 0.625f;
                break;
            case "legend":
                // Legends sit across the fieldset's top border. Layout
                // positions the shrink-to-fit inline box after measuring it.
                style.Display = DisplayValue.InlineBlock;
                break;
            case "center":
                style.Display = DisplayValue.Block;
                style.TextAlign = TextAlign.Center;
                break;
            case "blockquote":
                style.Display = DisplayValue.Block;
                style.MarginTop = style.MarginBottom = parentFontSize;
                style.MarginLeft = style.MarginRight = 40f;
                break;
            case "address":
                style.Display = DisplayValue.Block;
                style.FontStyle = FontStyleValue.Italic;
                break;
            case "pre":
            case "listing":
                style.Display = DisplayValue.Block;
                style.WhiteSpace = WhiteSpaceValue.Pre;
                style.FontFamily = ["Courier New", "monospace"];
                style.FontSize = 13f;
                style.MarginTop = style.MarginBottom = parentFontSize;
                break;
            case "xmp":
                style.Display = DisplayValue.Block;
                style.WhiteSpace = WhiteSpaceValue.Pre;
                style.FontFamily = ["Courier New", "monospace"];
                break;
            case "hr":
                style.Display = DisplayValue.Block;
                style.MarginTop = style.MarginBottom = 4f;
                break;
            case "marquee":
                style.Display = DisplayValue.Block;
                style.WhiteSpace = WhiteSpaceValue.Nowrap;
                style.Overflow = OverflowValue.Hidden;
                break;
            case "multicol":
                style.Display = DisplayValue.Block;
                break;
            case "form":
                style.Display = DisplayValue.Block;
                style.MarginBottom = 8f;
                break;
            case "isindex":
                style.Display = DisplayValue.Block;
                break;

            // Lists
            case "ul":
                style.Display = DisplayValue.Block;
                style.ListStyleType = DefaultUnorderedListType(elem);
                style.MarginTop = style.MarginBottom = IsNestedList(elem) ? 0f : parentFontSize;
                style.PaddingLeft = 40f;
                break;
            case "dir":
            case "menu":
                style.Display = DisplayValue.Block;
                style.ListStyleType = ListStyleType.Disc;
                style.MarginTop = style.MarginBottom = IsNestedList(elem) ? 0f : parentFontSize;
                style.PaddingLeft = 40f;
                break;
            case "ol":
                style.Display = DisplayValue.Block;
                style.ListStyleType = ListStyleType.Decimal;
                style.MarginTop = style.MarginBottom = IsNestedList(elem) ? 0f : parentFontSize;
                style.PaddingLeft = 40f;
                break;
            case "li":
                style.Display = DisplayValue.ListItem;
                break;
            case "dl":
                style.Display = DisplayValue.Block;
                style.MarginTop = style.MarginBottom = parentFontSize;
                break;
            case "dt":
                style.Display = DisplayValue.Block;
                break;
            case "dd":
                style.Display = DisplayValue.Block;
                style.MarginLeft = 40f;
                break;

            // Tables
            case "table":
                style.Display = DisplayValue.Table;
                // A baseline, so author border-collapse still wins.
                if (HasTableRules(elem))
                    style.BorderCollapse = BorderCollapseValue.Collapse;
                break;
            case "tbody":
            case "thead":
            case "tfoot":
                style.Display = DisplayValue.TableRowGroup;
                break;
            case "tr":
                style.Display = DisplayValue.TableRow;
                break;
            case "td":
                style.Display = DisplayValue.TableCell;
                style.PaddingTop = style.PaddingBottom = 2f;
                style.PaddingLeft = style.PaddingRight = 5f;
                break;
            case "th":
                style.Display = DisplayValue.TableCell;
                style.FontWeight = FontWeightValue.Bold;
                style.TextAlign = TextAlign.Center;
                style.PaddingTop = style.PaddingBottom = 2f;
                style.PaddingLeft = style.PaddingRight = 5f;
                break;
            case "caption":
                style.Display = DisplayValue.TableCaption;
                style.TextAlign = TextAlign.Center;
                break;
            case "col":
            case "colgroup":
                style.Display = DisplayValue.None;
                break;

            // Inline text
            case "b":
            case "strong":
                style.FontWeight = FontWeightValue.Bold;
                break;
            case "i":
            case "em":
            case "cite":
            case "dfn":
            case "var":
                style.FontStyle = FontStyleValue.Italic;
                break;
            case "u":
            case "ins":
                style.TextDecoration |= TextDecoration.Underline;
                break;
            case "s":
            case "strike":
            case "del":
                style.TextDecoration |= TextDecoration.LineThrough;
                break;
            case "blink":
                style.TextDecoration |= TextDecoration.Blink;
                break;
            case "big":
                style.FontSize = parentFontSize * 1.17f;
                break;
            case "small":
                style.FontSize = parentFontSize * 0.83f;
                break;
            case "sup":
                style.FontSize = parentFontSize * 0.83f;
                style.VerticalAlign = VerticalAlign.Super;
                break;
            case "sub":
                style.FontSize = parentFontSize * 0.83f;
                style.VerticalAlign = VerticalAlign.Sub;
                break;
            case "code":
            case "tt":
            case "kbd":
            case "samp":
                style.FontFamily = ["Courier New", "monospace"];
                break;
            case "a":
                // Only actual links get link colour + underline; named
                // anchors (<a name=...>) are plain text.  The underline
                // now comes solely from this UA rule, so author CSS
                // `a { text-decoration: none }` can override it.
                //
                // The colour is SEEDED FROM THE DOCUMENT'S link colours
                // (BODY LINK=/VLINK= or the NN3 default): the computed
                // style then carries the real base colour, and author
                // CSS (a:link { color: … }) overrides it through the
                // normal cascade — the paint path can distinguish
                // "styled by the author" from "engine default".
                if (elem.HasAttr("href"))
                {
                    style.Color = doc != null ? GetLinkColor(doc)
                                              : Color.FromArgb(0x00, 0x00, 0xEE);
                    style.TextDecoration |= TextDecoration.Underline;
                }
                break;
            case "q":
                // CSS2 UA stylesheet: Q:before { content: open-quote }
                // Q:after { content: close-quote }.
                style.GeneratedBefore = new ComputedStyle
                {
                    Content = new List<ContentToken> { new ContentToken("open-quote", "") }
                };
                style.GeneratedAfter = new ComputedStyle
                {
                    Content = new List<ContentToken> { new ContentToken("close-quote", "") }
                };
                break;

            // Ruby (IE5, §14a): ruby text renders inline after the base
            // at half size; rp fallback punctuation is hidden because
            // ruby IS supported.
            case "ruby":
                style.Display = DisplayValue.Inline;
                break;
            case "rt":
                style.Display = DisplayValue.Inline;
                style.FontSize = parentFontSize * 0.5f;
                break;
            case "rp":
                style.Display = DisplayValue.None;
                break;

            // XML data islands (IE5): present in the DOM for script access,
            // never rendered. Same for the concealment wrappers whose
            // contents the parser already dropped.
            case "xml":
            case "comment":
            case "noembed":
            case "nolayer":
            case "keygen":
            case "server":
                style.Display = DisplayValue.None;
                break;

            // Non-rendering
            case "script":
            case "style":
            case "head":
            case "title":
            case "meta":
            case "link":
            case "base":
            case "basefont":
            case "bgsound":
                style.Display = DisplayValue.None;
                break;

            // <noscript>: hidden while scripting is enabled (the era
            // behaviour — NN3 with JS on never drew the fallback content,
            // e.g. the static Bravenet counter GIF), VISIBLE when JS is off
            // (that was its whole purpose).
            case "noscript":
                style.Display = doc?.ScriptingEnabled == true
                    ? DisplayValue.None
                    : style.Display;
                break;

            // Form controls: inline-block so they participate in line flow
            case "input":
            case "button":
            case "select":
                style.FontFamily = ["Arial", "Helvetica", "sans-serif"];
                style.Display = DisplayValue.InlineBlock;
                // Controls don't inherit the page's font size (10pt).
                style.FontSize = 40f / 3f;
                if (elem.TagName == "input")
                {
                    string type = elem.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant();
                    if (type is "checkbox" or "radio")
                    {
                        style.MarginTop = style.MarginBottom = style.MarginRight = 3f;
                        style.MarginLeft = type == "radio" ? 5f : 4f;
                    }
                }
                break;
            case "textarea":
                style.FontFamily = ["Courier New", "monospace"];
                style.Display = DisplayValue.InlineBlock;
                style.FontSize = 40f / 3f;
                break;

            // Replaced inline
            case "img":
            case "embed":
            case "applet":
            case "object":
                style.Display = DisplayValue.Inline;
                break;

            case "iframe":
                style.Display = DisplayValue.Inline;
                break;

            case "br":
                style.Display = DisplayValue.Inline;
                break;

            case "nobr":
                style.Display = DisplayValue.Inline;
                style.WhiteSpace = WhiteSpaceValue.Nowrap;
                break;

            case "wbr":
            case "spacer":
            case "font":
            case "span":
            case "layer":
            case "ilayer":
            default:
                style.Display = DisplayValue.Inline;
                break;
        }

        return;

        void Heading(float sizeFactor, float marginFactor)
        {
            style.Display = DisplayValue.Block;
            style.FontWeight = FontWeightValue.Bold;
            style.FontSize = parentFontSize * sizeFactor;
            style.MarginTop = style.MarginBottom = parentFontSize * marginFactor;
        }
    }

    private static bool IsNestedList(DomElement elem)
    {
        for (var parent = elem.Parent; parent != null; parent = parent.Parent)
            if (parent is DomElement ancestor && ancestor.TagName == "li")
                return true;
        return false;
    }

    private static ListStyleType DefaultUnorderedListType(DomElement elem)
    {
        int depth = 0;
        for (var parent = elem.Parent; parent != null; parent = parent.Parent)
            if (parent is DomElement ancestor && ancestor.TagName is "ul" or "menu" or "dir")
                depth++;
        return depth switch
        {
            0 => ListStyleType.Disc,
            1 => ListStyleType.Circle,
            _ => ListStyleType.Square
        };
    }

    // ─────────────────────────────────────────────────────────────────────
    // HTML presentational attributes (applied per element, pre-recursion)
    // ─────────────────────────────────────────────────────────────────────

    private static void ApplyHtmlAttributes(DomElement elem, ComputedStyle style, DomDocument doc)
    {
        switch (elem.TagName)
        {
            case "body":
                {
                    // Colours live on the document (Renderer + link colours) and
                    // on the body style, where children INHERIT the text colour.
                    var bg = ParseHtmlColor(elem.GetAttr("bgcolor"));
                    if (bg is { } b && !style.OwnBackground) style.BackgroundColor = b;
                    var txt = ParseHtmlColor(elem.GetAttr("text"));
                    if (txt is { } t) style.Color = t;
                    if (elem.HasAttr("background"))
                    {
                        style.BackgroundImage = elem.GetAttr("background");
                        style.BackgroundRepeat = BackgroundRepeat.Repeat;
                    }
                    // leftmargin/topmargin/marginwidth/marginheight override the
                    // default 8px body margins.
                    int lm = Math.Max(elem.GetAttrInt("leftmargin", -1),
                                      elem.GetAttrInt("marginwidth", -1));
                    int rm = Math.Max(elem.GetAttrInt("rightmargin", -1),
                                      elem.GetAttrInt("marginwidth", -1));
                    int tm = Math.Max(elem.GetAttrInt("topmargin", -1),
                                      elem.GetAttrInt("marginheight", -1));
                    int bm = Math.Max(elem.GetAttrInt("bottommargin", -1),
                                      elem.GetAttrInt("marginheight", -1));
                    if (lm >= 0) style.MarginLeft = lm;
                    if (rm >= 0) style.MarginRight = rm;
                    if (tm >= 0) style.MarginTop = tm;
                    if (bm >= 0) style.MarginBottom = bm;
                    break;
                }

            case "basefont":
                // Track the document-wide base for relative <font size>.
                // Document order guarantees this runs before any <font>
                // that follows it in the source.
                var bf = elem.GetAttr("size");
                if (!string.IsNullOrEmpty(bf))
                {
                    int baseSize = ParseHtmlFontSize(bf, 3, doc.BaseFontSize);
                    doc.BaseFontSize = Math.Clamp(baseSize, 1, 7);
                }
                break;

            case "bdo":
                if (elem.GetAttr("dir")?.Trim().ToLowerInvariant() is "ltr" or "rtl")
                {
                    style.Direction = elem.GetAttr("dir")!.Trim().ToLowerInvariant() == "rtl"
                        ? DirectionValue.Rtl
                        : DirectionValue.Ltr;
                    style.UnicodeBidi = "bidi-override";
                }
                break;

            case "font":
                {
                    var color = ParseHtmlColor(elem.GetAttr("color"));
                    if (color is { } c) { style.Color = c; style.OwnColor = true; }

                    if (elem.HasAttr("face"))
                    {
                        var families = elem.GetAttr("face")!
                            .Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(f => f.Trim())
                            .Where(f => f.Length > 0)
                            .ToList();
                        if (families.Count > 0)
                            style.FontFamily = families;
                    }

                    var size = elem.GetAttr("size");
                    if (!string.IsNullOrEmpty(size))
                        style.FontSize = ComputedStyle.FontScaleToPx(
                            Math.Clamp(ParseHtmlFontSize(size, doc.BaseFontSize, 3), 1, 7));
                    break;
                }

            case "td":
            case "th":
                {
                    ApplyAlignAttr(elem, style);
                    ApplyVAlignAttr(elem, style);
                    var bg = ParseHtmlColor(elem.GetAttr("bgcolor"));
                    if (style.OwnBackground) { }
                    else if (bg is { } c) style.BackgroundColor = c;
                    else if (style.BackgroundColor == Color.Transparent)
                    {
                        // Netscape cell > row > table precedence.  A row
                        // bgcolor used to die on the zero-size <tr> wrapper
                        // box and never reach the cells — header rows like
                        // <tr bgcolor="#000080"><th>… rendered white with
                        // white text (invisible).  The cell takes the ROW's
                        // colour when it sets none of its own.
                        var row = elem.Parent as DomElement;
                        var rowBg = ParseHtmlColor(row?.GetAttr("bgcolor"));
                        if (rowBg is { } rb) style.BackgroundColor = rb;
                    }
                    if (elem.HasAttr("nowrap"))
                        style.WhiteSpace = WhiteSpaceValue.Nowrap;
                    ApplyBorderColorAttr(elem, style);
                    break;
                }

            case "tr":
            case "table":
                {
                    var bg = ParseHtmlColor(elem.GetAttr("bgcolor"));
                    if (bg is { } c && !style.OwnBackground) style.BackgroundColor = c;
                    ApplyBorderColorAttr(elem, style);
                    break;
                }

            case "hr":
                {
                    // Netscape/IE accepted the presentational COLOR attribute
                    // on <hr>.  Resolve it here so the renderer has a concrete
                    // colour instead of falling back to the hard-coded grey
                    // 3-D rule.  The element colour is also the natural base
                    // for shaded rules that do not specify NOSHADE.
                    var hrColor = ParseHtmlColor(elem.GetAttr("color"));
                    if (hrColor is { } c)
                    {
                        style.Color = c;
                        style.BorderTopColor = c;
                    }

                    if (elem.HasAttr("noshade"))
                    {
                        style.BorderTopStyle = BorderStyleValue.Solid;
                        if (hrColor == null)
                            style.BorderTopColor = Color.FromArgb(128, 128, 128);
                    }
                    break;
                }

            case "div":
            case "p":
            case "h1":
            case "h2":
            case "h3":
            case "h4":
            case "h5":
            case "h6":
            case "caption":
                ApplyAlignAttr(elem, style);
                break;

            case "ul":
            case "ol":
            case "li":
                // HTML 3.2 list TYPE is a presentational declaration.  Keep
                // it in the computed style so the marker painter sees the
                // authored shape instead of the UA default (disc/decimal).
                ApplyLegacyListTypeAttr(elem, style);
                break;

            case "dd":
                // HTML 3.2 definition descriptions have a UA hanging indent.
                // Enforce it at the final presentational-attribute stage so a
                // later fallback style cannot accidentally collapse it to 0.
                style.MarginLeft = Math.Max(style.MarginLeft, 40f);
                break;
        }
    }

    private static void ApplyLegacyListTypeAttr(DomElement elem, ComputedStyle style)
    {
        string? raw = elem.GetAttr("type");
        if (string.IsNullOrWhiteSpace(raw)) return;

        string type = raw.Trim();
        if (elem.TagName is "ul" or "dir" or "menu" ||
            elem.TagName == "li" && elem.Parent is DomElement parent &&
            parent.TagName is "ul" or "dir" or "menu")
            type = type.ToLowerInvariant();
        ListStyleType mapped = type switch
        {
            // Unordered list shapes.
            "disc" => ListStyleType.Disc,
            "circle" => ListStyleType.Circle,
            "square" => ListStyleType.Square,

            // Ordered-list HTML TYPE values.
            "1" => ListStyleType.Decimal,
            "a" => ListStyleType.LowerAlpha,
            "A" => ListStyleType.UpperAlpha,
            "i" => ListStyleType.LowerRoman,
            "I" => ListStyleType.UpperRoman,
            _ => style.ListStyleType
        };

        // Only recognised HTML TYPE values are authored list-style choices.
        // Unknown values are tolerated and leave the current computed value
        // alone, as old browsers did.
        if (mapped != style.ListStyleType || type is "disc" or "circle" or "square" or
            "1" or "a" or "A" or "i" or "I")
        {
            style.ListStyleType = mapped;
            style.OwnListStyleType = true;
        }
    }

    private static void ApplyAlignAttr(DomElement elem, ComputedStyle style)
    {
        if (!elem.HasAttr("align")) return;
        style.TextAlign = elem.GetAttr("align")!.Trim().ToLowerInvariant() switch
        {
            "center" => TextAlign.Center,
            // "middle" — the HTML 3.0 synonym still all over 1996 pages
            // (Voyager's banner cell: <td align="middle" valign="center">);
            // dropping to Left pushed the banner exchange off-centre.
            "middle" => TextAlign.Center,
            "right" => TextAlign.Right,
            "justify" => TextAlign.Justify,
            // On a caption these pick the side of the table, so the text stays centred.
            "top" or "bottom" when elem.TagName == "caption" => style.TextAlign,
            _ => TextAlign.Left
        };
    }

    private static void ApplyVAlignAttr(DomElement elem, ComputedStyle style)
    {
        if (!elem.HasAttr("valign")) return;
        style.VerticalAlign = elem.GetAttr("valign")!.Trim().ToLowerInvariant() switch
        {
            "top" => VerticalAlign.Top,
            "middle" => VerticalAlign.Middle,
            // "center" — same HTML 3.0 synonym, middle-of-the-cell.
            "center" => VerticalAlign.Middle,
            "bottom" => VerticalAlign.Bottom,
            "baseline" => VerticalAlign.Baseline,
            _ => style.VerticalAlign
        };
    }

    /// <summary>
    /// Parse an HTML font-size attribute.  Absolute ("1"–"7") or relative
    /// ("+2"/"-1" against the base font size).
    /// </summary>
    internal static int ParseHtmlFontSize(string sizeStr, int baseSize, int fallback)
    {
        sizeStr = sizeStr.Trim();
        if (sizeStr.Length == 0)
            return fallback;

        if (sizeStr[0] is '+' or '-')
        {
            if (int.TryParse(sizeStr, out int rel))
                return Math.Clamp(baseSize + rel, 1, 7);
            return fallback;
        }

        if (int.TryParse(sizeStr, out int abs))
            return Math.Clamp(abs, 1, 7);

        return fallback;
    }
}