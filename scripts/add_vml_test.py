#!/usr/bin/env python3
"""VmlShapesRenderInColor (RetroTests): a page with the VML namespace and
v:rect/v:oval/v:roundrect/v:line/v:shape elements renders colored shape
pixels inside each shape's box; a page WITHOUT the namespace gate renders
no shape pixels (VML off outside the namespace, like the era required)."""
P = 'tests/RetroTests/EngineRegressionTests.cs'
s = open(P).read()

marker = '''    [Fact]
    public void FocusRingReplacesNativeBevel()'''
anchor_ok = marker if marker in s else None
if anchor_ok is None:
    # fall back: insert before the first [Fact] after the using block
    import re
    m = re.search(r'\n    \[Fact\]', s)
    anchor_ok = s[m.start():m.start()+200]
print("anchor sample:", anchor_ok[:60])
