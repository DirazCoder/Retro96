#!/usr/bin/env python3
"""CSS filters (IE5) — storage + parsing.

ComputedStyle:
  public readonly List<CssFilter> Filters = new();
  case "filter": parse the IE5 filter chain into it.
CssFilter: Name + parameter dictionary (alpha(opacity=50,finishOpacity=0) ->
('alpha', {opacity:50, ...})). Multiple filters chain in order.
Renderer applies them at paint time (next script)."""
P = 'retro96/Engine/Css/ComputedStyle.cs'
s = open(P).read()

# 1) storage + record type — after the class opening fields (put near Color).
anchor = '''    // === TEXT ===
    public Color Color { get; set; } = Color.Black;'''
assert anchor in s
s = s.replace(anchor, '''    // === IE5 FILTERS ===
    /// <summary>The parsed 'filter' chain (IE5: alpha(opacity=50) blur(dx=3)
    /// ...). Filters apply in authored order at paint time.</summary>
    public readonly List<CssFilter> Filters = new();

    // === TEXT ===
    public Color Color { get; set; } = Color.Black;''')

# 2) parse case — next to visibility/overflow.
old = '''            case "visibility": Visibility = ParseVisibility(value); break;
            case "overflow": Overflow = ParseOverflow(value); break;'''
new = '''            case "visibility": Visibility = ParseVisibility(value); break;
            case "overflow": Overflow = ParseOverflow(value); break;
            case "filter":
                Filters.Clear();
                foreach (var f in CssFilter.ParseChain(value))
                    Filters.Add(f);
                break;'''
assert old in s
s = s.replace(old, new)

# 3) CssFilter type + chain parser — append at the END of the file (top-level).
s += '''

/// <summary>One IE5 visual filter: a name and its parameters
/// (alpha(opacity=50,style=1) -> Name='alpha', Params={'opacity':50}).
/// ParseChain splits the comma-separated list respecting the parentheses
/// nesting inside each filter(...) group.</summary>
public sealed record CssFilter(string Name, Dictionary<string, string> Params)
{
    public static readonly CssFilter[] Empty = Array.Empty<CssFilter>();

    /// <summary>float param lookup with a default (missing/not-numeric).</summary>
    public float GetFloat(string key, float def = 0f)
    {
        if (!Params.TryGetValue(key, out var raw) ||
            !float.TryParse(raw.Trim().TrimEnd('%'),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var v))
            return def;
        return v;
    }

    public string GetString(string key, string def = "") =>
        Params.TryGetValue(key, out var v) ? v : def;

    /// <summary>Parses 'alpha(opacity=50,enabled=true) blur(dx=3)' style
    /// chains. Bare names (fliph/flipv/gray/invert/xray) have no params.</summary>
    public static IEnumerable<CssFilter> ParseChain(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) yield break;
        int i = 0, n = value.Length;
        while (i < n)
        {
            // skip separators
            while (i < n && (char.IsWhiteSpace(value[i]) || value[i] == ',')) i++;
            if (i >= n) yield break;

            // filter name (up to '(' or separator)
            int start = i;
            while (i < n && !char.IsWhiteSpace(value[i]) &&
                   value[i] != '(' && value[i] != ',')
                i++;
            string name = value[start..i].Trim();
            if (name.Length == 0) { i++; continue; }

            var pars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // param group?
            if (i < n && value[i] == '(')
            {
                int depth = 1;
                i++;
                var inner = new System.Text.StringBuilder();
                while (i < n && depth > 0)
                {
                    char c = value[i];
                    if (c == '(') depth++;
                    else if (c == ')')
                    {
                        depth--;
                        if (depth == 0) { i++; break; }
                    }
                    inner.Append(c);
                    i++;
                }
                foreach (var kv in inner.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = kv.IndexOf('=');
                    if (eq > 0)
                        pars[kv[..eq].Trim()] = kv[(eq + 1)..].Trim();
                }
            }
            yield return new CssFilter(name.ToLowerInvariant(), pars);
        }
    }
}
'''
open(P, 'w').write(s)
print("filter storage + parsing in ComputedStyle")
