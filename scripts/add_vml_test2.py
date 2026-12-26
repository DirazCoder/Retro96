#!/usr/bin/env python3
"""VmlShapesRender test (RetroTests/EngineRegressionTests.cs) + fallback
namespace-gate check. Uses LayoutHarness.Parse/Render + pixel probes."""
P = 'tests/RetroTests/EngineRegressionTests.cs'
s = open(P).read()

# Insert before the FocusRing test (exists per survey).
marker = '    [Fact]\n    public void FocusRingReplacesNativeBevel()'
assert marker in s, "anchor missing"

test = '''    [Fact]
    public void VmlShapesRenderWithNamespaceGate()
    {
        // VML (IE5): with xmlns:v declared, v:rect/v:oval/v:roundrect/v:line
        // paint their shapes; without it, nothing renders (era required the
        // namespace declaration for the behavior to activate).
        var images = new ImageCache();
        var loader = new ResourceLoader();
        string withNs =
            "<html xmlns:v='urn:schemas-microsoft-com:vml'><body>" +
            "<v:rect id='r' style='position:absolute;left:10px;top:10px;width:80px;height:40px' fillcolor='#ff0000' />" +
            "<v:oval id='o' style='position:absolute;left:10px;top:60px;width:80px;height:40px' fillcolor='#0000ff' />" +
            "<v:roundrect id='q' style='position:absolute;left:10px;top:110px;width:80px;height:40px' arcsize='.5' fillcolor='#00ff00' />" +
            "<v:line id='l' style='position:absolute;left:10px;top:160px;width:80px;height:40px' from='0,0' to='100,100' strokecolor='#ff00ff' strokeweight='3px' />" +
            "</body></html>";
        var (doc, root) = LayoutHarness.Parse(withNs);
        var bmp = LayoutHarness.Render(doc, root, images, loader);

        var rbox = LayoutHarness.BoxOf(root, doc.ElementDescendants().First(e => e.GetAttr("id") == "r"))!;
        var rectPixel = bmp.GetPixel((int)(rbox.ContentRect.Left + 40), (int)(rbox.ContentRect.Top + 20));
        Check.That(rectPixel.R > 200 && rectPixel.G < 80 && rectPixel.B < 80,
            "v:rect fills red", rectPixel.ToString());

        var obox = LayoutHarness.BoxOf(root, doc.ElementDescendants().First(e => e.GetAttr("id") == "o"))!;
        var ovalPixel = bmp.GetPixel((int)(obox.ContentRect.Left + 40), (int)(obox.ContentRect.Top + 20));
        Check.That(ovalPixel.B > 200 && ovalPixel.R < 80,
            "v:oval fills blue", ovalPixel.ToString());

        var qbox = LayoutHarness.BoxOf(root, doc.ElementDescendants().First(e => e.GetAttr("id") == "q"))!;
        var rrPixel = bmp.GetPixel((int)(qbox.ContentRect.Left + 40), (int)(qbox.ContentRect.Top + 20));
        Check.That(rrPixel.G > 200 && rrPixel.R < 80,
            "v:roundrect fills green", rrPixel.ToString());

        // No namespace -> the shapes render nothing (gate works).
        string withoutNs =
            "<html><body>" +
            "<v:rect id='r' style='position:absolute;left:10px;top:10px;width:80px;height:40px' fillcolor='#ff0000' />" +
            "</body></html>";
        var (doc2, root2) = LayoutHarness.Parse(withoutNs);
        var bmp2 = LayoutHarness.Render(doc2, root2, images, loader);
        var rbox2 = LayoutHarness.BoxOf(root2, doc2.ElementDescendants().First(e => e.GetAttr("id") == "r"))!;
        var noPixel = bmp2.GetPixel((int)(rbox2.ContentRect.Left + 40), (int)(rbox2.ContentRect.Top + 20));
        Check.That(noPixel.R < 80 && noPixel.G < 80 && noPixel.B < 80,
            "no xmlns:v -> no VML rendering", noPixel.ToString());

        Check.Done();
    }

''' + marker
s = s.replace(marker, test, 1)
open(P, 'w').write(s)
print("VmlShapesRenderWithNamespaceGate added")
