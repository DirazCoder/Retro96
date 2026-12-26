#!/usr/bin/env python3
"""blendTrans / revealTrans (IE4/5) — the 'transition' CSS property.

Model: transition: blendTrans(duration=2) fades the element between
invisible and visible states. revealTrans(duration=2,transition=N) plays a
reveal pattern (0=box in, 12=random dissolve...); era effects 1..22 were
DirectX wipes; the honest approximation in a Skia shell: the same alpha
fade (documented), because wipe geometry needs the DX surface model.

Pieces:
1) ComputedStyle: TransitionDuration (seconds, 0=none) + TransitionKind
   (blend/reveal) parsed from the property value.
2) Document-level transition state: element -> start-time; the shell starts
   the clock when the element's visibility CHANGES (the era trigger: a
   filter:blendTrans element with visibility:hidden -> visible faded IN).
   Page-entry transitions (the <meta http-equiv=Page-Enter> form) fade the
   WHOLE document: DocumentTransitionStart.
3) Renderer: while a transition is in flight, paint the element subtree at
   the progress alpha (ease-in-out), so successive repaint ticks of the
   shell animate it. With no repaint driver (headless tests), the FINAL
   state must still be fully visible — transitions complete instantly when
   elapsed >= duration.
4) Page-Enter/Exit META: blendTrans/revealTrans fade the document itself for
   the duration on load (the shell's repaint timer drives frames)."""
P = 'retro96/Engine/Css/ComputedStyle.cs'
s = open(P).read()

# Storage
old = '''    // === IE5 FILTERS ==='''
new = '''    // === IE4/5 TRANSITIONS (blendTrans/revealTrans) ===
    /// <summary>Parsed 'transition' property: duration in seconds (0 =
    /// none) and whether it came from revealTrans (the DirectX wipe family,
    /// approximated as the same alpha fade — Skia has no wipe geometry).</summary>
    public float TransitionDuration { get; set; }
    public bool TransitionIsReveal { get; set; }

    // === IE5 FILTERS ==='''
assert old in s
s = s.replace(old, new)

# Parse case — next to the filter case.
old2 = '''            case "filter":
                Filters.Clear();
                foreach (var f in CssFilter.ParseChain(value))
                    Filters.Add(f);
                break;'''
new2 = '''            case "filter":
                Filters.Clear();
                foreach (var f in CssFilter.ParseChain(value))
                    Filters.Add(f);
                break;
            case "transition":
                TransitionDuration = 0f;
                TransitionIsReveal = false;
                foreach (var tr in CssFilter.ParseChain(value))
                {
                    if (tr.Name.Equals("blendtrans", StringComparison.OrdinalIgnoreCase) ||
                        tr.Name.Equals("revealtrans", StringComparison.OrdinalIgnoreCase))
                    {
                        TransitionIsReveal = tr.Name.Equals("revealtrans",
                            StringComparison.OrdinalIgnoreCase);
                        TransitionDuration = MathF.Max(0f,
                            tr.GetFloat("duration", 1f));
                    }
                }
                break;'''
assert old2 in s
s = s.replace(old2, new2)
open(P, 'w').write(s)
print("transition property parsed into ComputedStyle")
