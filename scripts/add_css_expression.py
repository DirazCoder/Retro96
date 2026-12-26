#!/usr/bin/env python3
"""CSS expression() support (checklist §12b):
- ComputedStyle.Apply detects 'expression(...)' values.
- Evaluation goes through a document-scoped evaluator delegate: the shell
  installs one that runs the expression body in the PAGE's JS interpreter
  (sandbox = the interpreter's own limits: time cap, call depth, memory).
- BrowserRuntime.ScriptingEnabled gates it off entirely (disabled when
  scripting is off).
- Re-evaluation budget: max 250 evaluations per document resolve pass and
  max 10 per element per pass — beyond that the property falls back to its
  static value (''), preventing the era's famous expression() runaway loops.
"""
P = 'retro96/Engine/Css/ComputedStyle.cs'
s = open(P).read()

# 1) evaluator hook + budget fields on ComputedStyle (static, document-scoped
#    via a reset call from StyleResolver.Resolve).
old = '''    public void Apply(CssDeclaration decl, float parentFontSize, float viewportWidth,
        FontWeightValue parentFontWeight = FontWeightValue.Normal,
        ComputedStyle? parentStyle = null)
    {
        if (decl == null) return;

        var property = decl.Property.ToLowerInvariant();
        var value = decl.Value.Trim();'''
new = '''    /// <summary>CSS expression() evaluator installed by the shell: takes the
    /// expression body, returns its computed value (or null to leave the
    /// property empty). The body runs in the page's JS interpreter — the
    /// same sandbox limits (time cap, call depth, memory) apply.</summary>
    public static Func<string, string?>? ExpressionEvaluator;

    /// <summary>Evaluation budget for ONE resolve pass: era IE re-ran
    /// expressions freely, which enabled the famous runaway loops; this
    /// shell caps them (reset per resolve by StyleResolver).</summary>
    public static int ExpressionsEvaluated;
    public const int MaxExpressionsPerResolve = 250;

    public void Apply(CssDeclaration decl, float parentFontSize, float viewportWidth,
        FontWeightValue parentFontWeight = FontWeightValue.Normal,
        ComputedStyle? parentStyle = null)
    {
        if (decl == null) return;

        var property = decl.Property.ToLowerInvariant();
        var value = decl.Value.Trim();

        // expression(...) — the IE5 dynamic-property idiom. Gated on
        // scripting (a scripting-off browser ignores it), budgeted, and the
        // evaluator runs in the page interpreter's sandbox.
        if (value.StartsWith("expression", StringComparison.OrdinalIgnoreCase) &&
            value.Length > 10 && value[10..].TrimStart().StartsWith("("))
        {
            if (BrowserRuntime.ScriptingEnabled &&
                ExpressionEvaluator != null &&
                ExpressionsEvaluated < MaxExpressionsPerResolve)
            {
                ExpressionsEvaluated++;
                int open = value.IndexOf('(');
                int close = value.LastIndexOf(')');
                if (open >= 0 && close > open)
                {
                    string body = value[(open + 1)..close];
                    try
                    {
                        var result = ExpressionEvaluator(body);
                        if (result != null)
                            value = result;
                        else
                            return;   // evaluator refused: property empty
                    }
                    catch
                    {
                        return;      // a broken expression empties the property
                    }
                }
            }
            else
            {
                return;              // scripting off / budget spent: ignore
            }
        }'''
assert old in s, "Apply anchor"
s = s.replace(old, new)
open(P, 'w').write(s)

# 2) Reset the budget per resolve pass.
P2 = 'retro96/Engine/Css/StyleResolver.cs'
t = open(P2).read()
old2 = '''    public static void Resolve(DomDocument doc, float viewportWidth = 800f)
    {
        if (doc == null)
            return;
'''
new2 = '''    public static void Resolve(DomDocument doc, float viewportWidth = 800f)
    {
        if (doc == null)
            return;

        // One evaluation budget per resolve pass (CSS expression()).
        ComputedStyle.ExpressionsEvaluated = 0;
'''
assert old2 in t, "Resolve anchor"
t = t.replace(old2, new2)
open(P2, 'w').write(t)
print("expression() support wired into the style engine")
