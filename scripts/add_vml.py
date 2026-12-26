#!/usr/bin/env python3
"""VML (Vector Markup Language) for the IE5 persona (checklist row 168).

Era model: with <html xmlns:v="urn:schemas-microsoft-com:vml"> and a behavior
style (v\\:* { behavior: url(#default#VML) }), elements v:rect, v:roundrect,
v:oval, v:line, v:shape render as vector shapes. Attributes: style geometry
(width/height/top/left), fillcolor, strokecolor, strokeweight, coordsize,
path (for v:shape), from/to (for v:line).

Implementation:
1) Layout: tags "v:rect","v:roundrect","v:oval","v:line","v:shape","v:group"
   become BoxType.Replaced with CSS-driven size (style attr on the element
   or the v: default 100x100).
2) Render: Renderer paints the shape from the element's attributes into the
   box rect: fillcolor fill, strokecolor stroke of strokeweight px,
   roundrect arcsize, oval ellipse, line from->to (coordsize-normalized),
   shape path (VML path commands: m l x t r v c ... -> SKPath).
3) The namespace gate: only when the document declares the VML namespace
   (xmlns:v=urn:schemas-microsoft-com:vml) — the era required it too.
"""
import re

# ── 1) Layout: VML tags are replaced boxes ─────────────────────────────
P = 'retro96/Engine/Layout/LayoutEngine.cs'
s = open(P).read()
old = '''            case "canvas":
                return BoxType.Replaced;'''
new = '''            case "canvas":
                return BoxType.Replaced;

            // VML vector shapes (IE5, urn:schemas-microsoft-com:vml): the
            // geometry comes from attributes + the style attr, painted by
            // the renderer — replaced-box layout is exactly right.
            case "v:rect":
            case "v:roundrect":
            case "v:oval":
            case "v:line":
            case "v:shape":
            case "v:group":
                return BoxType.Replaced;'''
assert old in s, "layout anchor"
s = s.replace(old, new)
open(P, 'w').write(s)
print("layout: VML tags are Replaced boxes")

# ── 2) Renderer: shape painting ───────────────────────────────────────
P2 = 'retro96/Engine/Render/Renderer.cs'
t = open(P2).read()

# Find the replaced-box paint (img) to hook VML in the same place.
m = re.search(r'private void PaintReplacedBox\(', t)
print("PaintReplacedBox:", bool(m))
i = t.find('case "img":')
print("img paint case at:", i)
