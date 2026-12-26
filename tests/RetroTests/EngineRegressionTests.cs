// The 55 pre-existing regression checks, ported verbatim from the console
// runner to xUnit facts (one fact per original Test* method).
using Retro96.Engine.Dom;
using Retro96.Engine.Html;
using Retro96.Engine.Js;
using Retro96.Engine.Network;
using Retro96.Engine.Css;
using Retro96.Engine.Layout;
using Retro96.Engine.Render;
using Retro96.Drawing;
using Retro96;

namespace RetroTests;

public class EngineRegressionTests
{
    [Fact]
    public void CssFiltersApplyAtPaintTime()
    {
        // IE5 CSS filters, each validated in its era-typical context:
        // alpha alone (fades), gray alone, invert alone. The alpha+color-
        // filter combination degrades by design (documented Skia limitation).
        var images = new ImageCache();
        var loader = new ResourceLoader(new CookieStore());

        Retro96.Drawing.Color RenderPixel(string html, string probeId)
        {
            var (doc, root) = LayoutHarness.Parse(html);
            var bmp = LayoutHarness.Render(doc, root, images, loader);
            var box = LayoutHarness.BoxOf(root, doc.ElementDescendants().First(e => e.GetAttr("id") == probeId))!;
            return bmp.GetPixel((int)(box.ContentRect.Left + 30), (int)(box.ContentRect.Top + 15));
        }

        string Div(string id, string extra, int top = 10) =>
            "<div id='" + id + "' style='position:absolute;left:10px;top:" + top +
            "px;width:60px;height:30px;background-color:#ff0000" + extra + "'></div>";

        var solid = RenderPixel("<html><body style='background-color:#ffffff'>" + Div("d", "") + "</body></html>", "d");
        Check.That(solid.R > 200 && solid.G < 60,
            "unfiltered control paints solid red", solid.ToString());

        var half = RenderPixel("<html><body style='background-color:#ffffff'>" +
            Div("d", ";filter:alpha(opacity=50)") + "</body></html>", "d");
        // 50% red over WHITE composites to (255,127,127): the zero channels
        // blend halfway while red stays saturated.
        Check.That(Math.Abs(half.G - 127) < 25 && Math.Abs(half.B - 127) < 25,
            "alpha(opacity=50) halves the painted opacity", "solid=" + solid + " half=" + half);

        var grayed = RenderPixel("<html><body style='background-color:#ffffff'>" +
            Div("d", ";filter:gray()") + "</body></html>", "d");
        Check.That(Math.Abs(grayed.R - grayed.B) < 30 && grayed.R < solid.R - 60,
            "gray() desaturates red to luma", "grayed=" + grayed);

        var inverted = RenderPixel("<html><body style='background-color:#ffffff'>" +
            Div("d", ";filter:invert()", 10) + "</body></html>", "d");
        Check.That(inverted.R < 60 && inverted.G > 190,
            "invert() negates the channels", inverted.ToString());

        Check.Done();
    }

    [Fact]
    public void BlendTransFadesAndCompletes()
    {
        // blendTrans/revealTrans (IE4/5): the transition property parses
        // (duration + kind), a running transition fades the subtree, and a
        // COMPLETED transition paints normally (headless single-frame
        // renders must never leave an element stuck faded).
        var images = new ImageCache();
        var loader = new ResourceLoader(new CookieStore());
        string html =
            "<html><body style='background-color:#ffffff'>" +
            "<div id='fade' style='position:absolute;left:10px;top:10px;width:60px;height:30px;background-color:#ff0000;transition:blendTrans(duration=2)'></div>" +
            "</body></html>";
        var (doc, root) = LayoutHarness.Parse(html);
        var bmp = LayoutHarness.Render(doc, root, images, loader);
        var box = LayoutHarness.BoxOf(root, doc.ElementDescendants().First(e => e.GetAttr("id") == "fade"))!;
        var midPixel = bmp.GetPixel((int)(box.ContentRect.Left + 30), (int)(box.ContentRect.Top + 15));

        // Diagnostic: what did the transition parse into?
        var diagStyle = doc.ElementDescendants().First(e => e.GetAttr("id") == "fade").Style;
        Check.That(diagStyle != null && Math.Abs(diagStyle!.TransitionDuration - 2f) < 0.01f,
            "DIAG transition parsed (duration=2)",
            diagStyle == null ? "NULL STYLE" : "dur=" + diagStyle.TransitionDuration +
            " reveal=" + diagStyle.TransitionIsReveal +
            " filters=" + diagStyle.Filters.Count);
        Check.That(doc.ActiveTransitions.Count > 0,
            "DIAG transition started", "count=" + doc.ActiveTransitions.Count);
        // First frame: the clock starts at 0 -> alpha ~0: the faded-out red
        // div composites to the WHITE page background beneath it.
        Check.That(midPixel.R > 200 && midPixel.G > 200 && midPixel.B > 200,
            "blendTrans starts the fade invisible (background shows through)",
            midPixel.ToString());

        // Parsing: duration 2s, blend kind (not reveal).
        var style = doc.ElementDescendants().First(e => e.GetAttr("id") == "fade").Style!;
        Check.That(Math.Abs(style.TransitionDuration - 2f) < 0.01f,
            "blendTrans(duration=2) parsed", style.TransitionDuration.ToString());
        Check.That(!style.TransitionIsReveal, "blend kind recorded");

        // Advance the clock past the duration and re-render: fully visible.
        doc.TickTransitions(3000);
        var bmp2 = LayoutHarness.Render(doc, root, images, loader);
        var donePixel = bmp2.GetPixel((int)(box.ContentRect.Left + 30), (int)(box.ContentRect.Top + 15));
        Check.That(donePixel.R > 200 && donePixel.G < 60,
            "completed transition paints fully visible", donePixel.ToString());

        // revealTrans parses with its kind flag.
        var (doc3, _) = LayoutHarness.Parse(
            "<html><body><div style='transition:revealTrans(duration=1,transition=12)'></div></body></html>");
        var s3 = doc3.ElementDescendants().First(e => e.TagName == "div").Style!;
        Check.That(s3.TransitionIsReveal && Math.Abs(s3.TransitionDuration - 1f) < 0.01f,
            "revealTrans(duration=1,transition=12) parsed");

        Check.Done();
    }

    [Fact]
    public void VmlShapesRenderWithNamespaceGate()
    {
        // VML (IE5): with xmlns:v declared, v:rect/v:oval/v:roundrect paint
        // their shapes; without it, nothing renders (era required the
        // namespace declaration for the behavior to activate).
        var images = new ImageCache();
        var loader = new ResourceLoader(new CookieStore());
        string withNs =
            "<html xmlns:v='urn:schemas-microsoft-com:vml'><body>" +
            "<v:rect id='r' style='position:absolute;left:10px;top:10px;width:80px;height:40px' fillcolor='#ff0000' />" +
            "<v:oval id='o' style='position:absolute;left:10px;top:60px;width:80px;height:40px' fillcolor='#0000ff' />" +
            "<v:roundrect id='q' style='position:absolute;left:10px;top:110px;width:80px;height:40px' arcsize='.5' fillcolor='#00ff00' />" +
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
        // White (255,255,255) = nothing painted: the era required the
        // namespace declaration for the behavior to activate at all.
        Check.That(noPixel.R > 200 && noPixel.G > 200 && noPixel.B > 200,
            "no xmlns:v -> no VML rendering (pixel stays white)", noPixel.ToString());

        Check.Done();
    }

    [Fact]
    public void InlineFloatsKeepTheirBoxAndOverflowContainerIncludesTheirHeight()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}#wrap{width:200px;overflow:hidden}" +
            "#float{float:left;width:50px;height:30px}</style></head><body>" +
            "<div id='wrap'><span id='float'>badge</span></div></body></html>", 400);
        var wrap = doc.ElementDescendants().First(e => e.GetAttr("id") == "wrap");
        var floated = doc.ElementDescendants().First(e => e.GetAttr("id") == "float");
        var wrapBox = LayoutHarness.BoxOf(root, wrap)!;
        var floatBox = LayoutHarness.BoxOf(root, floated)!;

        Check.That(floatBox.BoxType == BoxType.Block && floatBox.IsFloated,
            "a floated inline element becomes a real block-level float");
        Check.That(wrapBox.Height >= floatBox.BorderRect.Bottom - wrapBox.ContentRect.Top,
            "overflow:hidden establishes a formatting context that contains its float",
            $"wrapper={wrapBox.Height:0.#}, floatBottom={floatBox.BorderRect.Bottom:0.#}");
        Check.Done();
    }

    [Fact]
    public void InlineBlockAutoWidthShrinksToItsContents()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}#stamp{display:inline-block;" +
            "padding:4px;border:1px solid}</style></head><body>" +
            "<div style='width:400px'><span id='stamp'>TOUCH</span></div></body></html>", 400);
        var stamp = doc.ElementDescendants().First(e => e.GetAttr("id") == "stamp");
        var box = LayoutHarness.BoxOf(root, stamp)!;

        Check.That(box.Width > 0f && box.BorderRect.Width < 100f,
            "an auto-width inline-block shrink-fits instead of stretching across its containing block",
            $"content={box.Width:0.#}, border-box={box.BorderRect.Width:0.#}");
        Check.Done();
    }

    [Fact]
    public void ShrinkToFitIncludesAuthoredBlockChildWidthAndLetterSpacing()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}#float{float:left}" +
            "#badge{display:block;width:88px;height:20px}" +
            "#tracked{float:right;font:10px monospace;letter-spacing:4px}" +
            "</style></head><body><div id='float'><div id='badge'>BADGE</div></div>" +
            "<span id='tracked'>ABC DEF</span></body></html>", 300);
        LayoutBox Box(string id)
        {
            var element = doc.ElementDescendants().First(e => e.GetAttr("id") == id);
            return LayoutHarness.BoxOf(root, element)!;
        }

        var floatBox = Box("float");
        var badgeBox = Box("badge");
        var trackedBox = Box("tracked");
        var trackedStyle = doc.ElementDescendants().First(e =>
            e.GetAttr("id") == "tracked").Style!;
        float trackedTextWidth = InlineLayout.MeasureTextWidth("ABC DEF", trackedStyle);
        Check.That(floatBox.BorderRect.Width >= badgeBox.BorderRect.Width - 0.5f,
            "a shrink-to-fit float preserves the authored width of its block child",
            $"float={floatBox.BorderRect.Width:0.#}, badge={badgeBox.BorderRect.Width:0.#}");
        Check.That(trackedBox.BorderRect.Width >= trackedTextWidth - 0.5f,
            "a shrink-to-fit float reserves inherited letter-spacing",
            $"float={trackedBox.BorderRect.Width:0.#}, text={trackedTextWidth:0.#}");
        Check.Done();
    }

    [Fact]
    public void BodyOffsetParentIsNullAndElementOffsetParentChainTerminates()
    {
        var page = new PageHarness();
        page.LoadHtml(
            "<html><body><div id='plain'><span id='child'>X</span></div></body></html>");
        StyleResolver.Resolve(page.Document, 800);
        LayoutEngine.BuildLayoutTree(page.Document, 800, 600);

        Check.That(page.EvalString("document.body.offsetParent === null") == "true",
            "BODY has no offsetParent");
        Check.That(page.EvalString(
                "document.getElementById('child').offsetParent === document.body") == "true",
            "an unpositioned element uses BODY as its offsetParent");
        Check.Done();
    }

    [Fact]
    public void AbsoluteRightBottomAutoWidthShrinkFitsBeforeAnchoring()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}#cb{position:relative;width:200px;height:100px}" +
            "#hint{position:absolute;right:10px;bottom:5px;white-space:nowrap}</style></head>" +
            "<body><div id='cb'><div id='hint'>HINT</div></div></body></html>", 400);
        var cb = doc.ElementDescendants().First(e => e.GetAttr("id") == "cb");
        var hint = doc.ElementDescendants().First(e => e.GetAttr("id") == "hint");
        var cbBox = LayoutHarness.BoxOf(root, cb)!;
        var hintBox = LayoutHarness.BoxOf(root, hint)!;

        Check.That(Math.Abs(hintBox.BorderRect.Right - cbBox.ContentRect.Right + 10f) < 0.5f,
            "right anchoring uses the shrink-to-fit width of an auto-sized positioned box",
            $"hintRight={hintBox.BorderRect.Right:0.#}, cbRight={cbBox.ContentRect.Right:0.#}");
        Check.That(hintBox.BorderRect.Width < cbBox.Width,
            "an auto-width right-positioned box does not expand to the containing block");
        Check.Done();
    }

    [Fact]
    public void ReplacedButtonHonorsCssPercentageWidth()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}#host{width:200px}" +
            "#button{width:100%;padding:4px;border:1px solid}</style></head>" +
            "<body><div id='host'><button id='button'>Go</button></div></body></html>", 400);
        var button = doc.ElementDescendants().First(e => e.GetAttr("id") == "button");
        var box = LayoutHarness.BoxOf(root, button)!;

        Check.That(Math.Abs(box.Width - 200f) < 0.5f,
            "a replaced button resolves CSS percentage width against its inline containing block",
            $"button content width={box.Width:0.#}");
        Check.Done();
    }

    [Fact]
    public void CollapsedTableKeepsAuthoredHorizontalRowBorders()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>table{border-collapse:collapse}th{border-bottom:2px solid}" +
            "td{border-bottom:1px solid}</style></head><body><table><tr><th>Heading</th></tr>" +
            "<tr><td>First</td></tr><tr><td>Second</td></tr></table></body></html>");
        var cells = doc.ElementDescendants().Where(e => e.TagName is "th" or "td").ToList();
        var cellBoxes = cells.Select(e => LayoutHarness.BoxOf(root, e)!).ToList();

        Check.That(Math.Abs(cellBoxes[0].BorderBottom - 2f) < 0.5f &&
                   cellBoxes.Skip(1).All(b => Math.Abs(b.BorderBottom - 1f) < 0.5f),
            "collapsed borders retain the header separator and each authored row rule",
            string.Join(", ", cellBoxes.Select(b => b.BorderBottom.ToString("0.#"))));

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        var headerRule = bitmap.GetPixel(
            (int)(cellBoxes[0].BorderRect.Left + 10f),
            (int)(cellBoxes[0].BorderRect.Bottom - 1f));
        var rowRule = bitmap.GetPixel(
            (int)(cellBoxes[1].BorderRect.Left + 10f),
            (int)(cellBoxes[1].BorderRect.Bottom - 1f));
        Check.That(headerRule.R < 160 && headerRule.G < 160 && headerRule.B < 160 &&
                   rowRule.R < 160 && rowRule.G < 160 && rowRule.B < 160,
            "collapsed header and row borders are actually painted",
            $"header={headerRule}, row={rowRule}");
        Check.Done();
    }

    [Fact]
    public void FieldsetLegendStraddlesAndCutsTheTopBorder()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}#clip{overflow:hidden;background:#fff}" +
            "#gbForm{float:left;width:252px}fieldset{margin:0;padding:0;width:252px;background:#fff}" +
            "legend{font:italic 15px Georgia,serif;padding-bottom:8px}" +
            "</style></head><body><div id='clip'><form id='gbForm'><fieldset id='box'>" +
            "<legend>Sign the parchment</legend><div>First field</div></fieldset>" +
            "</form></div></body></html>");
        var fieldset = doc.ElementDescendants().First(e => e.TagName == "fieldset");
        var legend = doc.ElementDescendants().First(e => e.TagName == "legend");
        var clip = doc.ElementDescendants().First(e => e.GetAttr("id") == "clip");
        var fieldsetBox = LayoutHarness.BoxOf(root, fieldset)!;
        var legendBox = LayoutHarness.BoxOf(root, legend)!;
        var clipBox = LayoutHarness.BoxOf(root, clip)!;

        Check.That(legendBox.BorderRect.Top < fieldsetBox.BorderRect.Top &&
                   legendBox.BorderRect.Bottom > fieldsetBox.BorderRect.Top,
            "the legend is vertically centered across the fieldset's top border",
            $"legend={legendBox.BorderRect}, fieldset={fieldsetBox.BorderRect}");
        Check.That(legendBox.BorderRect.Top >= clipBox.Y + clipBox.BorderTop - 0.5f,
            "a clipped ancestor reserves room so the straddling legend is not cut off",
            $"legendTop={legendBox.BorderRect.Top:0.#}, clipTop={clipBox.Y + clipBox.BorderTop:0.#}");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        int gapX = (int)MathF.Floor(legendBox.BorderRect.Left + 2f);
        int borderY = (int)MathF.Floor(fieldsetBox.BorderRect.Top + 0.5f);
        var gapPixel = bitmap.GetPixel(gapX, borderY);
        Check.That(gapPixel.R > 220 && gapPixel.G > 220 && gapPixel.B > 220,
            "the fieldset's top border is interrupted under the legend",
            $"pixel=({gapPixel.R},{gapPixel.G},{gapPixel.B})");
        int legendInkAboveBorder = 0;
        for (int y = (int)MathF.Floor(legendBox.BorderRect.Top);
             y < (int)MathF.Ceiling(fieldsetBox.BorderRect.Top); y++)
            for (int x = (int)MathF.Floor(legendBox.BorderRect.Left);
                 x < (int)MathF.Ceiling(legendBox.BorderRect.Right); x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.R < 100 && pixel.G < 100 && pixel.B < 100)
                    legendInkAboveBorder++;
            }
        Check.That(legendInkAboveBorder > 0,
            "legend glyphs remain visible above the fieldset border",
            $"dark pixels above border={legendInkAboveBorder}, " +
            $"legend={legendBox.BorderRect}, fieldset={fieldsetBox.BorderRect}");
        Check.Done();
    }

    [Fact]
    public void NestedPercentageWidthTableDoesNotForceItsParentToViewportWidth()
    {
        string path = Path.Combine(TestPaths.Testdata, "theoldnet.html");
        var (doc, root) = LayoutHarness.Parse(File.ReadAllText(path), 800);
        var nested = doc.ElementDescendants().First(e =>
            e.TagName == "table" && e.GetAttr("width") == "100%");
        var nestedBox = LayoutHarness.BoxOf(root, nested)!;
        var parentCell = nested.Parent as DomElement;
        var parentCellBox = parentCell != null ? LayoutHarness.BoxOf(root, parentCell) : null;
        var containingTable = parentCell?.Parent?.Parent as DomElement;
        var containingTableBox = containingTable != null
            ? LayoutHarness.BoxOf(root, containingTable)
            : null;

        Check.That(parentCellBox != null && nestedBox.Width <= parentCellBox.Width + 1f,
            "the nested 100%-width table fits its containing cell",
            $"nested={nestedBox.Width:0.#}, cell={parentCellBox?.Width:0.#}");
        Check.That(containingTableBox != null && containingTableBox.Width < 800f,
            "percentage width does not make the auto-sized Old Net table fill the viewport",
            $"table={containingTableBox?.Width:0.#}");
        Check.Done();
    }

    [Fact]
    public void ScriptedScrollLeftMovesOverflowHiddenContents()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}#clip{position:relative;width:20px;height:20px;" +
            "overflow:hidden;background:#fff}#mark{position:absolute;left:25px;top:2px;" +
            "width:8px;height:8px;background:#00ff00}</style></head><body>" +
            "<div id='clip'><div id='mark'></div></div></body></html>");
        var clip = doc.ElementDescendants().First(e => e.GetAttr("id") == "clip");
        var clipBox = LayoutHarness.BoxOf(root, clip)!;
        var metrics = clipBox.GetOverflowScrollMetrics();
        Check.That(metrics.MaxScrollX > 0f, "the hidden-overflow content is horizontally scrollable");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        clipBox.ScrollOffsetX = metrics.MaxScrollX;
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        var mark = doc.ElementDescendants().First(e => e.GetAttr("id") == "mark");
        var markBox = LayoutHarness.BoxOf(root, mark)!;
        int sampleX = (int)(markBox.BorderRect.Left - clipBox.ScrollOffsetX + 2f);
        int sampleY = (int)(markBox.BorderRect.Top + 2f);
        var visiblePixel = bitmap.GetPixel(sampleX, sampleY);
        Check.That(visiblePixel.G > 200 && visiblePixel.R < 80,
            "the renderer translates content for script-driven overflow:hidden scrolling",
            visiblePixel.ToString());
        Check.Done();
    }

    [Fact]
    public void AuthoredButtonColorsAndFocusedInputBorderArePainted()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}button{width:150px;height:36px;" +
            "background:#123456;color:#fff;border:1px solid #00cc00}" +
            "#field{width:100px;height:24px;border:1px solid #000}" +
            "#field:focus{border:2px solid #ff0000}" +
            "#plain{width:100px;height:24px}</style></head><body>" +
            "<button id='button'>VISIBLE LABEL</button><input id='field'>" +
            "<input id='plain'><a id='focus-link' href='next.html'>focus link</a>" +
            "</body></html>");
        var button = doc.ElementDescendants().First(e => e.GetAttr("id") == "button");
        var field = doc.ElementDescendants().First(e => e.GetAttr("id") == "field");
        var plainField = doc.ElementDescendants().First(e => e.GetAttr("id") == "plain");
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());

        using var buttonBitmap = LayoutHarness.Render(doc, root, images, loader);
        var buttonBox = LayoutHarness.BoxOf(root, button)!;
        var facePixel = buttonBitmap.GetPixel(
            (int)buttonBox.BorderRect.Left + 3, (int)buttonBox.BorderRect.Top + 3);
        Check.That(facePixel == Color.FromArgb(0x12, 0x34, 0x56),
            "button uses its authored CSS background instead of the native gray face",
            facePixel.ToString());
        int lightLabelPixels = 0;
        for (int y = (int)buttonBox.BorderRect.Top + 2;
             y < buttonBox.BorderRect.Bottom - 2; y++)
            for (int x = (int)buttonBox.BorderRect.Left + 2;
                 x < buttonBox.BorderRect.Right - 2; x++)
            {
                var pixel = buttonBitmap.GetPixel(x, y);
                if (pixel.R > 220 && pixel.G > 220 && pixel.B > 220)
                    lightLabelPixels++;
            }
        Check.That(lightLabelPixels > 20,
            "button label uses its authored foreground color",
            $"light pixels={lightLabelPixels}");
        var buttonBorderPixel = buttonBitmap.GetPixel(
            (int)(buttonBox.BorderRect.Left + buttonBox.BorderRect.Width / 2f),
            (int)(buttonBox.BorderRect.Top + 0.5f));
        Check.That(buttonBorderPixel == Color.FromArgb(0x00, 0xCC, 0x00),
            "button keeps its authored border instead of painting the native bevel",
            buttonBorderPixel.ToString());

        doc.FocusedElement = field;
        StyleResolver.Resolve(doc, 800);
        root = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        using var focusedBitmap = LayoutHarness.Render(doc, root, images, loader);
        var focusedBox = LayoutHarness.BoxOf(root, field)!;
        var focusPixel = focusedBitmap.GetPixel(
            (int)(focusedBox.BorderRect.Left + focusedBox.BorderRect.Width / 2f),
            (int)(focusedBox.BorderRect.Top + 0.5f));
        Check.That(focusPixel.R > 200 && focusPixel.G < 140 && focusPixel.B < 140,
            "the CSS :focus border replaces the hard-coded focus ring",
            focusPixel.ToString());

        using var zoomedBitmap = new SkiaSharp.SKBitmap(1600, 1200);
        using (var zoomedCanvas = new SkiaSharp.SKCanvas(zoomedBitmap))
        {
            zoomedCanvas.Clear(SkiaSharp.SKColors.White);
            zoomedCanvas.Scale(2f, 2f);
            Renderer.PaintNativeControlBorders(zoomedCanvas, root,
                redrawAuthoredBorders: true);
        }
        var zoomedFocusPixel = zoomedBitmap.GetPixel(
            (int)(focusedBox.BorderRect.Left * 2f + focusedBox.BorderRect.Width),
            (int)(focusedBox.BorderRect.Top * 2f + 1f));
        Check.That(zoomedFocusPixel.Red > 200 && zoomedFocusPixel.Green < 140 &&
                   zoomedFocusPixel.Blue < 140,
            "authored field borders are redrawn as vectors during gesture zoom",
            zoomedFocusPixel.ToString());

        doc.FocusedElement = plainField;
        StyleResolver.Resolve(doc, 800);
        root = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        var plainBox = LayoutHarness.BoxOf(root, plainField)!;
        using var plainFocusBitmap = new SkiaSharp.SKBitmap(800, 600);
        using (var plainFocusCanvas = new SkiaSharp.SKCanvas(plainFocusBitmap))
        {
            plainFocusCanvas.Clear(SkiaSharp.SKColors.White);
            Renderer.PaintNativeControlBorders(plainFocusCanvas, root,
                focusedElement: plainField);
        }
        var defaultFocusPixel = plainFocusBitmap.GetPixel(
            (int)MathF.Floor(plainBox.BorderRect.Left - 1f),
            (int)MathF.Round(plainBox.BorderRect.Top + plainBox.BorderRect.Height / 2f));
        Check.That(defaultFocusPixel.Blue > defaultFocusPixel.Red + 40 &&
                   defaultFocusPixel.Blue > defaultFocusPixel.Green + 40,
            "an unstyled focused input retains the native blue focus outline",
            defaultFocusPixel.ToString());

        var focusLink = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "focus-link");
        doc.FocusedElement = focusLink;
        StyleResolver.Resolve(doc, 800);
        root = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        var renderer = new Renderer(LayoutHarness.Fonts, images, loader);
        using var linkFocusBitmap = renderer.Render(root, doc, LayoutHarness.Fonts,
            images, 800, 600, 0, 0, null, true, focusedElement: focusLink);
        var linkRect = LayoutHarness.BoxOf(root, focusLink)!.BorderRect;
        static int CountFocusRingPixels(Bitmap bitmap, RectangleF rect)
        {
            int count = 0;
            for (int y = Math.Max(0, (int)rect.Top - 5);
                 y < Math.Min(bitmap.Height, (int)rect.Bottom + 5); y++)
                for (int x = Math.Max(0, (int)rect.Left - 5);
                     x < Math.Min(bitmap.Width, (int)rect.Right + 5); x++)
                {
                    if (x >= rect.Left && x < rect.Right &&
                        y >= rect.Top && y < rect.Bottom)
                        continue;
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.B > 180 && pixel.B > pixel.R + 40 && pixel.B > pixel.G + 20)
                        count++;
                }
            return count;
        }

        int focusRingPixels = CountFocusRingPixels(linkFocusBitmap, linkRect);
        Check.That(focusRingPixels > 0,
            "a keyboard-focused link receives a visible browser focus ring",
            $"blue focus pixels={focusRingPixels}");

        using var pointerFocusBitmap = renderer.Render(root, doc, LayoutHarness.Fonts,
            images, 800, 600, 0, 0, null, true,
            focusedElement: focusLink, showFocusOutline: false);
        using var noFocusedElementBitmap = renderer.Render(root, doc, LayoutHarness.Fonts,
            images, 800, 600, 0, 0, null, true);
        int pointerFocusDifferences = 0;
        for (int y = 0; y < pointerFocusBitmap.Height; y++)
            for (int x = 0; x < pointerFocusBitmap.Width; x++)
                if (pointerFocusBitmap.GetPixel(x, y) != noFocusedElementBitmap.GetPixel(x, y))
                    pointerFocusDifferences++;
        Check.That(pointerFocusDifferences == 0,
            "pointer focus does not display the keyboard navigation ring",
            $"changed pixels={pointerFocusDifferences}");
        Check.Done();
    }

    [Fact]
    public void OverflowHiddenClipsReplacedFormControls()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}#clip{width:120px;height:30px;" +
            "overflow:hidden;background:#fff}#field{position:relative;top:18px;" +
            "width:90px;height:20px;background:#00ff00;border:2px solid #ff0000}" +
            "</style></head><body><div id='clip'><input id='field'></div></body></html>");
        var clip = doc.ElementDescendants().First(e => e.GetAttr("id") == "clip");
        var field = doc.ElementDescendants().First(e => e.GetAttr("id") == "field");
        var clipBox = LayoutHarness.BoxOf(root, clip)!;
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        int x = (int)clipBox.ContentRect.Left + 4;
        int y = (int)clipBox.ContentRect.Bottom + 4;
        var outsidePixel = bitmap.GetPixel(x, y);
        Check.That(outsidePixel == Color.White,
            "a control extending below an overflow:hidden parent is clipped",
            $"pixel=({outsidePixel.R},{outsidePixel.G},{outsidePixel.B}), " +
            $"control={LayoutHarness.BoxOf(root, field)!.BorderRect}, clip={clipBox.ContentRect}");
        Check.Done();
    }

    [Fact]
    public void FormControlsRemainBelowTheirLabelsAndBeforeFollowingNotes()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}fieldset{width:280px}" +
            "label{display:block;margin:12px 0 4px}input,textarea{width:180px;" +
            "padding:6px;border:1px solid}textarea{height:60px}" +
            "</style></head><body><fieldset>" +
            "<legend>Guestbook</legend><label id='name-label'>NAME</label>" +
            "<input id='name'><label id='message-label'>MESSAGE</label>" +
            "<textarea id='message'></textarea><button id='submit'>SIGN</button>" +
            "<div id='note'>FORM NOTE</div></fieldset></body></html>");
        LayoutBox Box(string id)
        {
            var element = doc.ElementDescendants().First(e => e.GetAttr("id") == id);
            return LayoutHarness.BoxOf(root, element)!;
        }

        var nameLabel = Box("name-label");
        var name = Box("name");
        var messageLabel = Box("message-label");
        var message = Box("message");
        var submit = Box("submit");
        var note = Box("note");
        Check.That(name.BorderRect.Top >= nameLabel.BorderRect.Bottom - 0.5f,
            "the name input begins below its label",
            $"label={nameLabel.BorderRect}, input={name.BorderRect}");
        Check.That(message.BorderRect.Top >= messageLabel.BorderRect.Bottom - 0.5f,
            "the message textarea begins below its label",
            $"label={messageLabel.BorderRect}, textarea={message.BorderRect}");
        Check.That(note.BorderRect.Top >= submit.BorderRect.Bottom - 0.5f,
            "the note begins below the submit button",
            $"button={submit.BorderRect}, note={note.BorderRect}");
        Check.Done();
    }

    [Fact]
    public void DocumentCookiesPersistAcrossPageReloads()
    {
        const string url = "http://retro96.test/1999.html";
        var cookies = new CookieStore();
        var firstLoad = new PageHarness();
        firstLoad.LoadHtml(
            "<html><body><script>" +
            "var expiry=new Date();expiry.setTime(expiry.getTime()+86400000);" +
            "document.cookie='strictly_gb=Alice%1FHello%1FToday; expires='+" +
            "expiry.toGMTString()+'; path=/';" +
            "</script></body></html>", url, cookieStore: cookies);

        var reload = new PageHarness();
        reload.LoadHtml(
            "<html><body><script>window.loadedCookie=document.cookie;</script></body></html>",
            url, cookieStore: cookies);

        Check.That(reload.EvalString("window.loadedCookie")
                .Contains("strictly_gb=Alice%1FHello%1FToday", StringComparison.Ordinal),
            "the guestbook cookie remains available after a page reload",
            reload.EvalString("window.loadedCookie"));
        Check.Done();
    }

    [Fact]
    public void FileUrlCookiesPersistButAreScopedToTheSameFile()
    {
        var cookies = new CookieStore();
        var page = ParsedUrl.Parse("file:///C:/web/1999.html");
        var otherPage = ParsedUrl.Parse("file:///C:/web/other.html");
        cookies.Set("strictly_gb=Alice%1FHello%1FToday; path=/", page);

        Check.That(cookies.Get(page).Contains(
                "strictly_gb=Alice%1FHello%1FToday", StringComparison.Ordinal),
            "a file page can read its own guestbook cookie after reload",
            cookies.Get(page));
        Check.That(!cookies.Get(otherPage).Contains(
                "strictly_gb=", StringComparison.Ordinal),
            "a file page's cookie is not exposed to a different local file",
            cookies.Get(otherPage));
        Check.Done();
    }

    [Fact]
    public void CssPercentageWidthSetsContentWidthBeforePaddingAndBorder()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>html,body{margin:0;padding:0}" +
            "body{width:400px}#target{width:50%;padding:10px;border:2px solid}</style></head>" +
            "<body><div id='target'></div></body></html>", 400);
        var target = doc.ElementDescendants().First(e => e.GetAttr("id") == "target");
        var box = LayoutHarness.BoxOf(root, target)!;

        Check.That(Math.Abs(box.Width - 200f) < 0.5f &&
                   Math.Abs(box.BorderRect.Width - 224f) < 0.5f,
            "CSS percentage width sizes the content box, with padding and borders added outside it",
            $"content={box.Width:0.#}, border-box={box.BorderRect.Width:0.#}");
        Check.Done();
    }

    [Fact]
    public void ParagraphsStayBlockLevelAndBoldInlineTextPaintsBold()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>.bold-link { font-weight: bold; }</style></head><body><p id='first'>MMMMMM " +
            "<b id='bold'>MMMMMM</b> " +
            "<a href='#' id='plain-link'>MMMMMM</a> " +
            "<a href='#' id='link'><b id='bold-link'>MMMMMM</b></a> " +
            "<a href='#' class='bold-link' id='css-bold-link'>MMMMMM</a></p>" +
            "<p id='second'>Following paragraph</p></body></html>");
        var first = doc.ElementDescendants().First(e => e.GetAttr("id") == "first");
        var second = doc.ElementDescendants().First(e => e.GetAttr("id") == "second");
        var bold = doc.ElementDescendants().First(e => e.GetAttr("id") == "bold");
        var plainLink = doc.ElementDescendants().First(e => e.GetAttr("id") == "plain-link");
        var boldLink = doc.ElementDescendants().First(e => e.GetAttr("id") == "bold-link");
        var cssBoldLink = doc.ElementDescendants().First(e => e.GetAttr("id") == "css-bold-link");
        var plainText = root.Descendants().First(b => b.Element?.TagName == "p" &&
            b.TextRun?.Contains("MMMMMM") == true);
        var boldText = root.Descendants().First(b => b.Element == bold &&
            b.TextRun?.Contains("MMMMMM") == true);
        var plainLinkText = root.Descendants().First(b => b.Element == plainLink &&
            b.TextRun?.Contains("MMMMMM") == true);
        var boldLinkText = root.Descendants().First(b => b.Element == boldLink &&
            b.TextRun?.Contains("MMMMMM") == true);
        var cssBoldLinkText = root.Descendants().First(b => b.Element == cssBoldLink &&
            b.TextRun?.Contains("MMMMMM") == true);

        Check.That(first.Style?.Display == DisplayValue.Block &&
                   LayoutHarness.BoxOf(root, first)?.BoxType == BoxType.Block,
            "paragraph has a block-level layout box");
        Check.That(LayoutHarness.BoxOf(root, second)!.Y >=
                   LayoutHarness.BoxOf(root, first)!.BorderRect.Bottom,
            "following paragraph starts after the first paragraph");
        Check.That(bold.Style?.FontWeight >= FontWeightValue.Bold &&
                   boldText.Element?.Style?.FontWeight >= FontWeightValue.Bold,
            "B text keeps its bold computed style");
        Check.That(boldLink.Style?.FontWeight >= FontWeightValue.Bold &&
                   boldLinkText.Element?.Style?.FontWeight >= FontWeightValue.Bold,
            "bold text inside a link keeps its bold computed style");
        Check.That(cssBoldLink.Style?.FontWeight >= FontWeightValue.Bold,
            "author CSS bold weight applies to the link itself");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        static int CountInk(Retro96.Drawing.Bitmap bitmap, LayoutBox box)
        {
            int count = 0;
            int left = Math.Max(0, (int)MathF.Floor(box.X));
            int top = Math.Max(0, (int)MathF.Floor(box.Y));
            int right = Math.Min(bitmap.Width, (int)MathF.Ceiling(box.X + box.Width));
            int bottom = Math.Min(bitmap.Height, (int)MathF.Ceiling(box.Y + box.Height));
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.A > 0 && (pixel.R < 220 || pixel.G < 220 || pixel.B < 220))
                        count++;
                }
            return count;
        }

        int plainInk = CountInk(bitmap, plainText);
        Check.That(CountInk(bitmap, boldText) > plainInk,
            "B text paints heavier than the same regular text",
            $"regular={plainInk}, bold={CountInk(bitmap, boldText)}");
        int plainLinkInk = CountInk(bitmap, plainLinkText);
        Check.That(CountInk(bitmap, boldLinkText) > plainLinkInk,
            "bold linked text paints heavier than regular linked text",
            $"plain-link={plainLinkInk}, bold-link={CountInk(bitmap, boldLinkText)}");
        Check.That(CountInk(bitmap, cssBoldLinkText) > plainLinkInk,
            "CSS-bold link text paints heavier than regular linked text",
            $"plain-link={plainLinkInk}, css-bold-link={CountInk(bitmap, cssBoldLinkText)}");
        Check.Done();
    }

    [Fact]
    public void ZeroMarginLineHeightOneHeadingFlowsAtItsBorderBottom()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "body { margin: 0; } h1 { margin: 0; line-height: 1; }" +
            "</style></head><body><h1 id='heading'>Heading</h1>" +
            "<div id='after'>Following content</div></body></html>");
        var heading = doc.ElementDescendants().First(e => e.GetAttr("id") == "heading");
        var following = doc.ElementDescendants().First(e => e.GetAttr("id") == "after");

        Check.That(heading.Box != null, "heading has a layout box");
        Check.That(following.Box != null, "following block has a layout box");
        if (heading.Box != null && following.Box != null)
        {
            Check.That(Math.Abs(following.Box.Y - heading.Box.BorderRect.Bottom) < 0.1f,
                "zero-margin following block starts at the heading border-box bottom",
                $"heading bottom={heading.Box.BorderRect.Bottom}, following y={following.Box.Y}");
        }
        Check.Done();
    }

    [Fact]
    public void FocusRulesResolveAndRevertForFieldsAndLinks()
    {
        var (doc, _) = LayoutHarness.Parse(
            "<html><head><style>" +
            "input, a { background-color:#FFFFEE; } " +
            "input:focus { background-color:#FFFFCC; } " +
            "a:focus { color:#CC0000; }" +
            "</style></head><body><input id='field'><a id='link' href='#'>link</a></body></html>");
        var field = doc.ElementDescendants().First(e => e.GetAttr("id") == "field");
        var link = doc.ElementDescendants().First(e => e.GetAttr("id") == "link");

        doc.FocusedElement = field;
        StyleResolver.Resolve(doc, 800);
        Check.That(field.Style?.BackgroundColor == Color.FromArgb(0xFF, 0xFF, 0xCC),
            "focused field receives its focus background");
        doc.FocusedElement = null;
        StyleResolver.Resolve(doc, 800);
        Check.That(field.Style?.BackgroundColor == Color.FromArgb(0xFF, 0xFF, 0xEE),
            "blurred field returns to its ordinary background");

        doc.FocusedElement = link;
        StyleResolver.Resolve(doc, 800);
        Check.That(link.Style?.Color == Color.FromArgb(0xCC, 0x00, 0x00),
            "anchor :focus rule uses the focused element");
        doc.FocusedElement = null;
        StyleResolver.Resolve(doc, 800);
        Check.That(link.Style?.Color != Color.FromArgb(0xCC, 0x00, 0x00),
            "anchor :focus rule stops matching after blur");
        Check.Done();
    }

    [Fact]
    public void FirstLineAndGeneratedBeforeUseTheirPseudoStyles()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "h2 { color:#003366; } h2:before { content:'> '; color:#CC6600; } " +
            "p:first-line { font-weight:bold; }" +
            "</style></head><body><h2>Heading</h2><p>Good evening and welcome to the page.</p></body></html>");
        var heading = doc.ElementDescendants().First(e => e.TagName == "h2");
        var paragraph = doc.ElementDescendants().First(e => e.TagName == "p");
        var marker = LayoutHarness.TextBoxContaining(root, ">");
        var firstWord = LayoutHarness.TextBoxContaining(root, "Good");

        Check.That(heading.Style?.GeneratedBefore?.Color == Color.FromArgb(0xCC, 0x66, 0x00),
            "h2:before computes the authored orange color",
            heading.Style?.GeneratedBefore?.Color.ToString() ?? "(missing)");
        Check.That(marker?.StyleOverride?.Color == Color.FromArgb(0xCC, 0x66, 0x00),
            "generated marker retains its own color",
            marker?.StyleOverride?.Color.ToString() ?? "(missing)");
        Check.That(paragraph.Style?.FirstLineStyle?.FontWeight == FontWeightValue.Bold,
            "p:first-line computes a bold first-line style");
        Check.That(firstWord?.StyleOverride?.FontWeight == FontWeightValue.Bold,
            "first rendered word receives the first-line style",
            firstWord?.StyleOverride?.FontWeight.ToString() ?? "(missing)");
        Check.Done();
    }

    [Fact]
    public void FirstLetterStylesGeneratedBeforeContentOnceAndAfterKeepsBaseSize()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            ".sample{width:300px;font-size:16px}" +
            ".sample::before{content:'>> ';color:green;font-weight:bold}" +
            ".sample::first-letter{font-size:300%;color:blue;float:left;margin-right:10px;line-height:1}" +
            ".sample::after{content:' <<';color:purple;font-weight:bold}" +
            "</style></head><body><div id='sample' class='sample'>" +
            "The first letter should be styled; later text should remain normal.</div></body></html>");
        var sample = doc.ElementDescendants().First(element => element.GetAttr("id") == "sample");
        var generatedBefore = sample.Style!.GeneratedBefore!;
        var generatedAfter = sample.Style.GeneratedAfter!;
        var firstLetter = root.Descendants().First(box =>
            box.Element == sample && box.TextRun == ">" &&
            box.StyleOverride == sample.Style.FirstLetterStyle);
        var remainingBefore = root.Descendants().First(box =>
            box.Element == sample && box.TextRun == ">" &&
            box.StyleOverride == generatedBefore);
        var firstBodyWord = root.Descendants().First(box =>
            box.Element == sample && box.TextRun == "The");
        var afterText = root.Descendants().First(box =>
            box.Element == sample && box.TextRun == "<<" &&
            box.StyleOverride == generatedAfter);

        Check.That(firstLetter.IsFloated && firstLetter.Width > firstBodyWord.Width &&
                   firstLetter.StyleOverride?.Color == Color.Blue,
            "the generated first character receives the large blue first-letter style",
            $"float={firstLetter.IsFloated}, size={firstLetter.Width:0.#}, " +
            $"normal word width={firstBodyWord.Width:0.#}, color={firstLetter.StyleOverride?.Color}");
        Check.That(remainingBefore.StyleOverride?.Color == Color.Green &&
                   firstBodyWord.StyleOverride == null,
            "remaining generated-before content stays green and the real first word stays normal",
            $"before color={remainingBefore.StyleOverride?.Color}, " +
            $"body override={firstBodyWord.StyleOverride?.FontSize}");
        Check.That(afterText.StyleOverride?.FontSize == sample.Style.FontSize &&
                   afterText.StyleOverride?.FontWeight == FontWeightValue.Bold &&
                   afterText.StyleOverride?.Color == Color.FromArgb(0x80, 0x00, 0x80),
            "generated-after text remains bold purple at the element's normal font size",
            $"after size={afterText.StyleOverride?.FontSize}, base size={sample.Style.FontSize}");
        Check.Done();
    }

    [Fact]
    public void FirstLineStyleAppliesToParagraphsInsideTableCells()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>p:first-line { font-weight:bold; } " +
            "a:link { color:#123456; } .normal { font-weight:normal; }</style></head>" +
            "<body><table><tr><td><p>Check out the <a href='#'>About Me</a> section " +
            "<a class='normal' href='#'>normal</a></p></td></tr></table></body></html>");
        var paragraph = doc.ElementDescendants().First(e => e.TagName == "p");
        var firstWord = LayoutHarness.TextBoxContaining(root, "Check");
        var link = doc.ElementDescendants().First(e =>
            e.TagName == "a" && e.GetAttr("class") == null);
        var linkText = LayoutHarness.TextBoxContaining(root, "About");
        var normalText = LayoutHarness.TextBoxContaining(root, "normal");

        Check.That(paragraph.Style?.FirstLineStyle?.FontWeight == FontWeightValue.Bold,
            "table paragraph computes a bold first-line style");
        Check.That(firstWord?.StyleOverride?.FontWeight == FontWeightValue.Bold,
            "table paragraph first rendered word receives the first-line style",
            firstWord?.StyleOverride?.FontWeight.ToString() ?? "(missing)");
        Check.That(linkText?.StyleOverride?.FontWeight == FontWeightValue.Bold,
            "About Me link's first word inherits the pseudo-element weight",
            linkText?.StyleOverride?.FontWeight.ToString() ?? "(missing)");
        Check.That(linkText?.StyleOverride?.Color == link.Style?.Color,
            "first-line styling preserves the link's own color",
            linkText?.StyleOverride?.Color.ToString() ?? "(missing)");
        Check.That(normalText?.StyleOverride == null &&
                   normalText?.Element?.Style?.FontWeight == FontWeightValue.Normal,
            "an inline element's explicit normal weight remains authoritative",
            normalText?.Element?.Style?.FontWeight.ToString() ?? "(missing)");
        Check.Done();
    }

    [Fact]
    public void InlineMarginsAndInlineBlockChildrenParticipateInLayout()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>.spaced { margin-right:15px; } " +
            ".box { display:inline-block; width:120px; height:40px; }</style></head>" +
            "<body><p><span class='spaced'>one</span><span id='next'>two</span> " +
            "<span id='ib' class='box'>Inline-Block</span></p></body></html>");
        var first = LayoutHarness.TextBoxContaining(root, "one");
        var second = LayoutHarness.TextBoxContaining(root, "two");
        var inlineBlock = doc.ElementDescendants().First(e => e.GetAttr("id") == "ib");
        var inlineBlockBox = LayoutHarness.BoxOf(root, inlineBlock);
        var inlineBlockText = LayoutHarness.TextBoxContaining(root, "Inline-Block");

        Check.That(first != null && second != null &&
                   second.X - first.BorderRect.Right >= 14f,
            "inline margin-right contributes to the following text position",
            $"gap={second?.X - first?.BorderRect.Right:0.#}");
        Check.That(inlineBlockBox?.BoxType == BoxType.InlineBlock &&
                   inlineBlockText?.Width > 0f && inlineBlockText.Height > 0f &&
                   inlineBlockText.X >= inlineBlockBox.ContentRect.Left &&
                   inlineBlockText.Y >= inlineBlockBox.ContentRect.Top &&
                   inlineBlockText.BorderRect.Right <= inlineBlockBox.ContentRect.Right + 1f &&
                   inlineBlockText.BorderRect.Bottom <= inlineBlockBox.ContentRect.Bottom + 1f,
            "inline-block child text is laid out inside its atomic box",
            $"box={inlineBlockBox?.ContentRect}, text={inlineBlockText?.BorderRect}");
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        int textPixels = 0;
        if (inlineBlockBox != null)
        {
            var content = inlineBlockBox.ContentRect;
            for (int y = (int)content.Top; y < (int)content.Bottom; y++)
                for (int x = (int)content.Left; x < (int)content.Right; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.R < 100 && pixel.G < 100 && pixel.B < 100)
                        textPixels++;
                }
        }
        Check.That(textPixels > 20,
            "inline-block child text is actually painted",
            $"dark content pixels={textPixels}, color={inlineBlockText?.Element?.Style?.Color}");
        Check.Done();
    }

    [Fact]
    public void InlineListItemMarginsSeparateNestedLinks()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>#nav li{display:inline;margin-right:15px}</style></head>" +
            "<body><ul id='nav'><li><a>Overview</a></li><li><a>Data Table</a></li>" +
            "<li><a>Notes</a></li></ul></body></html>");
        var overview = LayoutHarness.TextBoxContaining(root, "Overview");
        var data = LayoutHarness.TextBoxContaining(root, "Data");
        var table = LayoutHarness.TextBoxContaining(root, "Table");
        var notes = LayoutHarness.TextBoxContaining(root, "Notes");

        Check.That(overview != null && data != null &&
                   data.X - overview.BorderRect.Right >= 14f,
            "inline list-item margin-right separates nested link text",
            $"gap={data?.X - overview?.BorderRect.Right:0.#}");
        Check.That(table != null && notes != null &&
                   notes.X - table.BorderRect.Right >= 14f,
            "inline list-item margin-right separates each adjacent link",
            $"gap={notes?.X - table?.BorderRect.Right:0.#}");
        Check.Done();
    }

    [Fact]
    public void InlineBackgroundIncludesPaddingAndPaddingAffectsFollowingContent()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}.green{display:inline;" +
            "background:#ccffcc;padding:15px}</style></head><body>" +
            "<span id='green' class='green'>Inline 1</span>" +
            "<span id='next'>Next</span></body></html>");
        var green = doc.ElementDescendants().First(element => element.GetAttr("id") == "green");
        var greenFragments = root.Descendants()
            .Where(box => ReferenceEquals(box.Element, green) && !string.IsNullOrEmpty(box.TextRun))
            .ToList();
        var firstWord = greenFragments.First(box => box.TextRun == "Inline");
        var lastWord = greenFragments.Last(box => box.TextRun == "1");
        var nextWord = LayoutHarness.TextBoxContaining(root, "Next")!;

        Check.That(firstWord.PaddingLeft == 15f && lastWord.PaddingRight == 15f &&
                   greenFragments.All(box => box.PaddingTop == 15f && box.PaddingBottom == 15f),
            "inline padding is applied to the outer and vertical fragment edges",
            $"first={firstWord.PaddingLeft}, last={lastWord.PaddingRight}, " +
            $"vertical={greenFragments.First().PaddingTop}/{greenFragments.First().PaddingBottom}");
        Check.That(nextWord.X >= lastWord.BorderRect.Right,
            "inline horizontal padding advances the following inline content",
            $"last inline right={lastWord.BorderRect.Right:0.#}, next x={nextWord.X:0.#}");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        int sampleX = Math.Max(0, (int)MathF.Floor(firstWord.X + 2f));
        int sampleY = Math.Max(0, (int)MathF.Floor(firstWord.ContentRect.Y + firstWord.Height / 2f));
        var paddingPixel = bitmap.GetPixel(sampleX, sampleY);
        Check.That(paddingPixel.G > 240 && paddingPixel.R > 180 && paddingPixel.B > 180,
            "the inline background paints through its leading padding",
            $"pixel={paddingPixel} at ({sampleX},{sampleY})");
        Check.Done();
    }

    [Fact]
    public void InlineBlockTextInsideTableCellsIsLaidOutAndPainted()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "body{margin:0}.badge{display:inline-block;width:88px;height:31px;" +
            "border:1px solid black;background:white;color:black;" +
            "font:10px Arial;line-height:10px}" +
            "</style></head><body><table><tr><td>" +
            "<div id='first' class='badge'><b>NETSCAPE</b><br>NAVIGATOR<br>4.0 GOLD</div>" +
            "<div id='second' class='badge'><b>MADE WITH</b><br>NOTEPAD<br>HTML 4.0</div>" +
            "</td></tr></table></body></html>");
        var first = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "first"));
        var second = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "second"));
        var firstLine = LayoutHarness.TextBoxContaining(root, "NETSCAPE");
        var secondLine = LayoutHarness.TextBoxContaining(root, "NAVIGATOR");
        var thirdLine = LayoutHarness.TextBoxContaining(root, "4.0");
        var thirdLineEnd = LayoutHarness.TextBoxContaining(root, "GOLD");

        Check.That(first?.BoxType == BoxType.InlineBlock &&
                   second?.BoxType == BoxType.InlineBlock &&
                   Math.Abs(first.Y - second.Y) < 1f &&
                   second.X - first.X >= 88f,
            "two badge inline-blocks sit side by side in the table cell",
            $"first={first?.BorderRect}, second={second?.BorderRect}");
        Check.That(first != null && firstLine != null && secondLine != null &&
                   thirdLine != null &&
                   firstLine.Y >= first.ContentRect.Top &&
                   secondLine.Y > firstLine.Y &&
                   thirdLine.Y > secondLine.Y &&
                   thirdLineEnd != null &&
                   Math.Abs(thirdLineEnd.Y - thirdLine.Y) < 1f &&
                   thirdLine.BorderRect.Bottom <= first.ContentRect.Bottom + 1f,
            "each badge text line is laid out inside its inline-block",
            $"badge={first?.ContentRect}, lines={firstLine?.BorderRect};" +
            $"{secondLine?.BorderRect};{thirdLine?.BorderRect}");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        var renderer = new Renderer(LayoutHarness.Fonts, images, loader);
        using var bitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(320, 100, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using var canvas = new SkiaSharp.SKCanvas(bitmap);
        float scrollY = Math.Max(0f, (first?.Y ?? 0f) - 10f);
        renderer.RenderToCanvas(canvas, root, doc, LayoutHarness.Fonts, images,
            320, 100, 0, scrollY, null, true);
        canvas.Flush();

        int inkPixels = 0;
        if (first != null)
        {
            int left = Math.Max(0, (int)MathF.Floor(first.ContentRect.Left));
            int right = Math.Min(bitmap.Width, (int)MathF.Ceiling(first.ContentRect.Right));
            int top = Math.Max(0, (int)MathF.Floor(first.ContentRect.Top - scrollY));
            int bottom = Math.Min(bitmap.Height,
                (int)MathF.Ceiling(first.ContentRect.Bottom - scrollY));
            for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.Red < 100 && pixel.Green < 100 && pixel.Blue < 100)
                    inkPixels++;
            }
        }
        Check.That(inkPixels > 20,
            "badge text produces visible ink in the scrolled viewport",
            $"dark content pixels={inkPixels}");
        Check.Done();
    }

    [Fact]
    public void CssPreWhiteSpacePreservesSourceSpacesAndLineBreaks()
    {
        const string content = "  first\tline\n second  ";
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><div id='pre' style='white-space:pre'>" +
            content + "</div></body></html>");
        var pre = doc.ElementDescendants().First(element => element.GetAttr("id") == "pre");
        var text = pre.Children.OfType<DomText>().Single();
        var lines = root.Descendants()
            .Where(box => box.Element == pre && !string.IsNullOrEmpty(box.TextRun))
            .ToArray();

        Check.That(text.Data == content,
            "parser preserves whitespace until CSS white-space is resolved",
            $"parsed='{text.Data.Replace("\n", "\\n").Replace("\t", "\\t")}'");
        Check.That(lines.Any(line => line.TextRun!.Contains("first")) &&
                   lines.Any(line => line.TextRun!.Contains("second")) &&
                   lines.Select(line => line.Y).Distinct().Count() >= 2 &&
                   lines.Where(line => line.TextRun!.Contains("second"))
                       .Min(line => line.Y) > lines.Where(line => line.TextRun!.Contains("first"))
                       .Max(line => line.Y),
            "white-space:pre lays out source lines on separate rows",
            string.Join("; ", lines.Select(line => $"'{line.TextRun}'@{line.Y:0.#}")));
        Check.Done();
    }

    [Fact]
    public void CssNowrapWorksForClassInlineStyleAndInheritance()
    {
        const string content = "one two three four";
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            ".nowrap{white-space:nowrap} .narrow{width:35px}" +
            "</style></head><body>" +
            "<div id='class' class='nowrap narrow'>" + content + "</div>" +
            "<div id='inline' class='narrow' style='white-space:nowrap'>" +
            content + "</div>" +
            "<div id='parent' class='narrow' style='white-space:nowrap'>" +
            "<span id='inherited'>" + content + "</span></div>" +
            "<div id='normal' class='narrow'>" + content + "</div>" +
            "</body></html>");

        DomElement Element(string id) =>
            doc.ElementDescendants().First(element => element.GetAttr("id") == id);
        float[] TextLineYs(DomElement element) =>
            root.Descendants()
                .Where(box => box.Element == element && !string.IsNullOrEmpty(box.TextRun))
                .Select(box => box.Y)
                .Distinct()
                .ToArray();

        var classLines = TextLineYs(Element("class"));
        var inlineLines = TextLineYs(Element("inline"));
        var inheritedLines = TextLineYs(Element("inherited"));
        var normalLines = TextLineYs(Element("normal"));

        Check.That(classLines.Length == 1 && inlineLines.Length == 1 &&
                   inheritedLines.Length == 1,
            "nowrap prevents wrapping from class, inline style, and inheritance",
            $"class={classLines.Length}, inline={inlineLines.Length}, " +
            $"inherited={inheritedLines.Length}");
        Check.That(normalLines.Length > 1,
            "same narrow content wraps without white-space:nowrap",
            $"normal lines={normalLines.Length}");
        Check.Done();
    }

    [Fact]
    public void BodyBackgroundImageTilesFromCanvasOriginAndBrokenImageUsesColorFallback()
    {
        byte[] bmp = new byte[62];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), 24);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), 8);
        bmp[54] = 0; bmp[55] = 0; bmp[56] = 255;
        bmp[57] = 255; bmp[58] = 0; bmp[59] = 0;
        string pattern = Convert.ToBase64String(bmp);
        var (patternDoc, patternRoot) = LayoutHarness.Parse(
            "<html><head><style>body{margin:9px;background-repeat:repeat;" +
            $"background-image:url(data:image/bmp;base64,{pattern})" +
            "}</style></head><body></body></html>", 32);
        using var patternImages = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        var patternRenderer = new Renderer(LayoutHarness.Fonts, patternImages, loader);
        using var patternBitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(32, 32, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using (var canvas = new SkiaSharp.SKCanvas(patternBitmap))
        {
            patternRenderer.RenderToCanvas(canvas, patternRoot, patternDoc,
                LayoutHarness.Fonts, patternImages, 32, 32, 0, 0, null, true);
            canvas.Flush();
        }
        var originPixel = patternBitmap.GetPixel(0, 0);
        var marginPixel = patternBitmap.GetPixel(9, 0);
        Check.That(originPixel.Red > 200 && originPixel.Blue < 50 &&
                   marginPixel.Blue > 200 && marginPixel.Red < 50,
            "body background tiles continue from canvas origin across the body margin",
            $"origin={originPixel}, at body margin={marginPixel}");

        const string malformed = "data:image/png;base64,not-valid";
        var (fallbackDoc, fallbackRoot) = LayoutHarness.Parse(
            "<html><head><style>" +
            "body{margin:9px;background-color:#008080;" +
            $"background-image:url('{malformed}')" +
            "}</style></head><body></body></html>", 32);
        using var fallbackImages = new ImageCache { CookieStore = new CookieStore() };
        var fallbackRenderer = new Renderer(LayoutHarness.Fonts, fallbackImages, loader);
        using var fallbackBitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(32, 32, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using (var canvas = new SkiaSharp.SKCanvas(fallbackBitmap))
        {
            fallbackRenderer.RenderToCanvas(canvas, fallbackRoot, fallbackDoc,
                LayoutHarness.Fonts, fallbackImages, 32, 32, 0, 0, null, true);
            canvas.Flush();
        }
        var fallbackBody = fallbackDoc.ElementDescendants()
            .First(element => element.TagName == "body");
        string backgroundUrl = fallbackBody.Style!.BackgroundImage!;
        backgroundUrl = backgroundUrl[(backgroundUrl.IndexOf('(') + 1)..]
            .TrimEnd(')').Trim('\'', '"');
        string absoluteUrl = ImageCache.ResolveUrl(backgroundUrl,
            fallbackDoc.BaseUrl?.ToAbsolute());
        var fallbackPixel = fallbackBitmap.GetPixel(0, 0);
        var fallbackMarginPixel = fallbackBitmap.GetPixel(9, 9);
        Check.That(fallbackImages.IsBroken(absoluteUrl) &&
                   fallbackPixel.Green > 90 && fallbackPixel.Green < 170 &&
                   fallbackPixel.Red < 30 && fallbackMarginPixel.Red < 30,
            "malformed background image is rejected and the teal color remains visible",
            $"broken={fallbackImages.IsBroken(absoluteUrl)}, " +
            $"origin={fallbackPixel}, body margin={fallbackMarginPixel}");
        Check.Done();
    }

    [Fact]
    public void CssCountersQuotesGenericTablesAndGreekMarkersResolve()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            ".counter-container{counter-reset:test-counter}" +
            ".counter-item:before{counter-increment:test-counter;" +
            "content:'Section ' counter(test-counter,upper-roman) ': '}" +
            "q{quotes:'«' '»' '“' '”'}" +
            ".greek-counter{counter-reset:chapter}" +
            ".greek-counter p:before{counter-increment:chapter;" +
            "content:counter(chapter,lower-greek) '. '}" +
            "#bottom{caption-side:bottom}" +
            "#bottom td{border:1px solid #666;padding:8px}" +
            ".test-table{display:table}.test-row{display:table-row}" +
            ".test-cell{display:table-cell;padding:10px}" +
            "ol.custom-ol{list-style-type:lower-greek}" +
            "</style></head><body>" +
            "<div class='counter-container'><p class='counter-item'>First</p>" +
            "<p class='counter-item'>Second</p></div>" +
            "<div class='greek-counter'><p>Alpha</p><p>Beta</p></div>" +
            "<q>Outer <q>Inner</q> end</q>" +
            "<table id='bottom'><caption>Caption</caption><tr><td>Cell</td></tr></table>" +
            "<div class='test-table'><div class='test-row'><div id='generic-cell' class='test-cell'>Simulation</div></div></div>" +
            "<ol class='custom-ol'><li>Alpha</li><li>Beta</li></ol>" +
            "</body></html>");

        var counterItems = doc.ElementDescendants()
            .Where(element => element.GetAttr("class") == "counter-item").ToArray();
        string firstCounter = counterItems[0].Style?.GeneratedBefore?.ResolvedGeneratedContentText ?? "";
        string secondCounter = counterItems[1].Style?.GeneratedBefore?.ResolvedGeneratedContentText ?? "";
        Check.That(firstCounter == "Section I: " && secondCounter == "Section II: ",
            "counter() is resolved and upper-roman formats the incremented value",
            $"first='{firstCounter}', second='{secondCounter}'");
        var greekCounters = doc.ElementDescendants()
            .Where(element => element.Parent is DomElement parent &&
                parent.GetAttr("class") == "greek-counter").ToArray();
        string firstGreek = greekCounters[0].Style?.GeneratedBefore?.ResolvedGeneratedContentText ?? "";
        string secondGreek = greekCounters[1].Style?.GeneratedBefore?.ResolvedGeneratedContentText ?? "";
        Check.That(firstGreek == "α. " && secondGreek == "β. ",
            "counter() supports CSS lower-greek formatting",
            $"first='{firstGreek}', second='{secondGreek}'");

        string allText = string.Concat(root.Descendants()
            .Where(box => box.TextRun != null)
            .Select(box => box.TextRun));
        Check.That(allText.Contains("«") && allText.Contains("»") &&
                   allText.Contains("“") && allText.Contains("”"),
            "q generated content uses authored nested quote pairs",
            $"text='{allText}'");

        var table = doc.ElementDescendants().First(element => element.GetAttr("id") == "bottom");
        var caption = LayoutHarness.BoxOf(root,
            table.ElementDescendants().First(element => element.TagName == "caption"))!;
        var cell = LayoutHarness.BoxOf(root,
            table.ElementDescendants().First(element => element.TagName == "td"))!;
        var cellText = LayoutHarness.TextBoxContaining(root, "Cell");
        Check.That(caption.Y >= cell.BorderRect.Bottom - 1f,
            "caption-side on the table positions its caption below the grid",
            $"caption={caption.Y:0.#}, grid bottom={cell.BorderRect.Bottom:0.#}");
        Check.That(cell.PaddingLeft == 8f && cellText != null &&
                   cellText.X >= cell.BorderRect.Left + cell.BorderLeft + 7f,
            "authored CSS table-cell padding is included in content placement",
            $"padding={cell.PaddingLeft:0.#}, textX={cellText?.X:0.#}, cellX={cell.BorderRect.Left:0.#}");

        var genericCellElement = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "generic-cell");
        var genericCell = LayoutHarness.BoxOf(root, genericCellElement);
        Check.That(genericCell?.BoxType == BoxType.TableCell &&
                   LayoutHarness.TextBoxContaining(root, "Simulation")?.Width > 0f,
            "generic display:table-cell participates in table layout",
            $"box={genericCell?.BoxType}");

        var orderedList = doc.ElementDescendants().First(element => element.TagName == "ol");
        Check.That(orderedList.Style?.ListStyleType == ListStyleType.LowerGreek,
            "lower-greek parses as the authored list marker type",
            orderedList.Style?.ListStyleType.ToString() ?? "(missing)");
        Check.Done();
    }

    [Fact]
    public void RunInElementJoinsFollowingBlockAndFallsBackToBlock()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>.run-in{display:run-in}</style></head><body>" +
            "<h3 class='run-in'>Heading</h3><div id='target'>body text</div>" +
            "<h3 class='run-in' id='standalone'>Standalone</h3></body></html>");
        var target = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "target");
        var targetBox = LayoutHarness.BoxOf(root, target)!;
        var headingText = targetBox.Descendants()
            .FirstOrDefault(box => box.TextRun?.Contains("Heading") == true);
        var standalone = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "standalone");
        var standaloneBox = LayoutHarness.BoxOf(root, standalone);

        Check.That(headingText != null && ReferenceEquals(headingText.Parent, targetBox),
            "a run-in preceding a block is attached to that block's inline content",
            $"parent={headingText?.Parent?.Element?.TagName}");
        Check.That(standaloneBox?.BoxType == BoxType.Block,
            "a run-in without a following block falls back to block layout",
            standaloneBox?.BoxType.ToString() ?? "(missing)");
        Check.Done();
    }

    [Fact]
    public void FontSizeAdjustAndStretchAffectFontMetrics()
    {
        const float size = 20f;
        var adjustedFont = LayoutHarness.Fonts.ResolveForCss(
            ["Arial", "sans-serif"], size, 400, false, false, 1f, null);
        float adjustedAspect = adjustedFont.SkFont.Metrics.XHeight / adjustedFont.Size;

        var normal = new ComputedStyle
        {
            FontFamily = ["Arial", "sans-serif"],
            FontSize = size
        };
        var condensed = normal.Clone();
        condensed.FontStretch = "condensed";
        float normalWidth = InlineLayout.MeasureTextWidth("Retro96", normal);
        float condensedWidth = InlineLayout.MeasureTextWidth("Retro96", condensed);

        Check.That(Math.Abs(adjustedAspect - 1f) < 0.02f,
            "font-size-adjust preserves the requested x-height ratio",
            adjustedAspect.ToString("0.###"));
        Check.That(condensedWidth < normalWidth,
            "font-stretch: condensed reduces measured text width",
            $"normal={normalWidth:0.##}, condensed={condensedWidth:0.##}");
        Check.Done();
    }

    [Fact]
    public void GenericCssTableHonorsPercentageWidthAndZeroDefaultSpacing()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "#host{width:500px}" +
            "#sim{display:table;width:100%;border:1px solid black}" +
            ".sim-row{display:table-row}" +
            ".sim-cell{display:table-cell;border:1px solid black}" +
            "</style></head><body><div id='host'>" +
            "<div id='sim'><div class='sim-row'>" +
            "<div id='cell-one' class='sim-cell'>One</div>" +
            "<div id='cell-two' class='sim-cell'>Two</div>" +
            "</div></div></div></body></html>");

        var host = doc.ElementDescendants().First(element => element.GetAttr("id") == "host");
        var table = doc.ElementDescendants().First(element => element.GetAttr("id") == "sim");
        var cellOne = doc.ElementDescendants().First(element => element.GetAttr("id") == "cell-one");
        var cellTwo = doc.ElementDescendants().First(element => element.GetAttr("id") == "cell-two");
        var hostBox = LayoutHarness.BoxOf(root, host)!;
        var tableBox = LayoutHarness.BoxOf(root, table)!;
        var firstCellBox = LayoutHarness.BoxOf(root, cellOne)!;
        var secondCellBox = LayoutHarness.BoxOf(root, cellTwo)!;

        Check.That(Math.Abs(tableBox.BorderRect.Width - hostBox.Width) < 1f,
            "display:table div with width:100% fills its containing block",
            $"table={tableBox.BorderRect.Width:0.##}, host={hostBox.Width:0.##}");
        Check.That(Math.Abs(firstCellBox.X - (tableBox.X + tableBox.BorderLeft)) < 0.5f,
            "CSS table cells start at the inside edge of the table border without default cellspacing",
            $"cell={firstCellBox.X:0.##}, border edge={tableBox.X + tableBox.BorderLeft:0.##}");
        Check.That(firstCellBox.PaddingLeft == 0f,
            "CSS-created table cells do not receive the legacy HTML cellpadding default",
            $"padding={firstCellBox.PaddingLeft:0.##}");
        Check.That(Math.Abs(secondCellBox.X - firstCellBox.BorderRect.Right) < 0.5f,
            "adjacent CSS table cells touch when border-spacing is not authored",
            $"gap={secondCellBox.X - firstCellBox.BorderRect.Right:0.##}");
        Check.Done();
    }

    [Fact]
    public void TableRowBackgroundShowsThroughTransparentCells()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0} table{border-collapse:separate;border-spacing:0} " +
            "td{padding:8px;border:1px solid black}</style></head><body>" +
            "<table><tr id='total' style='background:#ffffcc'>" +
            "<td>Label</td><td id='total-cell'>Total</td></tr></table></body></html>");
        var row = doc.ElementDescendants().First(element => element.GetAttr("id") == "total");
        var cellElement = doc.ElementDescendants().First(element => element.GetAttr("id") == "total-cell");
        var rowBox = LayoutHarness.BoxOf(root, row)!;
        var cellBox = LayoutHarness.BoxOf(root, cellElement)!;

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        int sampleX = (int)(cellBox.BorderRect.Left + cellBox.BorderLeft + 2f);
        int sampleY = (int)(cellBox.BorderRect.Top + cellBox.BorderTop + 2f);
        var pixel = bitmap.GetPixel(sampleX, sampleY);
        Check.That(rowBox.Height > 0f && rowBox.Width > 0f,
            "table row has its laid-out grid dimensions",
            $"row={rowBox.Width:0.#}x{rowBox.Height:0.#}");
        Check.That(pixel.R == 255 && pixel.G == 255 && pixel.B == 204,
            "row background paints beneath transparent cells",
            $"pixel={pixel}");
        Check.Done();
    }

    [Fact]
    public void NegativeZIndexPositionedBoxPaintsBehindNormalContentBackground()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "body{margin:0}.surface{width:200px;height:120px;background:#fff}" +
            ".positioning{position:relative;height:100px}" +
            "#negative{position:absolute;z-index:-1;top:0;left:0;width:80px;height:80px;background:#00f}" +
            "#positive{position:absolute;z-index:1;top:10px;left:10px;width:20px;height:20px;background:#f00}" +
            "</style></head><body><div class='surface'><div class='positioning'>" +
            "<div id='negative'></div><div id='positive'></div>" +
            "</div></div></body></html>");
        var negative = doc.ElementDescendants().First(element => element.GetAttr("id") == "negative");
        var positive = doc.ElementDescendants().First(element => element.GetAttr("id") == "positive");
        var negativeBox = LayoutHarness.BoxOf(root, negative)!;
        var positiveBox = LayoutHarness.BoxOf(root, positive)!;

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        var negativeOnlyPixel = bitmap.GetPixel((int)(negativeBox.X + 60f),
            (int)(negativeBox.Y + 60f));
        var positivePixel = bitmap.GetPixel((int)(positiveBox.X + 10f),
            (int)(positiveBox.Y + 10f));
        Check.That(negativeOnlyPixel.R == 255 && negativeOnlyPixel.G == 255 &&
                   negativeOnlyPixel.B == 255,
            "negative stacking level is covered by later normal-flow background",
            $"pixel={negativeOnlyPixel}");
        Check.That(positivePixel.R == 255 && positivePixel.G == 0 && positivePixel.B == 0,
            "positive stacking level remains above normal-flow background",
            $"pixel={positivePixel}");
        Check.Done();
    }

    [Fact]
    public void AbsoluteOffsetsUseContainingBlockPaddingEdge()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}" +
            "#container{position:relative;width:180px;height:120px;padding:25px;border:3px solid black}" +
            "#child{position:absolute;top:0;left:0;width:30px;height:20px}</style></head>" +
            "<body><div id='container'><div id='child'></div></div></body></html>");
        var container = doc.ElementDescendants().First(element => element.GetAttr("id") == "container");
        var child = doc.ElementDescendants().First(element => element.GetAttr("id") == "child");
        var containerBox = LayoutHarness.BoxOf(root, container)!;
        var childBox = LayoutHarness.BoxOf(root, child)!;

        Check.That(Math.Abs(childBox.X - (containerBox.X + containerBox.BorderLeft)) < 0.5f,
            "absolute left:0 starts at the containing block's padding edge",
            $"child x={childBox.X:0.#}, padding edge={containerBox.X + containerBox.BorderLeft:0.#}");
        Check.That(Math.Abs(childBox.Y - (containerBox.Y + containerBox.BorderTop)) < 0.5f,
            "absolute top:0 starts at the containing block's padding edge",
            $"child y={childBox.Y:0.#}, padding edge={containerBox.Y + containerBox.BorderTop:0.#}");
        Check.Done();
    }

    [Fact]
    public void RelativePositionedBoxPaintsAboveLaterNormalFlowSibling()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}#host{position:relative;width:240px}" +
            "#moving{position:relative;top:30px;left:50px;width:100px;height:60px;background:#ccffcc}" +
            "#following{width:200px;height:60px;background:#f0f0f0}</style></head><body>" +
            "<div id='host'><div id='moving'></div><div id='following'></div></div>" +
            "</body></html>");
        var moving = doc.ElementDescendants().First(element => element.GetAttr("id") == "moving");
        var movingBox = LayoutHarness.BoxOf(root, moving)!;

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        var overlapPixel = bitmap.GetPixel((int)(movingBox.X + 10f),
            (int)(movingBox.Y + movingBox.Height - 10f));
        Check.That(overlapPixel.R == 204 && overlapPixel.G == 255 &&
                   overlapPixel.B == 204,
            "relatively positioned box paints above later normal-flow sibling",
            $"pixel={overlapPixel}");
        Check.Done();
    }

    [Fact]
    public void VisibleOverflowTextPaintsOverLaterSiblingBackgroundButHiddenOverflowDoesNot()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0;font-size:16px;line-height:20px}" +
            ".box{width:180px;height:20px;padding:8px;border:2px solid black;line-height:20px}" +
            ".result{height:40px;background:#ffff00}" +
            "#visible{overflow:visible}#hidden{overflow:hidden}" +
            "</style></head><body><div id='visible' class='box'>FIRST<br>SECOND<br>OVERFLOW</div>" +
            "<div id='visible-result' class='result'></div>" +
            "<div id='hidden' class='box'>FIRST<br>SECOND<br>HIDDEN</div>" +
            "<div id='hidden-result' class='result'></div></body></html>");
        var visibleText = LayoutHarness.TextBoxContaining(root, "OVERFLOW")!;
        var hiddenText = LayoutHarness.TextBoxContaining(root, "HIDDEN")!;
        var visibleResult = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "visible-result"))!;
        var hiddenResult = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "hidden-result"))!;

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        int CountInkInOverlap(LayoutBox text, LayoutBox result)
        {
            var overlapLeft = Math.Max(0, (int)MathF.Floor(Math.Max(text.ContentRect.Left,
                result.BorderRect.Left)));
            var overlapTop = Math.Max(0, (int)MathF.Floor(Math.Max(text.ContentRect.Top,
                result.BorderRect.Top)));
            var overlapRight = Math.Min(bitmap.Width, (int)MathF.Ceiling(Math.Min(
                text.ContentRect.Right, result.BorderRect.Right)));
            var overlapBottom = Math.Min(bitmap.Height, (int)MathF.Ceiling(Math.Min(
                text.ContentRect.Bottom, result.BorderRect.Bottom)));
            int count = 0;
            for (int y = overlapTop; y < overlapBottom; y++)
                for (int x = overlapLeft; x < overlapRight; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.R < 180 && pixel.G < 180 && pixel.B < 180)
                        count++;
                }
            return count;
        }

        Check.That(CountInkInOverlap(visibleText, visibleResult) > 0,
            "visible overflow text paints above a following sibling background",
            $"ink pixels={CountInkInOverlap(visibleText, visibleResult)}");
        Check.That(CountInkInOverlap(hiddenText, hiddenResult) == 0,
            "hidden overflow remains clipped before the following sibling background",
            $"ink pixels={CountInkInOverlap(hiddenText, hiddenResult)}");
        Check.Done();
    }

    [Fact]
    public void OverflowAutoShowsScrollbarsOnlyWhenContentOverflows()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}" +
            ".box{width:120px;height:60px;padding:0;overflow:auto;background:#fff}" +
            "#large{width:200px;height:120px;background:#fff}" +
            "#small{width:80px;height:40px;background:#fff}</style></head><body>" +
            "<div id='auto' class='box'><div id='large'></div></div>" +
            "<div id='fit' class='box'><div id='small'></div></div>" +
            "</body></html>");
        var auto = doc.ElementDescendants().First(element => element.GetAttr("id") == "auto");
        var fit = doc.ElementDescendants().First(element => element.GetAttr("id") == "fit");
        var autoBox = LayoutHarness.BoxOf(root, auto)!;
        var fitBox = LayoutHarness.BoxOf(root, fit)!;

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        var autoMetrics = autoBox.GetOverflowScrollMetrics();
        var fitMetrics = fitBox.GetOverflowScrollMetrics();
        var verticalTrack = bitmap.GetPixel((int)(autoBox.PaddingRect.Right - 7f),
            (int)(autoBox.PaddingRect.Top + 40f));
        var horizontalTrack = bitmap.GetPixel((int)(autoBox.PaddingRect.Left + 90f),
            (int)(autoBox.PaddingRect.Bottom - 7f));
        var fitScrollbarArea = bitmap.GetPixel((int)(fitBox.PaddingRect.Right - 7f),
            (int)(fitBox.PaddingRect.Top + 10f));

        Check.That(autoMetrics.HasVerticalScrollbar && autoMetrics.HasHorizontalScrollbar,
            "overflow:auto requests bars for content overflowing both axes",
            $"vertical={autoMetrics.HasVerticalScrollbar}, horizontal={autoMetrics.HasHorizontalScrollbar}");
        Check.That(verticalTrack == Color.FromArgb(0xD4, 0xD0, 0xC8) &&
                   horizontalTrack == Color.FromArgb(0xD4, 0xD0, 0xC8),
            "overflow:auto paints vertical and horizontal scrollbar tracks",
            $"vertical={verticalTrack}, horizontal={horizontalTrack}");
        Check.That(!fitMetrics.HasVerticalScrollbar && !fitMetrics.HasHorizontalScrollbar &&
                   fitScrollbarArea == Color.White,
            "overflow:auto leaves scrollbars absent when content fits",
            $"vertical={fitMetrics.HasVerticalScrollbar}, horizontal={fitMetrics.HasHorizontalScrollbar}, pixel={fitScrollbarArea}");
        Check.Done();
    }

    [Fact]
    public void Css2NestedCountersQuotesColorsMarkersAndDisplayTablesResolve()
    {
        const string html = """
            <html><head><style>
            .quote-container{quotes:'"' '"' "'" "'"}
            .q-open:before{content:open-quote}
            .q-close:after{content:close-quote}
            ol.counter-reset-root{counter-reset:chapter 0 section 0;list-style-type:none}
            ol.counter-reset-root>li:before{counter-increment:chapter;content:"Chapter " counter(chapter) ". "}
            ol.counter-reset-sub{counter-reset:section 0;list-style-type:none}
            ol.counter-reset-sub>li:before{counter-increment:section;content:counter(chapter) "." counters(section,".") " "}
            li.marker-test:before{display:marker;marker-offset:15px;content:">>"}
            .inline-table{display:inline-table;border:1px solid black}
            .table-row{display:table-row}
            .table-cell{display:table-cell;padding:3px}
            .row-group-table{display:table}
            .row-group{display:table-row-group}
            .auto-width{table-layout:auto;width:200px;border:1px solid black}
            .compact{display:compact}
            .rtl{direction:rtl;unicode-bidi:bidi-override}
            .collapsed{visibility:collapse}
            .caps{display:table;width:360px}
            .caption-top{display:table-caption;caption-side:top}
            .caption-bottom{display:table-caption;caption-side:bottom}
            .caption-left{display:table-caption;caption-side:left;width:80px}
            .caption-right{display:table-caption;caption-side:right;width:80px}
            .caps-row{display:table-row}
            .caps-cell{display:table-cell;border:1px solid #aaa}
            </style></head><body>
            <div id="system-colors">
              <p id="highlight" style="color:Highlight">Highlight</p>
              <p id="info" style="background-color:InfoBackground">Info</p>
              <p id="button" style="background-color:ButtonFace">Button</p>
            </div>
            <div class="quote-container"><span class="q-open"></span>Outer Quote
              <span class="q-open"></span>Inner Quote<span class="q-close"></span>
              Outer Quote<span class="q-close"></span></div>
            <ol class="counter-reset-root">
              <li>First Chapter<ol class="counter-reset-sub">
                <li id="counter-one">First Section</li>
                <li id="counter-two">Second Section</li>
              </ol></li>
              <li>Second Chapter<ol class="counter-reset-sub">
                <li id="counter-three">First Section</li>
              </ol></li>
            </ol>
            <ul><li id="marker" class="marker-test">Marker text</li></ul>
            <ul class="inline-table" id="inline-table"><div class="table-row">
              <div class="table-cell" id="inline-cell-one">One</div>
              <div class="table-cell" id="inline-cell-two">Two</div>
            </div></ul>
            <div id="row-group-table" class="row-group-table">
              <div id="body-group" class="row-group"><div class="table-row">
                <div class="table-cell" id="body-cell-one">Body Cell 1</div>
                <div class="table-cell" id="body-cell-two">Body Cell 2</div>
              </div></div>
            </div>
            <table id="auto-table" class="auto-width"><tr><td>Small cell</td></tr></table>
            <div id="caps" class="caps">
              <div id="top-caption" class="caption-top">Top Caption</div>
              <div id="bottom-caption" class="caption-bottom">Bottom Caption</div>
              <div id="left-caption" class="caption-left">Left Caption</div>
              <div id="right-caption" class="caption-right">Right Caption</div>
              <div class="caps-row"><div id="caption-cell" class="caps-cell">Cell</div></div>
            </div>
            <div><div id="compact-label" class="compact">Compact:</div>
              <span id="compact-following">Following text</span></div>
            <p id="rtl-text" class="rtl">ENGLISH TEXT BIDI OVERRIDE RTL</p>
            <p>[<span id="collapsed-text" class="collapsed">COLLAPSED CONTENT</span>]</p>
            </body></html>
            """;

        var (doc, root) = LayoutHarness.Parse(html, 640);
        DomElement ById(string id) =>
            doc.ElementDescendants().First(element => element.GetAttr("id") == id);
        LayoutBox Box(string id) => LayoutHarness.BoxOf(root, ById(id))!;

        var highlight = ById("highlight").Style!;
        var info = ById("info").Style!;
        var button = ById("button").Style!;
        Check.That(highlight.Color == Color.FromArgb(49, 106, 197),
            "Highlight resolves to a visible system accent color", highlight.Color.ToString());
        Check.That(info.BackgroundColor == Color.FromArgb(255, 255, 225),
            "InfoBackground resolves to the pale system tooltip background",
            info.BackgroundColor.ToString());
        Check.That(button.BackgroundColor == Color.FromArgb(212, 208, 200),
            "ButtonFace resolves to the system button surface", button.BackgroundColor.ToString());

        var quoteText = string.Concat(root.Descendants()
            .Where(box => box.TextRun != null)
            .Select(box => box.TextRun));
        Check.That(quoteText.Contains("\"Outer Quote 'Inner Quote' Outer Quote\""),
            "quote depth carries across generated pseudo-elements", quoteText);

        string[] expectedCounters = ["1.0.1 ", "1.0.2 ", "2.0.1 "];
        string[] actualCounters = new[] { "counter-one", "counter-two", "counter-three" }
            .Select(id => ById(id).Style?.GeneratedBefore?.ResolvedGeneratedContentText ?? "")
            .ToArray();
        Check.That(actualCounters.SequenceEqual(expectedCounters),
            "counters() joins nested reset instances and restores outer scopes",
            string.Join("|", actualCounters));

        var inlineTable = Box("inline-table");
        var inlineCellOne = Box("inline-cell-one");
        var inlineCellTwo = Box("inline-cell-two");
        Check.That(inlineTable.BoxType == BoxType.InlineBlock &&
                   inlineTable.BorderRect.Width < 640f &&
                   Math.Abs(inlineCellOne.Y - inlineCellTwo.Y) < 0.5f &&
                   inlineCellTwo.X >= inlineCellOne.BorderRect.Right - 0.5f,
            "inline-table shrink-wraps and lays its cells in one row",
            $"width={inlineTable.BorderRect.Width:0.#}, cell ys={inlineCellOne.Y:0.#}/{inlineCellTwo.Y:0.#}");

        var bodyGroup = Box("body-group");
        Check.That(bodyGroup.BoxType == BoxType.Block &&
                   Box("body-cell-one").Width > 0f &&
                   Box("body-cell-two").X >= Box("body-cell-one").BorderRect.Right - 0.5f,
            "CSS table-row-group contributes its child row to table layout",
            $"group={bodyGroup.BoxType}");

        var autoTable = Box("auto-table");
        Check.That(Math.Abs(autoTable.BorderRect.Width - 200f) < 1f,
            "CSS width is honored by table-layout:auto", $"width={autoTable.BorderRect.Width:0.#}");

        var table = Box("caps");
        var captionCell = Box("caption-cell");
        var leftCaption = Box("left-caption");
        var rightCaption = Box("right-caption");
        Check.That(Box("top-caption").Height > 0f &&
                   Box("bottom-caption").Y >= captionCell.BorderRect.Bottom - 0.5f &&
                   leftCaption.X < table.X &&
                   rightCaption.X >= table.BorderRect.Right - 0.5f &&
                   leftCaption.BorderRect.Right <= table.X + 0.5f &&
                   table.BorderRect.Right <= rightCaption.BorderRect.Left + 0.5f &&
                   Math.Abs(leftCaption.BorderRect.Width - 80f) < 1f &&
                   Math.Abs(rightCaption.BorderRect.Width - 80f) < 1f,
            "each table caption is positioned on its authored side",
            $"top={Box("top-caption").Y:0.#}, bottom={Box("bottom-caption").Y:0.#}, " +
            $"left={leftCaption.BorderRect}, table={table.BorderRect}, right={rightCaption.BorderRect}");

        var compactLabel = Box("compact-label");
        Check.That(compactLabel.BoxType == BoxType.Block &&
                   Box("compact-following").Y >= compactLabel.BorderRect.Bottom - 0.5f,
            "compact falls back to block when the following inline content cannot run in",
            $"label bottom={compactLabel.BorderRect.Bottom:0.#}, next={Box("compact-following").Y:0.#}");

        var rtl = ById("rtl-text");
        var rtlRuns = root.Descendants()
            .Where(box => box.Element == rtl && box.TextRun != null)
            .OrderBy(box => box.X)
            .ToArray();
        string rtlVisualText = string.Concat(rtlRuns.Select(box => box.TextRun));
        Check.That(rtlVisualText == "LTR EDIRREVO IDIB TXET HSILGNE" &&
                   rtlRuns.Length > 0 &&
                   Math.Abs(rtlRuns.Max(box => box.X + box.Width) -
                       (rtl.Box?.ContentRect.Right ?? 0f)) < 2f,
            "RTL bidi-override reverses visual order and aligns the line to the right",
            rtlVisualText);

        var marker = ById("marker").Style?.GeneratedBefore;
        Check.That(marker?.Display == DisplayValue.Marker && marker.MarkerOffset == 15f &&
                   LayoutHarness.TextBoxContaining(root, ">>") == null,
            "display:marker removes generated text from the inline run and retains its offset");

        var collapsed = ById("collapsed-text");
        Check.That(collapsed.Style?.Visibility == VisibilityValue.Collapse,
            "visibility:collapse remains represented for the renderer");

        var listTypes = new (string Css, ListStyleType Type, string Marker)[]
        {
            ("decimal-leading-zero", ListStyleType.DecimalLeadingZero, "01"),
            ("lower-latin", ListStyleType.LowerAlpha, "a"),
            ("upper-latin", ListStyleType.UpperAlpha, "A"),
            ("armenian", ListStyleType.Armenian, "Ա"),
            ("georgian", ListStyleType.Georgian, "ა"),
            ("hebrew", ListStyleType.Hebrew, "א"),
            ("hiragana", ListStyleType.Hiragana, "あ"),
            ("katakana", ListStyleType.Katakana, "ア"),
            ("hiragana-iroha", ListStyleType.HiraganaIroha, "い"),
            ("katakana-iroha", ListStyleType.KatakanaIroha, "イ")
        };
        foreach (var (css, type, expectedMarker) in listTypes)
        {
            Check.That(ComputedStyle.ParseListStyleType(css) == type &&
                       Renderer.FormatListMarker(type, 1) == expectedMarker,
                $"{css} parses and formats the first list marker",
                Renderer.FormatListMarker(type, 1));
        }
        Check.Done();
    }

    [Theory]
    [InlineData("")]
    [InlineData("z-index:1000;")]
    public void FixedContentNeverEntersTheScrollingPagePicture(string zIndex)
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body style='margin:0'>" +
            "<div style='position:fixed;top:0;left:0;width:100px;height:40px;background:#00ff00;" +
            zIndex + "'><div style='position:relative;width:50px;height:20px;background:#00ff00'>" +
            "</div></div></body></html>");
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        var renderer = new Renderer(LayoutHarness.Fonts, images, loader);
        using var compositor = new CompositedPageCache(renderer);
        compositor.RecordFrame(root, doc, LayoutHarness.Fonts, images, 800, 600,
            null, true, null);
        using var composited = compositor.BuildMergedPicture(800, 600);

        using var recorder = new SkiaSharp.SKPictureRecorder();
        renderer.RenderToCanvas(
            recorder.BeginRecording(SkiaSharp.SKRect.Create(0, 0, 800, 600)),
            root, doc, LayoutHarness.Fonts, images, 800, 600, 0, 0, null, true,
            skipFixedPositioned: true);
        using var monolithic = recorder.EndRecording();

        foreach (var picture in new[] { composited, monolithic })
        {
            using var bitmap = new SkiaSharp.SKBitmap(800, 600);
            using var canvas = new SkiaSharp.SKCanvas(bitmap);
            canvas.DrawPicture(picture);
            canvas.Flush();
            var pixel = bitmap.GetPixel(10, 10);
            Check.That(pixel.Red > 200 || pixel.Green < 100,
                "fixed box and its positioned child are left to the viewport pass",
                $"pixel={pixel}");
        }
        Check.Done();
    }

    [Fact]
    public void PromotedLayerIsNotZoomedTwice()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body style='margin:0'><div id='win' style='position:absolute;" +
            "top:20px;left:20px;width:100px;height:100px;background:#00ff00'>" +
            "<div style='width:10px;height:10px'></div></div></body></html>");
        var window = doc.ElementDescendants().First(e => e.GetAttr("id") == "win");
        var box = LayoutHarness.BoxOf(root, window)!;
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        var renderer = new Renderer(LayoutHarness.Fonts, images, loader);
        CompositorFlags.Override = () => true;
        try
        {
            using var compositor = new CompositedPageCache(renderer);
            void Record() => compositor.RecordFrame(root, doc, LayoutHarness.Fonts, images,
                800, 600, null, true, null, zoom: 1.5f);
            Record();
            for (int i = 0; i < 10 && compositor.LayerCount == 0; i++)
            {
                LayoutEngine.OffsetBoxTree(box, 1, 0);
                compositor.NoteMove(window);
            }
            Record();
            Check.That(compositor.LayerCount == 1, "moving box was promoted",
                $"layers={compositor.LayerCount}");

            using var bitmap = new SkiaSharp.SKBitmap(300, 300);
            using var canvas = new SkiaSharp.SKCanvas(bitmap);
            canvas.Clear(SkiaSharp.SKColors.White);
            canvas.Scale(1.5f);
            compositor.PaintLayers(canvas);
            canvas.Flush();
            // A child gives the raster slack around the box; the box itself
            // must still start exactly where layout put it.
            var justBefore = bitmap.GetPixel((int)(box.BorderRect.Left * 1.5f) - 3, 100);
            var justInside = bitmap.GetPixel((int)(box.BorderRect.Left * 1.5f) + 3, 100);
            Check.That(justBefore.Red > 200 && justInside.Red < 50,
                "promoting a box does not shift it",
                $"before={justBefore}, inside={justInside}");
            var outside = bitmap.GetPixel(250, 100);
            Check.That(outside.Red > 200, "a 100px box covers 150 device pixels, not 225",
                $"pixel={outside}");
        }
        finally { CompositorFlags.Override = null; }
        Check.Done();
    }

    [Fact]
    public void FixedPositionStaysAtViewportBottomWhenDocumentScrolls()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}.fixed{" +
            "position:fixed;bottom:0;left:0;right:0;height:30px;background:#00ff00;" +
            "outline:3px solid red}" +
            ".long{height:1600px}</style></head><body>" +
            "<div id='fixed' class='fixed'>Pinned status bar</div>" +
            "<div class='long'></div></body></html>");
        var fixedBox = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "fixed"))!;
        var fixedBoxes = Renderer.CollectTopLevelFixedBoxes(root);
        Check.That(fixedBoxes.Count == 1 && ReferenceEquals(fixedBoxes[0], fixedBox),
            "fixed overlay collection excludes non-fixed page content",
            $"collected {fixedBoxes.Count} top-level fixed boxes");
        Check.That(Math.Abs(fixedBox.BorderRect.Bottom - 600f) < 0.5f && root.Height > 1200f,
            "fixed bottom is computed from the viewport, not the expanded document",
            $"bar bottom={fixedBox.BorderRect.Bottom:0.#}, document height={root.Height:0.#}");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        var renderer = new Renderer(LayoutHarness.Fonts, images, loader);
        using var recorder = new SkiaSharp.SKPictureRecorder();
        var pictureCanvas = recorder.BeginRecording(
            SkiaSharp.SKRect.Create(0, 0, root.Width, root.Height));
        renderer.RenderToCanvas(pictureCanvas, root, doc, LayoutHarness.Fonts, images,
            root.Width, root.Height, 0, 0, null, true,
            skipFixedPositioned: true);
        using var pagePicture = recorder.EndRecording();

        using var topBitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(800, 600, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using var topCanvas = new SkiaSharp.SKCanvas(topBitmap);
        using var scrolledBitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(800, 600, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using var scrolledCanvas = new SkiaSharp.SKCanvas(scrolledBitmap);

        void PaintAtScroll(SkiaSharp.SKCanvas target, float scrollY)
        {
            target.Clear(SkiaSharp.SKColors.White);
            int state = target.Save();
            try
            {
                target.ClipRect(SkiaSharp.SKRect.Create(0, 0, 800, 600));
                int pageState = target.Save();
                try
                {
                    target.Translate(0, -scrollY);
                    target.DrawPicture(pagePicture);
                }
                finally
                {
                    target.RestoreToCount(pageState);
                }
                renderer.RenderFixedToCanvas(target, root, doc,
                    LayoutHarness.Fonts, images, 800, 600, 0, 0,
                    null, true, fixedBoxes: fixedBoxes);
            }
            finally
            {
                target.RestoreToCount(state);
            }
            target.Flush();
        }

        PaintAtScroll(topCanvas, 0);
        PaintAtScroll(scrolledCanvas, 200.5f);
        var topPixel = topBitmap.GetPixel(10, 580);
        var scrolledPixel = scrolledBitmap.GetPixel(10, 580);
        Check.That(topPixel.Green > 180 && scrolledPixel.Green > 180 &&
                   scrolledPixel.Red < 30 && scrolledPixel.Blue < 30,
            "fixed bar paints at the same viewport coordinate after vertical scrolling",
            $"before={topPixel}, after={scrolledPixel}");

        int changedPixels = 0;
        for (int y = 560; y < 600; y++)
            for (int x = 0; x < 800; x++)
                if (topBitmap.GetPixel(x, y) != scrolledBitmap.GetPixel(x, y))
                    changedPixels++;
        Check.That(changedPixels == 0,
            "fixed bar text, background, and outline stay aligned at fractional scroll offsets",
            $"changed pixels in the bar region={changedPixels}");
        PaintAtScroll(scrolledCanvas, 731.25f);
        int outlineChangedPixels = 0;
        for (int y = 550; y < 600; y++)
            for (int x = 0; x < 800; x++)
                if (topBitmap.GetPixel(x, y) != scrolledBitmap.GetPixel(x, y))
                    outlineChangedPixels++;
        Check.That(outlineChangedPixels == 0,
            "fixed outline pixels are invariant across rapid scroll offsets",
            $"changed pixels in the fixed region={outlineChangedPixels}");
        Check.Done();
    }

    [Fact]
    public void CollapseVisibilityAndCollapsedHiddenTableBordersPaintCorrectly()
    {
        const string html = """
            <html><head><style>
            body{margin:0}
            p{margin:0}
            table{border-collapse:collapse;border:3px solid black}
            </style></head><body>
            <p>[<span id="collapsed-text" style="visibility:collapse">COLLAPSED CONTENT</span>]</p>
            <table id="border-table" border="1"><tr>
              <td id="hidden-cell" style="border:3px hidden black">Hidden</td>
              <td id="normal-cell" style="border:3px solid black">Normal Cell</td>
            </tr></table>
            </body></html>
            """;
        var (doc, root) = LayoutHarness.Parse(html, 640);
        var hiddenElement = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "collapsed-text");
        var hiddenRuns = root.Descendants()
            .Where(box => box.Element == hiddenElement && box.TextRun != null)
            .ToArray();
        var table = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "border-table"))!;
        var hiddenCell = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "hidden-cell"))!;
        var normalCell = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "normal-cell"))!;

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        var renderer = new Renderer(LayoutHarness.Fonts, images, loader);
        using var bitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(640, 600, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using var canvas = new SkiaSharp.SKCanvas(bitmap);
        renderer.RenderToCanvas(canvas, root, doc, LayoutHarness.Fonts, images,
            640, 600, 0, 0, null, true);
        canvas.Flush();

        int DarkPixels(int x, int y) =>
            Enumerable.Range(Math.Max(0, y - 2), 5)
                .SelectMany(py => Enumerable.Range(Math.Max(0, x - 2), 5)
                    .Select(px => bitmap.GetPixel(px, py)))
                .Count(pixel => pixel.Red < 40 && pixel.Green < 40 && pixel.Blue < 40);
        int DarkPixelsInBlock(int left, int top, int width, int height)
        {
            int count = 0;
            for (int y = top; y < top + height; y++)
            for (int x = left; x < left + width; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.Red < 40 && pixel.Green < 40 && pixel.Blue < 40)
                    count++;
            }
            return count;
        }

        int hiddenTextPixels = 0;
        foreach (var run in hiddenRuns)
        {
            int left = Math.Max(0, (int)MathF.Floor(run.X));
            int right = Math.Min(bitmap.Width, (int)MathF.Ceiling(run.X + run.Width));
            int top = Math.Max(0, (int)MathF.Floor(run.Y - 3f));
            int bottom = Math.Min(bitmap.Height, (int)MathF.Ceiling(run.Y + run.Height + 3f));
            for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.Red < 100 && pixel.Green < 100 && pixel.Blue < 100)
                    hiddenTextPixels++;
            }
        }
        Check.That(hiddenTextPixels == 0,
            "visibility:collapse suppresses non-table text during painting",
            $"dark pixels in collapsed text bounds={hiddenTextPixels}");

        int centerX = (int)MathF.Round((normalCell.BorderRect.Left + normalCell.BorderRect.Right) / 2f);
        int topY = (int)MathF.Round(table.BorderRect.Top + 1f);
        int rightX = (int)MathF.Round(table.BorderRect.Right - 2f);
        int middleY = (int)MathF.Round((normalCell.BorderRect.Top + normalCell.BorderRect.Bottom) / 2f);
        int bottomY = (int)MathF.Round(table.BorderRect.Bottom - 2f);
        int outerRight = (int)MathF.Round(table.BorderRect.Right - 3f);
        int outerTop = (int)MathF.Round(table.BorderRect.Top);
        int outerBottom = (int)MathF.Round(table.BorderRect.Bottom - 3f);
        int leftX = (int)MathF.Round(table.BorderRect.Left + 1f);
        int normalRightX = (int)MathF.Round(normalCell.BorderRect.Right - 2f);
        int normalTopY = (int)MathF.Round(normalCell.BorderRect.Top + 1f);
        int normalBottomY = (int)MathF.Round(normalCell.BorderRect.Bottom - 2f);
        int hiddenMiddleY = (int)MathF.Round((hiddenCell.BorderRect.Top + hiddenCell.BorderRect.Bottom) / 2f);
        Check.That(DarkPixels(centerX, topY) > 0 &&
                   DarkPixels(rightX, middleY) > 0 &&
                   DarkPixels(centerX, bottomY) > 0 &&
                   DarkPixels(leftX, hiddenMiddleY) == 0,
            "hidden collapsed cell border suppresses only its conflicting outer edge",
            $"top={DarkPixels(centerX, topY)}, right={DarkPixels(rightX, middleY)}, " +
            $"bottom={DarkPixels(centerX, bottomY)}, hidden-left={DarkPixels(leftX, hiddenMiddleY)}; " +
            $"table={table.BorderRect}, normal={normalCell.BorderRect}, hidden={hiddenCell.BorderRect}; " +
            $"sample={centerX},{topY}/{rightX},{middleY}/{centerX},{bottomY}/{leftX},{hiddenMiddleY}; " +
            $"table-right={table.BorderRight}/{table.Element?.Style?.BorderRightStyle}/" +
            $"{table.Element?.Style?.OwnBorderRightStyle}, cell-right={normalCell.Element?.Style?.BorderRightStyle}");
        Check.That(DarkPixels(normalRightX, normalTopY) > 0 &&
               DarkPixels(normalRightX, normalBottomY) > 0,
            "collapsed-border hidden-cell resolution preserves the normal cell's right corners",
            $"top-right={DarkPixels(normalRightX, normalTopY)}, " +
            $"bottom-right={DarkPixels(normalRightX, normalBottomY)}; " +
            $"normal={normalCell.BorderRect}");
        Check.That(DarkPixelsInBlock(outerRight, outerTop, 3, 3) == 9 &&
                   DarkPixelsInBlock(outerRight, outerBottom, 3, 3) == 9,
            "collapsed table border paints solid 3x3 top-right and bottom-right corner blocks",
            $"top-right={DarkPixelsInBlock(outerRight, outerTop, 3, 3)}/9, " +
            $"bottom-right={DarkPixelsInBlock(outerRight, outerBottom, 3, 3)}/9; " +
            $"table={table.BorderRect}");
        Check.Done();
    }

    [Fact]
    public void DottedOutlineAndAuthoredTextInputBorderPaintTheirStyles()
    {
        var previousSettings = BrowserRuntime.Settings.Clone();
        try
        {
            BrowserRuntime.Apply(new UserSettings { EngineMode = RetroEngineMode.InternetExplorer5 });
            var (doc, root) = LayoutHarness.Parse(
                "<html><head><style>" +
                "input[type='text']{background-color:#eef8ff;border:1px solid #0066cc}" +
                ".dotted{width:120px;height:40px;outline:3px dotted #000}" +
                ".dashed{width:60px;height:40px;border:5px dashed #005588}" +
                "</style></head><body>" +
                "<input id='field' type='text' value='test'>" +
                "<div id='outline' class='dotted'></div>" +
                "<div id='dashed' class='dashed'></div>" +
                "</body></html>");
            using var images = new ImageCache { CookieStore = new CookieStore() };
            using var loader = new ResourceLoader(new CookieStore());
            using var bitmap = LayoutHarness.Render(doc, root, images, loader);

            var fieldElement = doc.ElementDescendants().First(element => element.GetAttr("id") == "field");
            var field = LayoutHarness.BoxOf(root, fieldElement)!;
            var fieldEdge = bitmap.GetPixel(
                (int)(field.BorderRect.Left + field.BorderRect.Width / 2f),
                (int)(field.BorderRect.Top + 0.5f));
            Check.That(fieldElement.Style?.BorderTopStyle == BorderStyleValue.Solid &&
                       fieldElement.Style.BorderTopWidth == 1f &&
                       fieldEdge.B > 150 && fieldEdge.R < 80,
                "authored input border replaces the native grey inset edge",
                fieldEdge.ToString());

            var outlineElement = doc.ElementDescendants().First(element => element.GetAttr("id") == "outline");
            var outline = LayoutHarness.BoxOf(root, outlineElement)!.BorderRect;
            int maxDark = 0, maxLight = 0;
            for (int y = (int)outline.Top - 8; y < (int)outline.Top + 2; y++)
            {
                int dark = 0, light = 0;
                for (int x = (int)outline.Left - 8; x < (int)outline.Right + 8; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.R < 80 && pixel.G < 80 && pixel.B < 80) dark++;
                    if (pixel.R > 200 && pixel.G > 200 && pixel.B > 200) light++;
                }
                maxDark = Math.Max(maxDark, dark);
                maxLight = Math.Max(maxLight, light);
            }
            Check.That(maxDark > 2 && maxLight > 2,
                "outline-style:dotted paints visible dots separated by gaps",
                $"dark pixels={maxDark}, light pixels={maxLight}");

            var dashedElement = doc.ElementDescendants().First(element => element.GetAttr("id") == "dashed");
            var dashed = LayoutHarness.BoxOf(root, dashedElement)!.BorderRect;
            var bottomCorner = bitmap.GetPixel((int)dashed.Left + 1, (int)dashed.Bottom - 2);
            Check.That(bottomCorner.B > 80 && bottomCorner.R < 80,
                "matching dashed sides meet without a diagonal corner cut",
                bottomCorner.ToString());
        }
        finally
        {
            BrowserRuntime.Apply(previousSettings);
        }
        Check.Done();
    }

    [Fact]
    public void GrooveRidgeAndDoubleBordersPaintDistinctBandsAndCorners()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0;background:#fff}" +
            ".box{width:100px;height:40px;margin:12px;border-color:#808080}" +
            "#groove{border:8px groove #808080}#ridge{border:8px ridge #808080}" +
            "#double{border:9px double #000}</style></head><body>" +
            "<div id='groove' class='box'></div><div id='ridge' class='box'></div>" +
            "<div id='double' class='box'></div></body></html>");
        LayoutBox BorderBox(string id)
        {
            var element = doc.ElementDescendants().First(item => item.GetAttr("id") == id);
            return LayoutHarness.BoxOf(root, element)!;
        }

        var groove = BorderBox("groove");
        var ridge = BorderBox("ridge");
        var doubleBorder = BorderBox("double");
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        int TopBorderLuminance(LayoutBox box, int inset)
        {
            int x = (int)(box.BorderRect.Left + box.BorderLeft + box.Width / 2f);
            int y = (int)(box.BorderRect.Top + inset);
            var pixel = bitmap.GetPixel(x, y);
            return pixel.R + pixel.G + pixel.B;
        }

        Check.That(TopBorderLuminance(groove, 1) < TopBorderLuminance(groove, 6),
            "groove top border transitions from its dark outer band to a light inner band",
            $"outer={TopBorderLuminance(groove, 1)}, inner={TopBorderLuminance(groove, 6)}");
        Check.That(TopBorderLuminance(ridge, 1) > TopBorderLuminance(ridge, 6),
            "ridge top border transitions from its light outer band to a dark inner band",
            $"outer={TopBorderLuminance(ridge, 1)}, inner={TopBorderLuminance(ridge, 6)}");

        int doubleX = (int)(doubleBorder.BorderRect.Left + doubleBorder.BorderLeft +
            doubleBorder.Width / 2f);
        int doubleY = (int)doubleBorder.BorderRect.Top;
        var outerLine = bitmap.GetPixel(doubleX, doubleY + 1);
        var gap = bitmap.GetPixel(doubleX, doubleY + 4);
        var innerLine = bitmap.GetPixel(doubleX, doubleY + 8);
        Check.That(outerLine.R < 40 && outerLine.G < 40 && outerLine.B < 40 &&
                   gap.R > 240 && gap.G > 240 && gap.B > 240 &&
                   innerLine.R < 40 && innerLine.G < 40 && innerLine.B < 40,
            "double border keeps two dark rules separated by a clear center gap",
            $"outer={outerLine}, gap={gap}, inner={innerLine}");

        var scaledRenderer = new Renderer(LayoutHarness.Fonts, images, loader);
        const float zoom = 1.5f;
        using var scaledBitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(1200, 900, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using var scaledCanvas = new SkiaSharp.SKCanvas(scaledBitmap);
        scaledRenderer.RenderToCanvas(scaledCanvas, root, doc, LayoutHarness.Fonts, images,
            800, 600, 0, 0, null, true, renderScale: zoom);

        bool CornerHasNoBackground(LayoutBox box, int cssBorderWidth)
        {
            int extent = (int)MathF.Ceiling(cssBorderWidth * zoom);
            int left = (int)MathF.Round(box.BorderRect.Left * zoom);
            int top = (int)MathF.Round(box.BorderRect.Top * zoom);
            int right = (int)MathF.Round(box.BorderRect.Right * zoom);
            int bottom = (int)MathF.Round(box.BorderRect.Bottom * zoom);
            var corners = new[]
            {
                (X: left, Y: top),
                (X: right - extent, Y: top),
                (X: left, Y: bottom - extent),
                (X: right - extent, Y: bottom - extent)
            };
            foreach (var corner in corners)
                for (int y = corner.Y; y < corner.Y + extent; y++)
                    for (int x = corner.X; x < corner.X + extent; x++)
                    {
                        var pixel = scaledBitmap.GetPixel(x, y);
                        if (pixel.Red > 245 && pixel.Green > 245 && pixel.Blue > 245)
                            return false;
                    }
            return true;
        }

        Check.That(CornerHasNoBackground(groove, 8),
            "groove corner joins contain no background-colored pixel at 150% zoom");
        Check.That(CornerHasNoBackground(ridge, 8),
            "ridge corner joins contain no background-colored pixel at 150% zoom");

        bool BevelHasNoHorizontalHairline(LayoutBox box, int borderWidth)
        {
            int x = (int)MathF.Round(
                (box.BorderRect.Left + box.BorderLeft + box.Width / 2f) * zoom);
            int top = (int)MathF.Round(box.BorderRect.Top * zoom);
            int extent = (int)MathF.Ceiling(borderWidth * zoom);
            for (int y = top; y < top + extent; y++)
            {
                var pixel = scaledBitmap.GetPixel(x, y);
                if (pixel.Red > 245 && pixel.Green > 245 && pixel.Blue > 245)
                    return false;
            }
            return true;
        }

        Check.That(BevelHasNoHorizontalHairline(groove, 8),
            "groove's adjacent color bands have no white scanline at 150% zoom");
        Check.That(BevelHasNoHorizontalHairline(ridge, 8),
            "ridge's adjacent color bands have no white scanline at 150% zoom");

        bool DoubleRuleReachesEveryCorner(int cssInset)
        {
            int extent = 5;
            int inset = (int)MathF.Round(cssInset * zoom);
            int left = (int)MathF.Round(doubleBorder.BorderRect.Left * zoom);
            int top = (int)MathF.Round(doubleBorder.BorderRect.Top * zoom);
            int right = (int)MathF.Round(doubleBorder.BorderRect.Right * zoom);
            int bottom = (int)MathF.Round(doubleBorder.BorderRect.Bottom * zoom);
            var corners = new[]
            {
                (X: left + inset, Y: top + inset),
                (X: right - extent - inset, Y: top + inset),
                (X: left + inset, Y: bottom - extent - inset),
                (X: right - extent - inset, Y: bottom - extent - inset)
            };
            foreach (var corner in corners)
            {
                bool foundDark = false;
                for (int y = corner.Y; y < corner.Y + extent; y++)
                    for (int x = corner.X; x < corner.X + extent; x++)
                    {
                        var pixel = scaledBitmap.GetPixel(x, y);
                        if (pixel.Red < 40 && pixel.Green < 40 && pixel.Blue < 40)
                            foundDark = true;
                    }
                if (!foundDark) return false;
            }
            return true;
        }

        Check.That(DoubleRuleReachesEveryCorner(0),
            "double outer rule reaches all four corners at 150% zoom");
        Check.That(DoubleRuleReachesEveryCorner(6),
            "double inner rule reaches all four corners at 150% zoom");
        Check.Done();
    }

    [Fact]
    public void DottedOutlinesUseRoundDotsAndDashedBordersKeepUniformDashLengths()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "#dots{width:100px;height:60px;outline:6px dotted #000}" +
            "#border-dots{width:100px;height:50px;border:6px dotted #000}" +
            "#dashes{width:40px;height:43px;border:5px dashed #005588}" +
            "</style></head><body><div id='dots'></div>" +
            "<div id='border-dots'></div><div id='dashes'></div></body></html>");
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        var dotsElement = doc.ElementDescendants().First(element => element.GetAttr("id") == "dots");
        var dotsBox = LayoutHarness.BoxOf(root, dotsElement)!;
        var dotsBorder = dotsBox.BorderRect;
        float outlineX = dotsBorder.Left - 2f - 3f;
        float outlineY = dotsBorder.Top - 2f - 3f;
        int outlineDotY = (int)MathF.Round(outlineY);
        int outlineDotPixels = 0;
        for (int y = outlineDotY - 3; y <= outlineDotY + 3; y++)
        {
            int dark = 0;
            for (int x = (int)outlineX + 8; x < outlineX + 50f; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.R < 80 && pixel.G < 80 && pixel.B < 80)
                    dark++;
            }
            if (dark > outlineDotPixels)
            {
                outlineDotPixels = dark;
                outlineDotY = y;
            }
        }
        int dotStart = -1, dotEnd = -1;
        bool inDot = false;
        for (int x = (int)outlineX + 8; x < outlineX + 50f; x++)
        {
            var pixel = bitmap.GetPixel(x, outlineDotY);
            bool dark = pixel.R < 80 && pixel.G < 80 && pixel.B < 80;
            if (dark && !inDot) dotStart = x;
            if (!dark && inDot)
            {
                dotEnd = x - 1;
                break;
            }
            inDot = dark;
        }
        if (inDot && dotEnd < 0) dotEnd = (int)(outlineX + 50f) - 1;
        int dotCenterX = dotStart >= 0 && dotEnd >= dotStart
            ? (dotStart + dotEnd) / 2 : (int)outlineX;
        var dotCenter = bitmap.GetPixel(dotCenterX, outlineDotY);
        var dotCorner = bitmap.GetPixel(dotCenterX + 3, outlineDotY - 2);
        Check.That(dotCenter.R < 80 && dotCenter.G < 80 && dotCenter.B < 80,
            "dotted outline paints a solid dot at its center",
            $"center={dotCenter}, dotsFound={outlineDotPixels}");
        Check.That(dotCorner.R > 200 && dotCorner.G > 200 && dotCorner.B > 200,
            "dotted outline dots are round rather than square",
            dotCorner.ToString());

        var borderDotsElement = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "border-dots");
        var borderDotsRect = LayoutHarness.BoxOf(root, borderDotsElement)!.BorderRect;
        var dottedCorner = bitmap.GetPixel(
            (int)borderDotsRect.Left, (int)borderDotsRect.Top);
        int borderDotsY = (int)MathF.Round(borderDotsRect.Top + 3f);
        var dotWidths = new List<int>();
        int currentDotWidth = 0;
        bool insideDot = false;
        for (int x = (int)borderDotsRect.Left + 20;
             x < borderDotsRect.Right - 20; x++)
        {
            var pixel = bitmap.GetPixel(x, borderDotsY);
            bool dark = pixel.R < 80 && pixel.G < 80 && pixel.B < 80;
            if (dark)
            {
                insideDot = true;
                currentDotWidth++;
            }
            else if (insideDot)
            {
                dotWidths.Add(currentDotWidth);
                currentDotWidth = 0;
                insideDot = false;
            }
        }
        if (currentDotWidth > 0) dotWidths.Add(currentDotWidth);
        if (dotWidths.Count > 2)
        {
            dotWidths.RemoveAt(dotWidths.Count - 1);
            dotWidths.RemoveAt(0);
        }
        Check.That(dotWidths.Count >= 3 &&
                   dotWidths.Max() - dotWidths.Min() <= 1,
            "dotted border keeps dot size consistent along its straight side",
            $"dot widths=[{string.Join(",", dotWidths)}]");
        Check.That(dottedCorner.R > 140 && dottedCorner.G > 140 && dottedCorner.B > 140,
            "dotted border puts a round dot in the corner",
            dottedCorner.ToString());

        var dashElement = doc.ElementDescendants().First(element => element.GetAttr("id") == "dashes");
        var dashRect = LayoutHarness.BoxOf(root, dashElement)!.BorderRect;
        int sampleX = (int)(dashRect.Left + 2f);
        var runLengths = new List<int>();
        int run = 0;
        for (int y = (int)dashRect.Top; y < (int)dashRect.Bottom; y++)
        {
            var pixel = bitmap.GetPixel(sampleX, y);
            bool painted = pixel.B > 80 && pixel.R < 80;
            if (painted)
                run++;
            else if (run > 0)
            {
                runLengths.Add(run);
                run = 0;
            }
        }
        if (run > 0) runLengths.Add(run);
        Check.That(runLengths.Count >= 2 &&
                   runLengths.Max() - runLengths.Min() <= 1 &&
                   runLengths.Max() <= 11,
            "vertical dashed borders keep short, uniform dashes instead of oversized clipped runs",
            $"runs=[{string.Join(",", runLengths)}]");
        Check.Done();
    }

    [Fact]
    public void FractionalWordAdvancesDoNotCausePrematureWrapping()
    {
        const float containerWidth = 300f;
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><div id='width-test' " +
            "style='width:300px;font:16px Arial'>placeholder</div></body></html>");
        var container = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "width-test");
        var style = container.Style!;
        float wordWidth = InlineLayout.MeasureTextWidth("a", style);
        float spaceWidth = InlineLayout.MeasureTextWidth(" ", style);

        int wordCount = 0;
        float bestPreciseWidth = 0f;
        for (int count = 1; count <= 100; count++)
        {
            float preciseWidth = count * wordWidth + (count - 1) * spaceWidth;
            float roundedFragmentWidth =
                count * MathF.Ceiling(wordWidth) +
                (count - 1) * MathF.Ceiling(spaceWidth);
            if (preciseWidth < containerWidth - 0.5f &&
                roundedFragmentWidth > containerWidth)
            {
                wordCount = count;
                bestPreciseWidth = preciseWidth;
            }
        }

        Check.That(wordCount > 0,
            "test text distinguishes precise advances from rounding every inline fragment");
        if (wordCount > 0)
        {
            string text = string.Join(" ", Enumerable.Repeat("a", wordCount));
            var (wrappedDoc, wrappedRoot) = LayoutHarness.Parse(
                $"<html><body><div id='width-test' " +
                $"style='width:300px;font:16px Arial'>{text}</div></body></html>");
            var fragments = wrappedRoot.Descendants()
                .Where(box => box.TextRun == "a").ToList();
            Check.That(fragments.Count == wordCount &&
                       fragments.All(box => Math.Abs(box.Y - fragments[0].Y) < 0.01f),
                "fractional word widths that fit a 300px content box stay on one line",
                $"words={fragments.Count}/{wordCount}, preciseWidth={bestPreciseWidth:0.##}");
        }
        Check.Done();
    }

    [Fact]
    public void TextShadowIsPaintedBehindHeadingGlyphs()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><h1 id='welcome' style='color:#000;text-shadow:4px 4px #ff0000'>" +
            "Welcome to my home Page</h1></body></html>");
        var heading = doc.ElementDescendants().First(element => element.GetAttr("id") == "welcome");
        Check.That(heading.Style?.TextShadow == "4px 4px #ff0000",
            "heading receives its authored text-shadow value");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        int shadowPixels = 0;
        foreach (var box in root.Descendants().Where(box => box.Element == heading && box.TextRun != null))
        {
            var rect = box.ContentRect;
            int left = Math.Max(0, (int)rect.Left);
            int top = Math.Max(0, (int)rect.Top);
            int right = Math.Min(bitmap.Width, (int)Math.Ceiling(rect.Right + 6f));
            int bottom = Math.Min(bitmap.Height, (int)Math.Ceiling(rect.Bottom + 6f));
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.R > 120 && pixel.G < 80 && pixel.B < 80)
                        shadowPixels++;
                }
        }
        Check.That(shadowPixels > 10,
            "text-shadow produces visible red pixels offset from the heading text",
            $"red shadow pixels={shadowPixels}");
        Check.Done();
    }

    [Fact]
    public void ZeroOffsetTextShadowStaysBehindForegroundGlyphs()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><span id='layered' style='color:#00ff00;" +
            "text-shadow:0 0 0 #0000ff'>M</span></body></html>");
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        var run = root.Descendants()
            .First(box => box.TextRun == "M" && box.Element?.GetAttr("id") == "layered");
        var rect = run.ContentRect;
        int greenPixels = 0, bluePixels = 0;
        for (int y = Math.Max(0, (int)MathF.Floor(rect.Top));
             y < Math.Min(bitmap.Height, (int)MathF.Ceiling(rect.Bottom)); y++)
        for (int x = Math.Max(0, (int)MathF.Floor(rect.Left));
             x < Math.Min(bitmap.Width, (int)MathF.Ceiling(rect.Right)); x++)
        {
            var pixel = bitmap.GetPixel(x, y);
            if (pixel.G > pixel.R + 60 && pixel.G > pixel.B + 60)
                greenPixels++;
            if (pixel.B > pixel.R + 60 && pixel.B > pixel.G + 60)
                bluePixels++;
        }
        Check.That(greenPixels > 0 && bluePixels < greenPixels,
            "foreground glyph pixels remain above an exactly overlapping blue text shadow",
            $"green={greenPixels}, blue={bluePixels}");
        Check.Done();
    }

    [Fact]
    public void FocusedTextareaScrollbarTrackUsesAuthoredBackground()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><textarea id='message' rows='2' cols='20' " +
            "style='background-color:#ffff99'>one\ntwo\nthree\nfour\nfive\nsix\nseven\neight</textarea></body></html>");
        var textarea = doc.ElementDescendants().First(element => element.GetAttr("id") == "message");
        var box = LayoutHarness.BoxOf(root, textarea)!;

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        var renderer = new Renderer(LayoutHarness.Fonts, images, loader);
        using var bitmap = renderer.Render(root, doc, LayoutHarness.Fonts, images,
            800f, 600f, 0f, 0f, null, true, focusedElement: textarea);

        var face = box.ContentRect;
        int trackX = (int)(face.Right - 6f);
        var trackPixel = bitmap.GetPixel(trackX, (int)(face.Bottom - 4f));
        Check.That(trackPixel == Color.FromArgb(0xFF, 0xFF, 0x99),
            "focused textarea scrollbar track keeps the authored yellow field background",
            trackPixel.ToString());

        var thumbPixel = bitmap.GetPixel(trackX, (int)(face.Top + 8f));
        Check.That(thumbPixel.R < 180 && thumbPixel.G < 180 && thumbPixel.B < 180,
            "scrollbar thumb remains distinct from the focused field background",
            thumbPixel.ToString());
        Check.Done();
    }

    [Fact]
    public void RepaintingScrolledInputTextPreservesItsSunkenBezel()
    {
        using var bitmap = new Bitmap(48, 32);
        var rect = new RectangleF(4, 4, 40, 24);
        var background = Color.White;
        using var graphics = Graphics.FromBitmap(bitmap);
        using (var face = new SolidBrush(background))
            graphics.FillRectangle(face, rect);

        Renderer.PaintSunkenRect(graphics, rect, 2, background);

        // Horizontal input scrolling repaints the live text face on top of the
        // cached page. Repaint the native frame after that face repaint too.
        using (var face = new SolidBrush(background))
            graphics.FillRectangle(face, rect.Left + 2, rect.Top + 2,
                rect.Width - 4, rect.Height - 4);
        Renderer.PaintSunkenRect(graphics, rect, 2, background);

        var topEdge = bitmap.GetPixel(24, 4);
        var bottomEdge = bitmap.GetPixel(24, 27);
        Check.That(topEdge.R < 150 && topEdge.G < 150 && topEdge.B < 150 &&
                   bottomEdge.R > topEdge.R + 60 &&
                   bottomEdge.G > topEdge.G + 60 &&
                   bottomEdge.B > topEdge.B + 60,
            "repainting a horizontally scrolled input restores the dark/light 3D bezel edges",
            $"top={topEdge}, bottom={bottomEdge}");
        Check.Done();
    }

    [Fact]
    public void ControlOverlayTextDoesNotUseLegacyStrokeBoost()
    {
        var previousSettings = BrowserRuntime.Settings.Clone();
        try
        {
            BrowserRuntime.Apply(new UserSettings { EngineMode = RetroEngineMode.Retro96 });
            using var font = new Font(FontFamily.GenericSansSerif, 13f,
                FontStyle.Regular, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(Color.Black);
            using var format = new StringFormat
            {
                FormatFlags = StringFormatFlags.NoWrap,
                LineAlignment = StringAlignment.Center
            };
            using var boostedBitmap = new Bitmap(180, 32);
            using var overlayBitmap = new Bitmap(180, 32);
            using (var graphics = Graphics.FromBitmap(boostedBitmap))
                graphics.DrawString("Horizontal scroll", font, brush,
                    new RectangleF(0, 0, 180, 32), format);
            using (var graphics = Graphics.FromBitmap(overlayBitmap))
                graphics.DrawStringWithoutLegacyStrokeBoost("Horizontal scroll", font, brush,
                    new RectangleF(0, 0, 180, 32), format);

            static int CountInk(Bitmap bitmap)
            {
                int ink = 0;
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        var pixel = bitmap.GetPixel(x, y);
                        if (pixel.A > 0 && pixel.R < 220 && pixel.G < 220 && pixel.B < 220)
                            ink++;
                    }
                return ink;
            }

            Check.That(CountInk(boostedBitmap) > CountInk(overlayBitmap),
                "control overlay text omits the extra legacy embolden applied by ordinary rectangle draws",
                $"boosted={CountInk(boostedBitmap)}, overlay={CountInk(overlayBitmap)}");
        }
        finally
        {
            BrowserRuntime.Apply(previousSettings);
        }
        Check.Done();
    }

    [Fact]
    public void LegacyStrokeBoostDoesNotEmboldenMonospaceFonts()
    {
        var previousSettings = BrowserRuntime.Settings.Clone();
        try
        {
            BrowserRuntime.Apply(new UserSettings { EngineMode = RetroEngineMode.Retro96 });
            using var fonts = new FontCache();
            var monospace = fonts.Resolve(["Courier New", "monospace"], 16f, 400, false);
            var proportional = fonts.Resolve(["Arial", "sans-serif"], 16f, 400, false);

            Check.That(!monospace.LegacyStrokeBoost,
                "legacy rasterization preserves regular Courier weight");
            Check.That(proportional.LegacyStrokeBoost,
                "legacy stroke boost remains enabled for small proportional text");
        }
        finally
        {
            BrowserRuntime.Apply(previousSettings);
        }
        Check.Done();
    }

    [Fact]
    public void ParsedUrlPreservesExactlyOneTrailingDirectorySlash()
    {
        Check.That(
            ParsedUrl.Parse("http://spacejam.com/1996/").ToAbsolute() ==
            "http://spacejam.com/1996/",
            "address-bar directory URL does not gain a second trailing slash");
        Check.That(
            ParsedUrl.Parse("http://spacejam.com/1996").ToAbsolute() ==
            "http://spacejam.com/1996",
            "URL without a trailing slash remains slash-free");
        Check.That(
            ParsedUrl.Parse("http://spacejam.com/a//b///").ToAbsolute() ==
            "http://spacejam.com/a/b/",
            "duplicate path slashes normalize to one trailing slash");
        Check.Done();
    }

    [Fact]
    public void ParsedUrlNormalizesExtraSlashesBeforeHttpHost()
    {
        Check.That(
            ParsedUrl.Parse("http:///www.nowhereatall.comm").ToAbsolute() ==
            "http://www.nowhereatall.comm/",
            "an extra slash before an HTTP host is normalized instead of throwing");
        Check.That(
            ParsedUrl.Parse("https:////example.test/path").ToAbsolute() ==
            "https://example.test/path",
            "multiple extra slashes before an HTTPS host are normalized");
        Check.Done();
    }

    [Fact]
    public void DownscaledImagesUseMipmapFiltering()
    {
        using var source = new Bitmap(64, 64);
        using var target = new Bitmap(1, 1);
        for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
                source.SetPixel(x, y, ((x + y) & 1) == 0 ? Color.Black : Color.White);

        using (var graphics = Graphics.FromBitmap(target))
            graphics.DrawImage(source, 0, 0, 1, 1);

        var pixel = target.GetPixel(0, 0);
        Check.That(pixel.R is >= 112 and <= 143 && pixel.G is >= 112 and <= 143 &&
                   pixel.B is >= 112 and <= 143,
            "strong image downscaling averages high-frequency detail",
            $"pixel={pixel}");
        Check.Done();
    }

    [Fact]
    public void ZoomedImagesUseCubicFiltering()
    {
        using var source = new Bitmap(2, 2);
        source.SetPixel(0, 0, Color.Black);
        source.SetPixel(1, 0, Color.White);
        source.SetPixel(0, 1, Color.White);
        source.SetPixel(1, 1, Color.Black);
        using var target = new Bitmap(16, 16);
        using (var graphics = Graphics.FromBitmap(target))
        {
            graphics.ScaleTransform(8f, 8f);
            graphics.DrawImage(source, 0, 0, 2, 2);
        }

        int blendedPixels = 0;
        for (int y = 0; y < target.Height; y++)
            for (int x = 0; x < target.Width; x++)
            {
                byte red = target.GetPixel(x, y).R;
                if (red is > 0 and < 255)
                    blendedPixels++;
            }
        Check.That(blendedPixels > 0,
            "zoomed raster images blend neighboring source pixels",
            $"blendedPixels={blendedPixels}");
        Check.Done();
    }

    [Fact]
    public void ParserSurvivesThe1996Pages()
    {
        foreach (var file in new[] { "detector.html", "netscape1996.html", "dolekemp96.html", "theoldnet.html" })
        {
            string path = Path.Combine(TestPaths.Testdata, file);
            Check.That(File.Exists(path), $"{file} exists");
            if (!File.Exists(path)) continue;

            string html = File.ReadAllText(path);
            DomDocument? doc = null;
            Exception? ex = null;
            try { doc = HtmlParser.Parse(html, ParsedUrl.Parse("file:///C:/web/test.htm"), new CookieStore()); }
            catch (Exception e) { ex = e; }

            Check.That(ex == null, $"{file}: parse without exception", ex?.Message ?? "");
            if (doc == null) continue;

            var body = doc.ElementDescendants().FirstOrDefault(e => e.TagName == "body");
            Check.That(body != null, $"{file}: <body> inferred");
            if (body == null) continue;

            int visible = body.Descendants().OfType<DomElement>()
                .Count(e => e.TagName is "p" or "table" or "img" or "h1" or "h2" or "h3"
                    or "center" or "td" or "tr" or "form" or "b" or "font" or "a" or "marquee");
            Check.That(visible > 5, $"{file}: body has real content ({visible} visual elements)", $"only {visible}");
        }
        Check.Done();
    }

    [Fact]
    public void IrcChatPageParsesWithImagesAndIframe()
    {
        string path = Path.Combine(TestPaths.Testdata, "irc.html");
        Check.That(File.Exists(path), "irc.html exists");
        if (!File.Exists(path)) { Check.Done(); return; }

        string html = File.ReadAllText(path);
        DomDocument? doc = null;
        try { doc = HtmlParser.Parse(html, ParsedUrl.Parse("http://theoldnet.com/chat"), new CookieStore()); }
        catch (Exception e) { Check.That(false, "irc.html parses", e.Message); }

        var body = doc?.ElementDescendants().FirstOrDefault(e => e.TagName == "body");
        Check.That(body != null, "irc: <body> present");
        if (body == null) { Check.Done(); return; }

        var imgs = doc!.ElementDescendants().Where(e => e.TagName == "img").ToList();
        Check.That(imgs.Count == 3, "irc: 3 <img> elements in body", imgs.Count.ToString());
        Check.That(imgs.All(i => (i.GetAttr("src") ?? "").StartsWith("/images/")),
              "irc: image srcs preserved");
        Check.That(imgs.All(i => (i.GetAttr("src") ?? "").Trim().Length == (i.GetAttr("src") ?? "").Length),
              "irc: no trailing spaces in src (old netscape1996 poison)");

        var iframe = doc.ElementDescendants().FirstOrDefault(e => e.TagName == "iframe");
        Check.That(iframe != null, "irc: <iframe> element present");
        Check.That(iframe?.GetAttr("src") == "https://webchat.oftc.net/?channels=theoldnet",
              "irc: iframe src intact", iframe?.GetAttr("src") ?? "");

        var centers = doc.ElementDescendants().Count(e => e.TagName == "center");
        Check.That(centers == 2, "irc: both <center> blocks parsed", centers.ToString());

        var font = doc.ElementDescendants().FirstOrDefault(e => e.TagName == "font");
        Check.That(font?.GetAttr("color") == "white", "irc: <font color=white> parsed");
        Check.Done();
    }

    [Fact]
    public void ErrorPageUsesHtml401AndCss2Presentation()
    {
        string html = Retro96.Engine.ErrorPage.NetworkError("http://x.test/", "boom");
        Check.That(html.StartsWith("<!DOCTYPE HTML PUBLIC \"-//W3C//DTD HTML 4.01//EN\""),
              "shell: declares the HTML 4.01 Strict doctype");
        Check.That(html.Contains("<style type=\"text/css\">") &&
                   html.Contains(".page {") && html.Contains(".warning {"),
              "shell: presentation is provided by a CSS 2.0 stylesheet");
        Check.That(html.Contains("<div class=\"page\">") &&
                   html.Contains("<div class=\"titlebar\">") &&
                   html.Contains("<div class=\"content\">"),
              "shell: content uses standard structural HTML");

        var doc = HtmlParser.Parse(html, ParsedUrl.Parse("about:blank"), new CookieStore());
        StyleResolver.Resolve(doc, 800);
        var pageElement = doc.ElementDescendants().First(e => e.GetAttr("class") == "page");
        Check.That(pageElement.Style?.Width == 680f,
              "shell: stylesheet rules are parsed and applied by the browser engine");

        Check.That(html.Contains("<a href=\"retro96://home\">Home</a>"),
              "footer: provides the browser home link");

        foreach (var (name, page) in new[] {
            ("NotFound", Retro96.Engine.ErrorPage.NotFound("http://x.test/404")),
            ("Cert",     Retro96.Engine.ErrorPage.CertificateError("http://x.test/", "bad cert")),
            ("Timeout",  Retro96.Engine.ErrorPage.Timeout("http://x.test/")),
        })
        {
            Check.That(page.Contains("<!DOCTYPE HTML PUBLIC \"-//W3C//DTD HTML 4.01//EN\""),
                $"{name}: uses the HTML 4.01 Strict doctype");
            Check.That(page.Contains("<style type=\"text/css\">"),
                $"{name}: carries the CSS 2.0 presentation stylesheet");
        }

        string cert = Retro96.Engine.ErrorPage.CertificateError("http://x.test/", "bad");
        Check.That(cert.Contains("window.acceptCertRisk && window.acceptCertRisk()"),
              "cert page: onsubmit references the shell hook");
        Check.Done();
    }

    [Fact]
    public void ErrorPagesAvoidBlinkingAndScrollingDecorations()
    {
        var pages = new[]
        {
            Retro96.Engine.ErrorPage.NetworkError("http://x.test/", "offline"),
            Retro96.Engine.ErrorPage.DnsFailure("x.test"),
            Retro96.Engine.ErrorPage.CertificateError("https://x.test/", "bad certificate"),
            Retro96.Engine.ErrorPage.Timeout("http://x.test/"),
            Retro96.Engine.ErrorPage.TooManyRedirects("http://x.test/"),
            Retro96.Engine.ErrorPage.NotFound("http://x.test/missing"),
            Retro96.Engine.ErrorPage.AccessDenied("http://x.test/private"),
            Retro96.Engine.ErrorPage.ServerError("http://x.test/", "server error"),
            Retro96.Engine.ErrorPage.MalformedUrl("http://bad address"),
            Retro96.Engine.ErrorPage.ProxyError("proxy.x.test", "offline"),
            Retro96.Engine.ErrorPage.ProtocolNotSupported("gopher://x.test/", "gopher"),
            Retro96.Engine.ErrorPage.LocalFileNotFound("missing.html"),
            Retro96.Engine.ErrorPage.PluginRequired("application/x-demo", "Demo plugin"),
            Retro96.Engine.ErrorPage.NotSupported("demo feature"),
            Retro96.Engine.ErrorPage.FtpError("ftp://x.test/", "offline"),
            Retro96.Engine.ErrorPage.BadRequest("http://x.test/"),
            Retro96.Engine.ErrorPage.Unauthorized("http://x.test/"),
            Retro96.Engine.ErrorPage.ServiceUnavailable("http://x.test/"),
            Retro96.Engine.ErrorPage.GenericHttpError(418, "http://x.test/"),
            Retro96.Engine.ErrorPage.OutOfMemory()
        };

        Check.That(pages.All(page =>
                !page.Contains("<marquee", StringComparison.OrdinalIgnoreCase) &&
                !page.Contains("<blink", StringComparison.OrdinalIgnoreCase) &&
                !page.Contains("<font", StringComparison.OrdinalIgnoreCase) &&
                !page.Contains("<tt", StringComparison.OrdinalIgnoreCase) &&
                !page.Contains("bgcolor=", StringComparison.OrdinalIgnoreCase) &&
                !page.Contains("align=", StringComparison.OrdinalIgnoreCase) &&
                !page.Contains("valign=", StringComparison.OrdinalIgnoreCase)),
            "error pages avoid deprecated HTML presentation elements and attributes");
        Check.Done();
    }

    [Fact]
    public void GlyphSubstitutionTable()
    {
        string Sub(string s) => Retro96.Engine.Render.GlyphSubstitution.MapGlyphs(s);

        Check.That(Sub("\u25B6") == ">", "\u25B6 (black right triangle) → >");
        Check.That(Sub("\u25BA") == ">", "\u25BA (pointer) → >");
        Check.That(Sub("\u258C") == "|", "\u258C (left half block) → | (blue sliver)");
        Check.That(Sub("\u26A0 Warning") == "!! Warning", "\u26A0 (warning) → !!");
        Check.That(Sub("\u266A") == "~", "\u266A (note) → ~");
        Check.That(Sub("a\u2014b") == "a\u2014b", "em dash preserved");
        Check.That(Sub("x\u2022y") == "x" + Retro96.Engine.Render.GlyphSubstitution.LegacyBulletMarker + "y",
            "bullet is mapped to the renderer's stable legacy-bullet marker");
        Check.That(Sub("caf\u00E9") == "caf\u00E9", "Latin-1 accented preserved");
        Check.That(Sub("\u6F22\u5B57") == "\u6F22\u5B57",
            "CJK text remains intact for text-aware font fallback");
        Check.That(Sub("plain text 123") == "plain text 123", "ASCII untouched");
        Check.That(Sub(Sub("\u25B6\u266A")) == Sub("\u25B6\u266A"), "idempotent");
        Check.That(Sub("[X]\u2588") == "[X]#", "panel-title block substitutes");
        Check.That(Sub("\u2550\u2551") == "=|", "box drawing double line → =|");
        Check.Done();
    }

    [Fact]
    public void DetectorScriptExecutes()
    {
        string html = File.ReadAllText(Path.Combine(TestPaths.Testdata, "detector.html"));

        var scope = new JsScope();
        JsRuntime.PopulateGlobalScope(scope);

        var navigator = new JsObject();
        navigator.Set("appName", JsValue.From("Netscape"));
        navigator.Set("appVersion", JsValue.From("3.01 (Win95; I)"));
        navigator.Set("userAgent", JsValue.From("Mozilla/3.0 (compatible; Retro96/1.0; Windows 95)"));
        navigator.Set("platform", JsValue.From("Win32"));
        scope.Define("navigator", JsValue.FromObject(navigator));

        var interpreter = new JsInterpreter(scope, null, _ => { }, _ => { });
        interpreter.RegisterRuntimeBuiltins();

        var writeBuffer = new System.Text.StringBuilder();
        var document = new JsObject();
        document.Set("write", JsValue.FromFunction(new JsFunction((self, args) =>
        {
            foreach (var a in args) writeBuffer.Append(a.ToJsString());
            return JsValue.Undefined;
        }, scope, "write")));
        document.Set("writeln", JsValue.FromFunction(new JsFunction((self, args) =>
        {
            foreach (var a in args) writeBuffer.Append(a.ToJsString());
            writeBuffer.Append('\n');
            return JsValue.Undefined;
        }, scope, "writeln")));
        scope.Define("document", JsValue.FromObject(document));

        var doc = HtmlParser.Parse(html, ParsedUrl.Parse("file:///C:/web/detector.htm"), new CookieStore());
        var script = doc.ElementDescendants().FirstOrDefault(e => e.TagName == "script");
        var text = script?.Children.OfType<DomText>().FirstOrDefault()?.Data;
        Check.That(!string.IsNullOrEmpty(text), "script source extracted by tokenizer/parser",
            $"text length = {text?.Length ?? 0}");
        if (string.IsNullOrEmpty(text)) { Check.Done(); return; }

        Exception? ex = null;
        try { interpreter.ExecuteString(text); }
        catch (Exception e) { ex = e; }

        Check.That(ex == null, "detector script executes without fatal error", ex?.Message ?? "");
        string written = writeBuffer.ToString();
        Check.That(written.Contains("Raw Output for Legacy Browsers"),
            "document.write output streamed", written.Length == 0 ? "write buffer EMPTY" : "");
        Check.That(written.Contains("Netscape Navigator"),
            "sniffing produced Netscape Navigator (ua.indexOf chain works)",
            written.Length == 0 ? "" : "no match in: " + written[..Math.Min(200, written.Length)]);
        Check.Done();
    }

    [Fact]
    public void LocationAssignmentNavigates()
    {
        var scope = new JsScope();
        JsRuntime.PopulateGlobalScope(scope);

        string? navigatedTo = null;
        var interpreter = new JsInterpreter(scope, null, url => navigatedTo = url, _ => { });
        interpreter.RegisterRuntimeBuiltins();

        interpreter.ExecuteString(
            "function openpowerstart() { location = \"http://personal.netscape.com/custom/page/show_page.html\"; }");
        interpreter.ExecuteString("openpowerstart();");
        Check.That(navigatedTo == "http://personal.netscape.com/custom/page/show_page.html",
            "bare location = \"url\" navigates", navigatedTo ?? "(no navigation)");

        navigatedTo = null;
        interpreter.ExecuteString("setTimeout(\"location = 'http://x.test/page'\", 0);");
        interpreter.TickTimers();
        Check.That(navigatedTo == "http://x.test/page",
            "setTimeout(\"location='...'\") fires and navigates", navigatedTo ?? "(no navigation)");

        navigatedTo = null;
        var window = new JsObject();
        window.Set("location", JsValue.From("http://old.value/"));
        scope.Define("window", JsValue.FromObject(window));
        scope.GlobalFallback = window;
        interpreter.ExecuteString("window.location = \"http://y.test/win\";");
        Check.That(navigatedTo == "http://y.test/win",
            "window.location = \"url\" navigates", navigatedTo ?? "(no navigation)");
        Check.Done();
    }

    [Fact]
    public void MarqueeParsesAsBlockWithContent()
    {
        var doc = HtmlParser.Parse(
            "<html><body><marquee behavior=\"scroll\" direction=\"left\" scrollamount=\"3\" bgcolor=\"#ffff00\">Welcome to The Old Net!</marquee></body></html>",
            ParsedUrl.Parse("about:blank"), new CookieStore());

        var marquee = doc.ElementDescendants().FirstOrDefault(e => e.TagName == "marquee");
        Check.That(marquee != null, "marquee element parsed");
        Check.That(marquee?.GetAttr("behavior") == "scroll" &&
              marquee?.GetAttr("scrollamount") == "3" &&
              marquee?.GetAttr("bgcolor") == "#ffff00",
              "marquee attributes survive (behavior/scrollamount/bgcolor)");
        Check.That((marquee?.InnerText ?? "").Contains("Welcome to The Old Net!"),
            "marquee content present");
        Check.Done();
    }

    [Fact]
    public void MarqueeInTableCellUsesSingleLineHeight()
    {
        string text = string.Concat(Enumerable.Repeat("WELCOME TO CYBER-REALM ONLINE! ", 20));
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><table style='width:180px;table-layout:fixed'><tr><td>" +
            "<font face='Courier New, Courier, monospace' size='2' color='#FFFF00'>" +
            "<marquee behavior='scroll' direction='left' scrollamount='4'>" +
            text + "</marquee></font></td></tr></table></body></html>");
        var marqueeElement = doc.ElementDescendants().First(e => e.TagName == "marquee");
        var cellElement = doc.ElementDescendants().First(e => e.TagName == "td");
        var marquee = LayoutHarness.BoxOf(root, marqueeElement);
        var cell = LayoutHarness.BoxOf(root, cellElement);

        Check.That(marqueeElement.Style?.WhiteSpace == WhiteSpaceValue.Nowrap,
            "marquee content uses non-wrapping white-space");
        Check.That(marqueeElement.Style?.Overflow == OverflowValue.Hidden,
            "marquee clips its non-wrapping text to the banner width");
        Check.That(marquee != null && marquee.Height < 30f,
            "long marquee contributes one line to its table cell",
            $"marquee height={marquee?.Height}");
        Check.That(cell != null && cell.Height < 40f,
            "marquee table cell remains a single-line row",
            $"cell height={cell?.Height}");
        Check.That(root.Width <= 800.5f,
            "overflow-clipped marquee does not expand the document canvas",
            $"root width={root.Width}");
        Check.That(root.Descendants().Max(box => box.ScrollableRight) <= 800.5f,
            "marquee text does not expand the page's horizontal scroll extent",
            $"scrollable right={root.Descendants().Max(box => box.ScrollableRight)}");
        Check.Done();
    }

    [Fact]
    public void AnimatedGifSub20msFrameDelaysClampTo100ms()
    {
        // 90s strobing GIFs (christmas lights et al.) encoded per-frame
        // delays of 0-1 centiseconds. A naive engine plays them at that
        // literal rate (10 ms/frame → lightning-speed animation at the
        // 60 Hz paint cadence); Netscape, IE5 and Chromium clamp them to
        // 100 ms. GIF89a built byte-exactly here so no fixture file or
        // external encoder is needed.
        byte[] gif = BuildGif89a(new[] { 0, 1, 10, 40, 200 });

        var decoded = ImageDecoder.Decode(gif, "image/gif");
        try
        {
            Check.That(!decoded.IsBroken && decoded.Frames.Count == 5,
                "five-frame GIF89a decodes with all frames",
                $"frames={decoded.Frames.Count} broken={decoded.IsBroken}");
            Check.That(decoded.IsAnimated, "multi-frame GIF is marked animated");
            Check.That(decoded.DelaysMs.Count == 5 &&
                       decoded.DelaysMs[0] == 100 && decoded.DelaysMs[1] == 100 &&
                       decoded.DelaysMs[2] == 100 &&
                       decoded.DelaysMs[3] == 400 && decoded.DelaysMs[4] == 2000,
                "0/1-cs strobing delays clamp to 100 ms, ≥ 20 ms delays pass through",
                string.Join(",", decoded.DelaysMs));
        }
        finally
        {
            foreach (var frame in decoded.Frames) frame.Dispose();
        }

        // The runtime sampler applies the same clamp (cached entries from
        // before the decoder gained the rule must not strobe either).
        Check.That(ImageDecoder.NormalizeFrameDelay(0) == 100 &&
                   ImageDecoder.NormalizeFrameDelay(10) == 100 &&
                   ImageDecoder.NormalizeFrameDelay(19) == 100 &&
                   ImageDecoder.NormalizeFrameDelay(20) == 20 &&
                   ImageDecoder.NormalizeFrameDelay(40) == 40,
            "NormalizeFrameDelay: < 20 ms becomes 100 ms, everything else is untouched");
        Check.Done();
    }

    /// <summary>Minimal multi-frame GIF89a with 4×4 frames of solid colour
    /// and the given per-frame GCE delays in centiseconds. Hand-built so the
    /// test owns the exact delay values on the wire (LZW stream replicated
    /// from a real encoder's output for a 4×4 solid image).</summary>
    private static byte[] BuildGif89a(int[] delaysCentiseconds)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write("GIF89a"u8);
            w.Write((ushort)4); w.Write((ushort)4);   // logical screen 4×4
            w.Write((byte)0x80);                       // GCT flag, 2 entries
            w.Write((byte)0); w.Write((byte)0);        // bg, aspect
            w.Write(new byte[] { 255, 0, 0, 0, 0, 255 });  // red, blue

            w.Write((byte)0x21); w.Write((byte)0xFF); w.Write((byte)11);
            w.Write("NETSCAPE2.0"u8);
            w.Write((byte)3); w.Write((byte)1); w.Write((ushort)0); w.Write((byte)0);

            for (int i = 0; i < delaysCentiseconds.Length; i++)
            {
                w.Write((byte)0x21); w.Write((byte)0xF9); w.Write((byte)4);
                w.Write((byte)0x08);                    // disposal 2 (restore bg)
                w.Write((ushort)delaysCentiseconds[i]); // delay in 1/100 s
                w.Write((byte)0);                       // no transparent index
                w.Write((byte)0);
                w.Write((byte)0x2C);
                w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)4); w.Write((ushort)4);
                w.Write((byte)0);                       // no LCT
                w.Write((byte)8);                       // LZW min code size
                w.Write((byte)10);                      // one data block
                w.Write(new byte[] { 0x00, 0x01, 0x08, 0x1C, 0x48, 0xB0, 0x20, 0x80, 0x80, 0x80 });
                w.Write((byte)0);                       // block terminator
            }
            w.Write((byte)0x3B);
        }
        return ms.ToArray();
    }

    [Fact]
    public void SvgImagesDecodeToTheirIntrinsicSize()
    {
        const string svg = "<svg xmlns='http://www.w3.org/2000/svg' width='100' height='120' viewBox='0 0 100 120'>" +
            "<rect width='100' height='120' fill='#000066'/>" +
            "<rect x='10' y='10' width='80' height='100' fill='#00ff00'/>" +
            "</svg>";
        var decoded = ImageDecoder.Decode(
            System.Text.Encoding.UTF8.GetBytes(svg), "image/svg+xml");
        Check.That(!decoded.IsBroken && decoded.Frames.Count == 1,
            "valid SVG image decodes as one frame");
        if (decoded.Frames.Count == 1)
        {
            using var image = decoded.Frames[0];
            Check.That(image.Width == 100 && image.Height == 120,
                "SVG intrinsic dimensions are preserved",
                $"decoded size={image.Width}x{image.Height}");
            var raster = image.GetSkImage();
            Check.That(raster.Width == 400 && raster.Height == 480,
                "SVG is rasterized at high resolution without changing layout size",
                $"raster size={raster.Width}x{raster.Height}");
            var background = image.GetPixel(5, 5);
            var foreground = image.GetPixel(50, 60);
            Check.That(background.B == 102 && foreground.G == 255,
                "SVG vector content is rasterized into pixels",
                $"background={background}, foreground={foreground}");
        }
        else
        {
            foreach (var frame in decoded.Frames) frame.Dispose();
        }
        Check.Done();
    }

    [Fact]
    public void FileUrlResolution()
    {
        var baseFile = ParsedUrl.Parse("file:///C:/web/dolekemp96.htm");
        Check.That(baseFile.Scheme == "file", "file: URL parses with scheme");

        // Drive-letter URL → native path. Windows keeps its native form;
        // other hosts map it to a rooted path (File APIs report not-found).
        string expectedLocal = OperatingSystem.IsWindows()
            ? "C:\\web\\dolekemp96.htm"
            : "/C:/web/dolekemp96.htm";
        var local = FileUrls.LocalPathFromFileUrl(baseFile);
        Check.That(local == expectedLocal,
            "canonical drive file URL maps to a native path", local ?? "(null)");

        var resolved = FileUrls.Resolve(baseFile, "assets/photo one.gif");
        Check.That(resolved == "file:///C:/web/assets/photo%20one.gif",
            "relative local link resolves canonically and escapes spaces", resolved);

        var fragment = FileUrls.Resolve(baseFile, "#features");
        Check.That(fragment == "file:///C:/web/dolekemp96.htm#features",
            "same-document file fragment keeps the canonical file URL", fragment);

        // file://server/share/... is UNC on Windows, a plain rooted path
        // on POSIX hosts (there is no such filesystem object either way).
        string expectedUnc = OperatingSystem.IsWindows()
            ? "\\\\server\\share\\sites\\home.html"
            : "/server/share/sites/home.html";
        var unc = FileUrls.LocalPathFromFileUrl(
            ParsedUrl.Parse("file://server/share/sites/home.html"));
        Check.That(unc == expectedUnc,
            "host-style file URL maps to a host filesystem path", unc ?? "(null)");

        var original = FileUrls.CanonicalFileUrl("C:\\Docs\\Retro Pages\\index.html");
        Check.That(original == "file:///C:/Docs/Retro%20Pages/index.html",
            "Windows path canonicalises to one file URL form", original);

        Check.That(FileUrls.TryResolveAddressBarInput(
                "C:\\Docs\\Retro Pages\\index.html", null, out var addressBarUrl) &&
            addressBarUrl == "file:///C:/Docs/Retro%20Pages/index.html",
            "absolute Windows paths are first-class address-bar navigation targets",
            addressBarUrl);

        // POSIX hosts: absolute /paths and sloppy multi-slash file: URLs
        // normalise instead of degrading into bogus UNC paths.
        if (!OperatingSystem.IsWindows())
        {
            Check.That(FileUrls.TryResolveAddressBarInput(
                    "/var/www/pages/site.html", null, out var posixUrl) &&
                posixUrl == "file:///var/www/pages/site.html",
                "absolute POSIX paths are first-class address-bar navigation targets",
                posixUrl);

            var sloppy = ParsedUrl.Parse("file:////var/www/pages/index.html");
            Check.That(FileUrls.LocalPathFromFileUrl(sloppy) == "/var/www/pages/index.html",
                "extra-slash file URLs normalise to a rooted POSIX path",
                FileUrls.LocalPathFromFileUrl(sloppy));
        }
        Check.Done();
    }

    [Fact]
    public void UnsupportedActiveXObjectLaysOutNestedImageFallback()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><h3>object nesting and fallback</h3>" +
            "<object classid='clsid:unsupported' width='200' height='40'>" +
            "<object data='dot16.png' type='image/png' width='64' height='48'></object>" +
            "</object><img src='dot16.png' width='16' height='16'></body></html>");
        var objects = doc.ElementDescendants()
            .Where(e => e.TagName == "object").ToArray();
        var outer = objects[0].LayoutBox;
        var fallback = objects[1].LayoutBox;
        var directImage = doc.ElementDescendants().First(e => e.TagName == "img").LayoutBox;

        Check.That(outer?.BoxType == BoxType.InlineBlock,
            "unsupported ActiveX object becomes a fallback container");
        Check.That(fallback?.BoxType == BoxType.Replaced &&
                   outer?.Children.Contains(fallback) == true,
            "nested image object remains in the layout tree",
            fallback?.BoxType.ToString() ?? "(missing)");
        Check.That(fallback != null && fallback.Width == 64f && fallback.Height == 48f,
            "nested image keeps its explicit dimensions",
            $"{fallback?.Width}x{fallback?.Height}");
        Check.That(fallback != null && root.Descendants().Contains(fallback),
            "fallback image is reachable by the renderer");
        Check.That(outer != null && fallback != null &&
                   fallback.X >= outer.X && fallback.Y >= outer.Y && fallback.Y > 0f,
            "nested image is laid out at the fallback object's document position",
            $"outer=({outer?.X},{outer?.Y}), fallback=({fallback?.X},{fallback?.Y})");
        Check.That(directImage != null && directImage.Width == 16f && directImage.Height == 16f,
            "explicit IMG width and height both reach the content box",
            $"{directImage?.Width}x{directImage?.Height}");
        Check.Done();
    }

    // ─────────────────────────────────────────────────────────────────
    // Task 9 (Layout integration) — 1999 layout/render features:
    // DomElement↔LayoutBox wiring, IE5 quirks box model, min/max clamping,
    // generated content, outline, optgroup rows, collapsed borders,
    // table-layout:fixed, vertical-align lengths, caption-side,
    // empty-cells, marquee script-event hook.
    // ─────────────────────────────────────────────────────────────────

    [Fact]
    public void LayoutBoxWiringPublishesPrincipalBox()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><div id='d' style='width:180px'>x</div>" +
            "<p id='p'>para</p></body></html>");
        var div = doc.ElementDescendants().First(e => e.GetAttr("id") == "d");
        var p = doc.ElementDescendants().First(e => e.GetAttr("id") == "p");
        var body = doc.ElementDescendants().First(e => e.TagName == "body");

        Check.That(div.LayoutBox != null, "div's principal box is published on DomElement.LayoutBox");
        Check.That(div.Box != null && ReferenceEquals(div.Box, div.LayoutBox),
            "the legacy DomElement.Box slot mirrors LayoutBox (DomBindings offset* reads it)");
        Check.That(ReferenceEquals(LayoutHarness.BoxOf(root, div), div.LayoutBox),
            "the published box IS the box in the layout tree");
        Check.That(p.LayoutBox != null && body.LayoutBox != null,
            "paragraph and body boxes are published too");
        var oldPBox = p.LayoutBox;

        // Re-layout reassigns a FRESH box (no stale geometry for JS reads)
        // when a mutation happened — and under incremental layout a clean
        // tree legitimately keeps its boxes (that reuse IS the feature).
        var root2 = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        if (Environment.GetEnvironmentVariable("RETRO96_INCREMENTAL_LAYOUT") != "0")
        {
            Check.That(ReferenceEquals(p.LayoutBox, oldPBox),
                "incremental: a clean pass keeps the existing box (reuse)");
            Check.That(ReferenceEquals(LayoutHarness.BoxOf(root2, p), p.LayoutBox),
                "the kept reference matches the returned tree");
        }
        else
        {
            Check.That(p.LayoutBox != null && !ReferenceEquals(p.LayoutBox, oldPBox),
                "a new layout pass publishes a fresh box");
            Check.That(ReferenceEquals(LayoutHarness.BoxOf(root2, p), p.LayoutBox),
                "the fresh reference matches the new tree");
        }

        // An element whose box is DROPPED (display:none) loses its reference
        // instead of keeping stale geometry.  The style mutation must be
        // visible to the invalidation system, so write it through the DOM
        // attribute (the supported mutation surface) rather than poking the
        // shared ComputedStyle object in place.
        div.SetAttr("style", "width:180px;display:none");
        // A style-attribute write is consumed by the style resolver (the
        // canvas always resolves before relayout); layout then drops the
        // box.  Incremental mode restyles inside the pass itself.
        StyleResolver.Resolve(doc, 800);
        var root3 = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        Check.That(div.LayoutBox == null && div.Box == null,
            "display:none clears the stale box reference");
        Check.That(LayoutHarness.BoxOf(root3, div) == null,
            "display:none removes the box from the tree");
        Check.Done();
    }

    [Fact]
    public void Ie5BoxModelPersonaTreatsAuthoredWidthAsBorderBox()
    {
        try
        {
            BrowserRuntime.Apply(new UserSettings { EngineMode = RetroEngineMode.InternetExplorer5 });
            var (doc, root) = LayoutHarness.Parse(
                "<html><body><div id='quirk' style='width:200px;height:100px;padding:10px;border:5px solid black'>x</div>" +
                "<img id='iq' src=\"data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7\" " +
                "style='width:100px;height:40px;border:2px solid black;padding:6px'></body></html>");
            var quirk = LayoutHarness.BoxOf(root,
                doc.ElementDescendants().First(e => e.GetAttr("id") == "quirk"))!;
            var img = LayoutHarness.BoxOf(root,
                doc.ElementDescendants().First(e => e.GetAttr("id") == "iq"))!;

            Check.That(Math.Abs(quirk.BorderRect.Width - 200f) < 0.5f,
                "IE5 quirks: authored CSS width IS the border-box width (padding+border inside)",
                $"borderBox={quirk.BorderRect.Width:0.#}");
            Check.That(Math.Abs(quirk.BorderRect.Height - 100f) < 0.5f,
                "IE5 quirks: authored CSS height IS the border-box height",
                $"borderBox={quirk.BorderRect.Height:0.#}");
            // offsetWidth/offsetHeight read exactly this border box.
            Check.That(Math.Abs((doc.ElementDescendants().First(e => e.GetAttr("id") == "quirk").LayoutBox!.BorderRect.Width) - 200f) < 0.5f,
                "offsetWidth via DomElement.LayoutBox = 200");

            Check.That(Math.Abs(img.BorderRect.Width - 100f) < 0.5f,
                "IE5 img quirk: margin+border+width+border — padding never participates",
                $"borderBox={img.BorderRect.Width:0.#}");

            var (strictDoc, strictRoot) = LayoutHarness.Parse(
                "<!DOCTYPE HTML PUBLIC \"-//W3C//DTD HTML 4.01//EN\" " +
                "\"http://www.w3.org/TR/html4/strict.dtd\">" +
                "<html><body><div id='strict' " +
                "style='width:200px;padding:10px;border:5px solid black'>x</div></body></html>");
            var strictBox = LayoutHarness.BoxOf(strictRoot,
                strictDoc.ElementDescendants().First(e => e.GetAttr("id") == "strict"))!;
            Check.That(strictDoc.QuirksMode == "strict" &&
                       Math.Abs(strictBox.BorderRect.Width - 230f) < 0.5f,
                "IE5 standards mode uses the CSS content-box model",
                $"mode={strictDoc.QuirksMode}, borderBox={strictBox.BorderRect.Width:0.#}");

            // The W3C content-box model in the union persona.
            BrowserRuntime.Apply(new UserSettings { EngineMode = RetroEngineMode.Retro96 });
            var (doc2, root2) = LayoutHarness.Parse(
                "<html><body><div id='std' style='width:200px;padding:10px;border:5px solid black'>x</div></body></html>");
            var std = LayoutHarness.BoxOf(root2,
                doc2.ElementDescendants().First(e => e.GetAttr("id") == "std"))!;
            Check.That(Math.Abs(std.BorderRect.Width - 230f) < 0.5f,
                "union persona keeps the W3C box model (content 200 + padding 20 + border 10)",
                $"borderBox={std.BorderRect.Width:0.#}");
        }
        finally
        {
            BrowserRuntime.Apply(new UserSettings());   // default persona restore
        }
        Check.Done();
    }

    [Fact]
    public void MinMaxWidthHeightClampBlockSizes()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body>" +
            "<div id='capped' style='max-width:120px'>some wide auto content</div>" +
            "<div id='floored' style='width:50px;min-width:200px'>x</div>" +
            "<div id='pctcapped' style='max-width:25%'>more wide auto content</div>" +
            "<div id='hfloored' style='min-height:80px'>short</div>" +
            "<div id='hcapped' style='height:300px;max-height:40px'>x</div>" +
            "</body></html>");
        LayoutBox BoxFor(string id) => LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == id))!;

        Check.That(Math.Abs(BoxFor("capped").BorderRect.Width - 120f) < 1f,
            "max-width clamps the auto-stretched block",
            $"width={BoxFor("capped").BorderRect.Width:0.#}");
        Check.That(Math.Abs(BoxFor("floored").BorderRect.Width - 200f) < 1f,
            "min-width raises an authored 50px width to 200px",
            $"width={BoxFor("floored").BorderRect.Width:0.#}");
        // 25% of the body content width (800 − 2×10 body margins = 780)
        Check.That(Math.Abs(BoxFor("pctcapped").BorderRect.Width - 195f) < 1.5f,
            "percentage max-width resolves against the containing block",
            $"width={BoxFor("pctcapped").BorderRect.Width:0.#}");
        Check.That(BoxFor("hfloored").BorderRect.Height >= 79f,
            "min-height raises the content height",
            $"height={BoxFor("hfloored").BorderRect.Height:0.#}");
        Check.That(Math.Abs(BoxFor("hcapped").BorderRect.Height - 40f) < 1f,
            "max-height caps an authored 300px height",
            $"height={BoxFor("hcapped").BorderRect.Height:0.#}");
        Check.Done();
    }

    [Fact]
    public void MinMaxConstraintsNeverOverrideLargerResolvedSizes()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body>" +
            "<div id='automin' style='min-width:200px'>x</div>" +
            "<div id='tallmin' style='min-height:20px'><p>a</p><p>b</p><p>c</p><p>d</p></div>" +
            "</body></html>");
        LayoutBox BoxFor(string id) => LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == id))!;

        // The auto stretch (780px body content) is LARGER than the 200px
        // floor — the stretch wins, min-width does not shrink the block.
        Check.That(BoxFor("automin").BorderRect.Width > 700f,
            "min-width never shrinks an auto width that already exceeds it",
            $"width={BoxFor("automin").BorderRect.Width:0.#}");

        // Content taller than the min-height floor grows past it (the floor
        // is not mistaken for an authored height).
        var contentH = 0f;
        foreach (var child in BoxFor("tallmin").Children)
            contentH = Math.Max(contentH, child.BorderRect.Bottom - BoxFor("tallmin").Y);
        Check.That(BoxFor("tallmin").BorderRect.Height >= contentH - 1f &&
                  BoxFor("tallmin").BorderRect.Height > 20f,
            "min-height raises but never caps taller content",
            $"height={BoxFor("tallmin").BorderRect.Height:0.#} content={contentH:0.#}");
        Check.Done();
    }

    [Fact]
    public void GeneratedBeforeAfterContentFlowsAsTextRuns()
    {
        // Author rules (StyleResolver already routes :before/:after into the
        // GeneratedBefore/GeneratedAfter slots) — independent of any Q UA
        // defaults, which the main agent seeds separately.
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "#t:before { content: \"[\" } " +
            "#t:after { content: attr(suffix) } " +
            "#blk:before { content: 'AB' }" +
            "</style></head><body>" +
            "<p><span id='t' suffix='END'>mid</span></p>" +
            "<div id='blk'>word</div>" +
            "</body></html>");
        var span = doc.ElementDescendants().First(e => e.GetAttr("id") == "t");
        var blk = doc.ElementDescendants().First(e => e.GetAttr("id") == "blk");

        var runs = root.Descendants()
            .Where(b => b.Element == span && !string.IsNullOrEmpty(b.TextRun))
            .ToList();
        Check.That(runs.Count == 3,
            ":before run + element content + :after run", $"runs={runs.Count}");
        Check.That(runs[0].TextRun == "[",
            "the :before string token flows as the FIRST text run", runs[0].TextRun ?? "");
        Check.That(runs[1].TextRun == "mid",
            "the element's own content sits between the generated runs", runs[1].TextRun ?? "");
        Check.That(runs[2].TextRun == "END",
            ":after attr(suffix) emits the element's attribute value", runs[2].TextRun ?? "");
        Check.That(runs[0].X < runs[1].X && runs[1].X < runs[2].X,
            "generated runs flow in inline document order");

        var blkRuns = LayoutHarness.BoxOf(root, blk)!.Children
            .Where(b => !string.IsNullOrEmpty(b.TextRun)).ToList();
        Check.That(blkRuns.Count == 2 && blkRuns[0].TextRun == "AB",
            "block elements get their :before run inside the block box",
            blkRuns.Count > 0 ? blkRuns[0].TextRun ?? "" : "(none)");
        Check.Done();
    }

    [Fact]
    public void HiddenGeneratedAfterContentIsNotPainted()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "#clearfix:after{content:'.';display:block;height:0;clear:both;visibility:hidden}" +
            "</style></head><body><div id='clearfix'>Visible</div></body></html>");
        var element = doc.ElementDescendants().First(e => e.GetAttr("id") == "clearfix");
        var generatedDot = root.Descendants().First(box =>
            box.Element == element && box.TextRun == "." &&
            ReferenceEquals(box.StyleOverride, element.Style?.GeneratedAfter));
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        int darkPixels = 0;
        int left = Math.Max(0, (int)MathF.Floor(generatedDot.X));
        int right = Math.Min(bitmap.Width, (int)MathF.Ceiling(generatedDot.X + generatedDot.Width));
        int top = Math.Max(0, (int)MathF.Floor(generatedDot.Y - 2f));
        int bottom = Math.Min(bitmap.Height,
            (int)MathF.Ceiling(generatedDot.Y + generatedDot.Height + 2f));
        for (int y = top; y < bottom; y++)
        for (int x = left; x < right; x++)
        {
            var pixel = bitmap.GetPixel(x, y);
            if (pixel.R < 100 && pixel.G < 100 && pixel.B < 100)
                darkPixels++;
        }

        Check.That(generatedDot.StyleOverride?.Visibility == VisibilityValue.Hidden,
            "generated clearfix text retains visibility:hidden");
        Check.That(darkPixels == 0,
            "visibility:hidden suppresses generated pseudo-element paint",
            $"dark pixels in generated text bounds={darkPixels}");
        Check.Done();
    }

    [Fact]
    public void OutlinePaintsRingAroundBorderBox()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body>" +
            "<div id='red' style='width:100px;height:60px;border:2px solid black;outline:4px solid #ff0000'></div>" +
            "<div id='plain' style='width:100px;height:60px;border:2px solid black'></div>" +
            "<div id='inv' style='width:100px;height:60px;outline-width:3px;outline-style:solid;outline-color:invert'></div>" +
            "</body></html>");
        var elements = doc.ElementDescendants().Where(e => e.GetAttr("id") != null)
            .ToDictionary(e => e.GetAttr("id")!, e => e);

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        var red = LayoutHarness.BoxOf(root, elements["red"])!.BorderRect;
        var plain = LayoutHarness.BoxOf(root, elements["plain"])!.BorderRect;
        var inv = LayoutHarness.BoxOf(root, elements["inv"])!.BorderRect;

        // Outline band: 2px offset from the border edge, stroke outward.
        var redPixel = bitmap.GetPixel(
            (int)(red.Left + red.Width / 2f), (int)(red.Top - 4f));
        Check.That(redPixel.R > 200 && redPixel.G < 80 && redPixel.B < 80,
            "outline paints its authored colour 2px outside the border box", redPixel.ToString());

        var plainPixel = bitmap.GetPixel(
            (int)(plain.Left + plain.Width / 2f), (int)(plain.Top - 4f));
        Check.That(plainPixel.R > 240 && plainPixel.G > 240 && plainPixel.B > 240,
            "no outline declaration leaves the band unpainted", plainPixel.ToString());

        var invPixel = bitmap.GetPixel(
            (int)(inv.Left + inv.Width / 2f), (int)(inv.Top - 3.5f));
        Check.That(invPixel.R < 90 && invPixel.G < 90 && invPixel.B < 90,
            "outline-color: invert paints black", invPixel.ToString());
        Check.Done();
    }

    [Fact]
    public void OptgroupRowsRenderAsHeadersWithIndentedOptions()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><select id='s' size='6'>" +
            "<optgroup label='Colors'><option>Red</option><option>Blue</option></optgroup>" +
            "<option>Plain</option></select></body></html>");
        var select = doc.ElementDescendants().First(e => e.GetAttr("id") == "s");

        var rows = SelectRowModel.Build(select);
        Check.That(rows.Count == 4,
            "group header + 2 grouped options + 1 loose option", $"rows={rows.Count}");
        Check.That(rows[0].IsGroupHeader && rows[0].Option == null && rows[0].Label == "Colors",
            "the OPTGROUP header row carries the LABEL attribute and is non-selectable",
            $"label='{rows[0].Label}'");
        Check.That(SelectRowModel.FindSelectableRow(rows, 0, 1) == 1 &&
                   SelectRowModel.FindSelectableRow(rows, 3, 1) == 3 &&
                   SelectRowModel.FindSelectableRow(rows, 0, -1) == -1,
            "forward and backward keyboard navigation skips group headers");
        Check.That(!rows[1].IsGroupHeader && rows[1].Option != null &&
                   Math.Abs(rows[1].Indent - SelectRowModel.GroupIndent) < 0.01f,
            "options inside a group indent by 12px");
        Check.That(Math.Abs(rows[3].Indent) < 0.01f,
            "loose options are not indented");

        // Rendered geometry: the grouped option's text starts ~12px right of
        // the group header's text; the loose option aligns with the header.
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        var face = LayoutHarness.BoxOf(root, select)!.ContentRect;
        float rowH = face.Height / 6f;

        int LeftmostInk(float y0, float y1)
        {
            for (int x = (int)face.X; x < (int)face.Right - 2; x++)
                for (int y = (int)y0; y <= (int)y1; y++)
                {
                    var p = bitmap.GetPixel(x, y);
                    if (p.A > 0 && p.R < 100 && p.G < 100 && p.B < 100)
                        return x;
                }
            return -1;
        }

        int headerX = LeftmostInk(face.Y + rowH * 0.15f, face.Y + rowH * 0.85f);
        int groupedX = LeftmostInk(face.Y + rowH * 1.15f, face.Y + rowH * 1.85f);
        int plainX = LeftmostInk(face.Y + rowH * 3.15f, face.Y + rowH * 3.85f);
        Check.That(headerX > 0 && groupedX > 0 && plainX > 0,
            "header, grouped option and loose option all render text",
            $"headerX={headerX} groupedX={groupedX} plainX={plainX}");
        if (headerX <= 0 || groupedX <= 0 || plainX <= 0) { Check.Done(); return; }

        Check.That(groupedX - headerX >= 10,
            "the option inside the group is indented right of the header label",
            $"Δ={groupedX - headerX}");
        Check.That(Math.Abs(plainX - headerX) <= 3,
            "the loose option aligns with the un-indented header label",
            $"Δ={plainX - headerX}");
        Check.Done();
    }

    [Fact]
    public void OptionLabelAttributeSuppliesDisplayedText()
    {
        var (doc, _) = LayoutHarness.Parse(
            "<html><body><select><option>London</option>" +
            "<option label='Paris (label attr)' selected>Paris</option></select></body></html>");
        var options = doc.ElementDescendants().Where(e => e.TagName == "option").ToList();
        var selected = options.FirstOrDefault(option => option.HasAttr("selected"));
        Check.That(selected != null && SelectRowModel.OptionLabel(selected) == "Paris (label attr)",
            "the selected option is preserved and its label attribute supplies closed-face text",
            selected == null ? "no selected option" : SelectRowModel.OptionLabel(selected));
        Check.Done();
    }

    [Fact]
    public void ImageInputBorderAttributeReservesBorderWidth()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><input type='image' src='missing.gif' width='40' height='20' border='1'></body></html>");
        var imageInput = doc.ElementDescendants().First(e =>
            e.TagName == "input" && e.GetAttr("type") == "image");
        var box = LayoutHarness.BoxOf(root, imageInput);
        Check.That(box != null && box.BorderTop == 1f && box.BorderLeft == 1f &&
                   box.BorderBottom == 1f && box.BorderRight == 1f,
            "border=1 on an image input sets all four border widths");
        Check.Done();
    }

    [Fact]
    public void FieldsetGetsDefaultGrooveBorder()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><fieldset><legend>Contact</legend><input></fieldset></body></html>");
        var fieldset = doc.ElementDescendants().First(e => e.TagName == "fieldset");
        var box = LayoutHarness.BoxOf(root, fieldset);
        Check.That(box != null && box.BorderTop == 2f && box.BorderLeft == 2f,
            "fieldset UA styles reserve a 2px border");
        Check.That(fieldset.Style?.BorderTopStyle == BorderStyleValue.Groove,
            "fieldset UA border uses the native groove style");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        if (box != null)
        {
            var pixel = bitmap.GetPixel((int)(box.BorderRect.Left + 0.5f),
                (int)(box.BorderRect.Top + box.BorderRect.Height * 0.75f));
            Check.That(pixel.R < 240 || pixel.G < 240 || pixel.B < 240,
                "fieldset border is visibly painted", pixel.ToString());
        }
        Check.Done();
    }

    [Fact]
    public void LegacyTableBevelKeepsContrastAcrossItsCorners()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body bgcolor='#123456'><table id='counter' align='left' " +
            "bgcolor='grey' cellpadding='3' cellspacing='0' border='2'>" +
            "<tr><td bgcolor='black'>7,690,934 Visitors</td></tr></table></body></html>");
        var table = doc.ElementDescendants().First(element =>
            element.GetAttr("id") == "counter");
        var box = LayoutHarness.BoxOf(root, table)!;
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        static float Luminance(Color color)
        {
            static float Channel(int value)
            {
                float s = value / 255f;
                return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
            }

            return 0.2126f * Channel(color.R) +
                   0.7152f * Channel(color.G) +
                   0.0722f * Channel(color.B);
        }

        var rect = box.BorderRect;
        var cornerPixels = new[]
        {
            bitmap.GetPixel((int)MathF.Floor(rect.Left), (int)MathF.Floor(rect.Top)),
            bitmap.GetPixel((int)MathF.Ceiling(rect.Right) - 1, (int)MathF.Floor(rect.Top)),
            bitmap.GetPixel((int)MathF.Floor(rect.Left), (int)MathF.Ceiling(rect.Bottom) - 1),
            bitmap.GetPixel((int)MathF.Ceiling(rect.Right) - 1, (int)MathF.Ceiling(rect.Bottom) - 1)
        };
        float faceLuminance = Luminance(Color.FromArgb(0x80, 0x80, 0x80));
        Check.That(cornerPixels.All(pixel =>
                MathF.Abs(Luminance(pixel) - faceLuminance) >= 0.18f),
            "each outer table corner is covered by a contrast-adjusted bevel edge",
            $"rect={rect}; corners={string.Join(", ", cornerPixels)}");
        int topX = (int)(rect.Left + rect.Width / 2f);
        var topBandPixels = new[]
        {
            bitmap.GetPixel(topX, (int)rect.Top),
            bitmap.GetPixel(topX, (int)rect.Top + 1)
        };
        Check.That(topBandPixels.All(pixel =>
                Luminance(pixel) - faceLuminance >= 0.18f),
            "the top bevel is adapted against the surrounding page, not lost on white",
            $"top={string.Join(", ", topBandPixels)}");

        using var recorder = new SkiaSharp.SKPictureRecorder();
        var displayListCanvas = recorder.BeginRecording(
            SkiaSharp.SKRect.Create(0, 0, 800, 600));
        new Renderer(LayoutHarness.Fonts, images, loader).RenderToCanvas(
            displayListCanvas, root, doc, LayoutHarness.Fonts, images,
            800, 600, 0, 0, null, true);
        using var displayList = recorder.EndRecording();
        foreach (var (zoom, scrollX, scrollY) in new[]
                 {
                     (1.25f, 0f, 0f),
                     (1.5f, 2.35f, 3.4f),
                     (1.5f, 7.2f, 9.65f)
                 })
        {
            using var scaledBitmap = new SkiaSharp.SKBitmap(
                new SkiaSharp.SKImageInfo(1200, 900, SkiaSharp.SKColorType.Bgra8888,
                    SkiaSharp.SKAlphaType.Premul));
            using var scaledCanvas = new SkiaSharp.SKCanvas(scaledBitmap);
            scaledCanvas.Scale(zoom, zoom);
            scaledCanvas.Translate(-scrollX, -scrollY);
            scaledCanvas.DrawPicture(displayList);
            Renderer.PaintLegacyTableBorders(scaledCanvas, root);
            int scaledX = (int)MathF.Round((topX - scrollX) * zoom);
            int scaledY = (int)MathF.Round((rect.Top - scrollY) * zoom);
            var scaledTop = scaledBitmap.GetPixel(scaledX, scaledY);
            var scaledTopColor = Color.FromArgb(scaledTop.Alpha,
                scaledTop.Red, scaledTop.Green, scaledTop.Blue);
            Check.That(Luminance(scaledTopColor) - faceLuminance >= 0.18f,
                $"the top bevel remains aligned and contrast-visible at {zoom:P0} zoom " +
                $"with scroll ({scrollX:0.##},{scrollY:0.##})",
                $"pixel=({scaledX},{scaledY}), color={scaledTop}");
        }
        Check.Done();
    }

    [Fact]
    public void LegacyCellBackgroundHasNoHairlineAtFractionalZoom()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><table bgcolor='grey' cellpadding='3' cellspacing='0' border='2'>" +
            "<tr><td id='drawing' bgcolor='black'>7,690,934 Visitors</td></tr></table></body></html>");
        var cell = doc.ElementDescendants().First(element =>
            element.GetAttr("id") == "drawing");
        var box = LayoutHarness.BoxOf(root, cell)!;
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var recorder = new SkiaSharp.SKPictureRecorder();
        var recordingCanvas = recorder.BeginRecording(
            SkiaSharp.SKRect.Create(0, 0, 800, 600));
        new Renderer(LayoutHarness.Fonts, images, loader).RenderToCanvas(
            recordingCanvas, root, doc, LayoutHarness.Fonts, images,
            800, 600, 0, 0, null, true);
        using var displayList = recorder.EndRecording();
        const float zoom = 1.5f;
        const float scrollX = 2.35f;
        const float scrollY = 3.4f;
        using var raster = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(1200, 900, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using (var rasterCanvas = new SkiaSharp.SKCanvas(raster))
        {
            rasterCanvas.Scale(1.5f, 1.5f);
            rasterCanvas.DrawPicture(displayList);
        }
        using var rasterImage = SkiaSharp.SKImage.FromBitmap(raster);
        using var bitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(1200, 900, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using var canvas = new SkiaSharp.SKCanvas(bitmap);
        canvas.Scale(zoom, zoom);
        canvas.Translate(-scrollX, -scrollY);
        canvas.DrawImage(rasterImage, SkiaSharp.SKRect.Create(0, 0, 1200, 900),
            SkiaSharp.SKRect.Create(0, 0, 800, 600),
            new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Nearest,
                SkiaSharp.SKMipmapMode.None));
        Renderer.PaintLegacyTableBorders(canvas, root);

        int sampleY = (int)MathF.Round((box.BorderRect.Top + box.BorderRect.Height / 2f - scrollY) * zoom);
        var edgeSamples = Enumerable.Range(-3, 16)
            .Select(offset =>
            {
                int sampleX = (int)MathF.Round((box.BorderRect.Left - scrollX) * zoom) + offset;
                return $"{offset}:{bitmap.GetPixel(sampleX, sampleY)}";
            });
        int leftEdge = (int)MathF.Round((box.BorderRect.Left - scrollX) * zoom);
        var edgeColors = Enumerable.Range(leftEdge - 3, 8)
            .Select(pixelX => bitmap.GetPixel(pixelX, sampleY))
            .Select(pixel => Color.FromArgb(pixel.Alpha, pixel.Red, pixel.Green, pixel.Blue))
            .ToArray();
        var allowedEdgeColors = new[]
        {
            Color.FromArgb(0xC8, 0xC8, 0xC8),
            Color.FromArgb(0x80, 0x80, 0x80),
            Color.Black
        };

        Check.That(edgeColors.All(color => allowedEdgeColors.Contains(color)),
            "fractional page scroll does not linearly blend the table's dark cell edge",
            $"box={box.BorderRect}, border={box.BorderLeft}, " +
            $"samples={string.Join(", ", edgeColors)} ({string.Join(" ", edgeSamples)})");
        Check.Done();
    }

    [Fact]
    public void FormControlCssWidthsIncludePaddingAndBorder()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "fieldset{width:252px;padding:0;border:1px solid}" +
            "input,textarea{width:232px;padding:6px 8px;border:1px solid}" +
            "button{width:100%;padding:8px 14px;border:1px solid}" +
            "</style></head><body><fieldset>" +
            "<input id='name'><textarea id='message'></textarea>" +
            "<button id='submit'>SIGN IT</button>" +
            "</fieldset></body></html>");
        var fieldset = doc.ElementDescendants().First(element => element.TagName == "fieldset");
        var fieldsetBox = LayoutHarness.BoxOf(root, fieldset)!;
        foreach (string id in new[] { "name", "message" })
        {
            var element = doc.ElementDescendants()
                .First(candidate => candidate.GetAttr("id") == id);
            var box = LayoutHarness.BoxOf(root, element)!;
            Check.That(Math.Abs(box.BorderRect.Width - 232f) < 0.5f,
                $"{id} CSS width includes its padding and border",
                $"border width={box.BorderRect.Width}");
        }

        var button = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "submit");
        var buttonBox = LayoutHarness.BoxOf(root, button)!;
        Check.That(buttonBox.BorderRect.Right <= fieldsetBox.ContentRect.Right + 0.5f,
            "100% button width includes its padding and border",
            $"button={buttonBox.BorderRect}, fieldset content={fieldsetBox.ContentRect}");
        Check.Done();
    }

    [Fact]
    public void NativeControlBevelsStayAlignedWhenZoomedAndScrolled()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><input id='text' value='Doom'>" +
            "<textarea id='area'>notes</textarea>" +
            "<select id='select'><option>Archives</option></select>" +
            "<button id='button'>Search</button>" +
            "<input id='submit' type='submit' value='Go'>" +
            "<input id='file' type='file'></body></html>");
        var controls = doc.ElementDescendants()
            .Where(element => element.GetAttr("id") is
                "text" or "area" or "select" or "button" or "submit" or "file")
            .ToDictionary(element => element.GetAttr("id")!);
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var recorder = new SkiaSharp.SKPictureRecorder();
        var displayListCanvas = recorder.BeginRecording(
            SkiaSharp.SKRect.Create(0, 0, 800, 600));
        new Renderer(LayoutHarness.Fonts, images, loader).RenderToCanvas(
            displayListCanvas, root, doc, LayoutHarness.Fonts, images,
            800, 600, 0, 0, null, true);
        using var displayList = recorder.EndRecording();

        foreach (var (zoom, scrollX, scrollY) in new[]
                 {
                     (1.25f, 0f, 0f),
                     (1.5f, 2.35f, 3.4f),
                     (1.5f, 7.2f, 9.65f)
                 })
        {
            using var bitmap = new SkiaSharp.SKBitmap(
                new SkiaSharp.SKImageInfo(2400, 1800, SkiaSharp.SKColorType.Bgra8888,
                    SkiaSharp.SKAlphaType.Premul));
            using var canvas = new SkiaSharp.SKCanvas(bitmap);
            canvas.Scale(zoom, zoom);
            canvas.Translate(-scrollX, -scrollY);
            canvas.Translate(20f, 20f);
            canvas.DrawPicture(displayList);
            Renderer.PaintNativeControlBorders(canvas, root);

            foreach (var (id, element) in controls)
            {
                var box = LayoutHarness.BoxOf(root, element)!;
                int x = (int)MathF.Round(
                    (box.BorderRect.Left + box.BorderRect.Width / 2f - scrollX + 20f) * zoom);
                int y = (int)MathF.Round(
                    (box.BorderRect.Top - scrollY + 20f) * zoom);
                if (x < 0 || x >= bitmap.Width || y < 0 || y >= bitmap.Height)
                {
                    Check.That(false,
                        $"{id} top edge lies within the zoomed test surface",
                        $"pixel=({x},{y}), size={bitmap.Width}x{bitmap.Height}");
                    continue;
                }
                var pixel = bitmap.GetPixel(x, y);
                var color = Color.FromArgb(pixel.Alpha, pixel.Red, pixel.Green, pixel.Blue);
                bool isRaised = id is "button" or "submit";
                float faceLuminance = id is "button" or "submit"
                    ? LuminanceForBevelTest(Color.FromArgb(0xC0, 0xC0, 0xC0))
                    : LuminanceForBevelTest(Color.White);
                float bevelLuminance = LuminanceForBevelTest(color);
                float contrast = isRaised
                    ? bevelLuminance - faceLuminance
                    : faceLuminance - bevelLuminance;
                Check.That(contrast >= 0.14f,
                    $"{id} keeps a continuous top bevel at {zoom:P0} zoom and " +
                    $"scroll ({scrollX:0.##},{scrollY:0.##})",
                    $"pixel=({x},{y}), color={color}, contrast={contrast:0.###}");
            }
        }
        Check.Done();
    }

    [Fact]
    public void AuthoredControlBordersAreNotCoveredByNativeBevels()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "input, textarea, select, button { border: 1px solid #ff00ff; }" +
            "</style></head><body>" +
            "<input id='text' value='Doom'>" +
            "<textarea id='area'>notes</textarea>" +
            "<select id='select'><option>Archives</option></select>" +
            "<button id='button'>Search</button>" +
            "<input id='submit' type='submit' value='Go'>" +
            "</body></html>");
        var controls = doc.ElementDescendants()
            .Where(element => element.GetAttr("id") is
                "text" or "area" or "select" or "button" or "submit")
            .ToDictionary(element => element.GetAttr("id")!);
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var recorder = new SkiaSharp.SKPictureRecorder();
        var displayListCanvas = recorder.BeginRecording(
            SkiaSharp.SKRect.Create(0, 0, 800, 600));
        new Renderer(LayoutHarness.Fonts, images, loader).RenderToCanvas(
            displayListCanvas, root, doc, LayoutHarness.Fonts, images,
            800, 600, 0, 0, null, true);
        using var displayList = recorder.EndRecording();
        using var bitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(800, 600, SkiaSharp.SKColorType.Bgra8888,
                SkiaSharp.SKAlphaType.Premul));
        using var canvas = new SkiaSharp.SKCanvas(bitmap);
        canvas.DrawPicture(displayList);
        Renderer.PaintNativeControlBorders(canvas, root);

        var expected = Color.FromArgb(0xFF, 0x00, 0xFF);
        foreach (var (id, element) in controls)
        {
            var rect = LayoutHarness.BoxOf(root, element)!.BorderRect;
            int top = (int)MathF.Round(rect.Top);
            int left = (int)MathF.Ceiling(rect.Left + 2f);
            int right = (int)MathF.Floor(rect.Right - 2f);
            bool authoredColorRemains = Enumerable.Range(left, Math.Max(0, right - left))
                .Any(x => Enumerable.Range(Math.Max(0, top - 1), 3)
                    .Where(y => y < bitmap.Height)
                    .Any(y =>
                    {
                        var pixel = bitmap.GetPixel(x, y);
                        var color = Color.FromArgb(pixel.Alpha, pixel.Red, pixel.Green, pixel.Blue);
                        return color.R >= expected.R - 15 &&
                               color.G <= expected.G + 140 &&
                               color.B >= expected.B - 15;
                    }));
            string topPixels = string.Join(", ",
                Enumerable.Range(left, Math.Max(0, right - left))
                    .Where(x => x < bitmap.Width)
                    .Select(x =>
                    {
                        var pixel = bitmap.GetPixel(x, Math.Clamp(top, 0, bitmap.Height - 1));
                        return Color.FromArgb(pixel.Alpha, pixel.Red, pixel.Green, pixel.Blue);
                    })
                    .Distinct());
            Check.That(authoredColorRemains,
                $"{id} keeps its authored border instead of receiving a native bevel",
                $"style={element.Style?.BorderTopStyle}/{element.Style?.BorderTopColor}, " +
                $"authored={element.Style?.OwnBorderTopStyle}, rect={rect}, " +
                $"top pixels={topPixels}");
        }
        Check.Done();
    }

    private static float LuminanceForBevelTest(Color color)
    {
        static float Channel(int value)
        {
            float s = value / 255f;
            return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }

        return 0.2126f * Channel(color.R) +
               0.7152f * Channel(color.G) +
               0.0722f * Channel(color.B);
    }

    [Fact]
    public void ButtonRichChildrenRetainTheirStyles()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><button><b>Submit</b> <font color='#008000'>button</font>" +
            "<tt>mono</tt><u>under</u></button></body></html>");
        var button = doc.ElementDescendants().First(e => e.TagName == "button");
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        var buttonRect = LayoutHarness.BoxOf(root, button)!.BorderRect;
        bool greenText = false;
        for (int y = (int)buttonRect.Top + 2; y < buttonRect.Bottom - 2; y++)
            for (int x = (int)buttonRect.Left + 2; x < buttonRect.Right - 2; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.G > 80 && pixel.G > pixel.R * 1.25f &&
                    pixel.G > pixel.B * 1.25f)
                    greenText = true;
            }
        Check.That(greenText, "font color styling is painted inside button content");
        Check.Done();
    }

    [Fact]
    public void FontColorsInsideLinksOverrideDefaultLinkColorOnlyWhenNestedInLink()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body style='margin:0'>" +
            "<a href='/nested'><font color='#008000'>Green linked text</font></a><br>" +
            "<font color='#008000'><a href='/outer'>Default link color</a></font>" +
            "</body></html>");
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        static int CountPixels(Bitmap bitmap, LayoutBox box, Func<Color, bool> predicate)
        {
            int count = 0;
            var rect = box.ContentRect;
            for (int y = Math.Max(0, (int)rect.Top);
                 y < Math.Min(bitmap.Height, (int)Math.Ceiling(rect.Bottom)); y++)
                for (int x = Math.Max(0, (int)rect.Left);
                     x < Math.Min(bitmap.Width, (int)Math.Ceiling(rect.Right)); x++)
                    if (predicate(bitmap.GetPixel(x, y)))
                        count++;
            return count;
        }

        var greenTextBoxes = root.Descendants()
            .Where(box => box.TextRun?.Contains("Green", StringComparison.Ordinal) == true)
            .ToArray();
        var outerFontLinkTextBoxes = root.Descendants()
            .Where(box => box.TextRun?.Contains("Default", StringComparison.Ordinal) == true)
            .ToArray();

        int greenPixels = greenTextBoxes.Sum(box => CountPixels(bitmap, box,
            color => color.G > color.R * 1.3f && color.G > color.B * 1.3f));
        int bluePixels = outerFontLinkTextBoxes.Sum(box => CountPixels(bitmap, box,
            color => color.B > color.R * 1.3f && color.B > color.G * 1.3f));
        Check.That(greenPixels > 0,
            "a nested font color overrides the default link color",
            $"green pixels={greenPixels}");
        Check.That(bluePixels > 0,
            "a font color outside a link does not override the link color",
            $"blue pixels={bluePixels}");
        Check.Done();
    }

    [Fact]
    public void ButtonNaturalWidthIncludesMonospaceChildren()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><button>Reset type=reset</button>" +
            "<button>Reset <tt>type=reset</tt></button></body></html>");
        var buttons = doc.ElementDescendants().Where(e => e.TagName == "button").ToList();
        float plainWidth = LayoutHarness.BoxOf(root, buttons[0])!.BorderRect.Width;
        float richWidth = LayoutHarness.BoxOf(root, buttons[1])!.BorderRect.Width;
        Check.That(richWidth > plainWidth + 1f,
            "button natural width accounts for its wider monospace child",
            $"plain={plainWidth:0.##}, rich={richWidth:0.##}");
        Check.Done();
    }

    [Fact]
    public void FormControlsUseEraDefaultFontFamilies()
    {
        var (doc, _) = LayoutHarness.Parse(
            "<html><body><textarea></textarea><input><button>Go</button><select><option>One</option></select></body></html>");
        var elements = doc.ElementDescendants()
            .Where(e => e.TagName is "textarea" or "input" or "button" or "select")
            .ToDictionary(e => e.TagName);
        Check.That(elements["textarea"].Style?.FontFamily.Contains("monospace") == true,
            "textarea defaults to monospace");
        Check.That(elements["input"].Style?.FontFamily.Contains("sans-serif") == true &&
                   elements["button"].Style?.FontFamily.Contains("sans-serif") == true &&
                   elements["select"].Style?.FontFamily.Contains("sans-serif") == true,
            "input, button and select default to the system-style sans-serif family");
        Check.Done();
    }

    [Fact]
    public void BorderCollapseForcesZeroCellSpacing()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body>" +
            "<table id='sep' border='1'><tr><td>a</td><td>b</td></tr></table>" +
            "<table id='col' border='1' style='border-collapse:collapse'><tr><td>a</td><td>b</td></tr></table>" +
            "<table id='sp' border='1' style='border-collapse:separate;border-spacing:9px'><tr><td>a</td><td>b</td></tr></table>" +
            "</body></html>");

        float Gap(string id)
        {
            var tds = doc.ElementDescendants().Where(e => e.GetAttr("id") == id).First()
                .ElementDescendants().Where(e => e.TagName == "td").ToList();
            var b1 = LayoutHarness.BoxOf(root, tds[0])!;
            var b2 = LayoutHarness.BoxOf(root, tds[1])!;
            return b2.X - b1.BorderRect.Right;
        }

        Check.That(Math.Abs(Gap("sep") - 2f) < 0.5f,
            "separate (default) keeps the NN CELLSPACING=2 gutter",
            $"gap={Gap("sep"):0.#}");
        Check.That(Math.Abs(Gap("col")) < 0.5f,
            "border-collapse:collapse removes ALL spacing between cells",
            $"gap={Gap("col"):0.#}");
        Check.That(Math.Abs(Gap("sp") - 9f) < 0.5f,
            "authored border-spacing beats the attribute default",
            $"gap={Gap("sp"):0.#}");
        Check.Done();
    }

    [Fact]
    public void TableLayoutFixedDistributesBySpecifiedColumnsOnly()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body>" +
            "<table id='f' style='table-layout:fixed;width:300px' cellspacing='0' cellpadding='0'>" +
            "<tr><td width='100'>a</td><td>MMMMMMMMM MMMMMMMMM MMMMMMMMM wide content</td></tr></table>" +
            "<table id='g' style='table-layout:fixed;width:400px' cellspacing='0' cellpadding='0'>" +
            "<colgroup><col width='80'><col></colgroup>" +
            "<tr><td>a</td><td>b</td></tr></table>" +
            "</body></html>");

        float[] Widths(string id)
        {
            var tds = doc.ElementDescendants().Where(e => e.GetAttr("id") == id).First()
                .ElementDescendants().Where(e => e.TagName == "td").ToList();
            return tds.Select(td => LayoutHarness.BoxOf(root, td)!.BorderRect.Width).ToArray();
        }

        var fixed1 = Widths("f");
        Check.That(fixed1.Length == 2 && Math.Abs(fixed1[0] - 100f) < 1f,
            "fixed: the first-row width attr pins column 0 at 100px",
            $"w0={fixed1[0]:0.#}");
        Check.That(fixed1.Length == 2 && Math.Abs(fixed1[1] - 200f) < 1f,
            "fixed: the unspecified column takes ALL the remaining space (content ignored)",
            $"w1={fixed1[1]:0.#}");

        var fixed2 = Widths("g");
        Check.That(fixed2.Length == 2 && Math.Abs(fixed2[0] - 80f) < 1f,
            "fixed: <colgroup><col width=80> pins column 0",
            $"w0={fixed2[0]:0.#}");
        Check.That(fixed2.Length == 2 && Math.Abs(fixed2[1] - 320f) < 1f,
            "fixed: the un-specced <col> splits the remainder equally",
            $"w1={fixed2[1]:0.#}");
        Check.Done();
    }

    [Fact]
    public void AutoTableLayoutHonorsColgroupAndColumnWidthHints()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><table id='auto' border='1' cellpadding='3' cellspacing='0'>" +
            "<colgroup span='1' width='120'></colgroup>" +
            "<colgroup><col width='80'><col align='right'></colgroup>" +
            "<thead><tr><th>Quarter</th><th>Units</th><th>Revenue</th></tr></thead>" +
            "<tbody><tr><td>Q1</td><td>1</td><td>256</td></tr></tbody></table>" +
            "</body></html>");
        var cells = doc.FirstTag("table")!.ElementDescendants()
            .Where(e => e.TagName is "td" or "th")
            .Select(cell => LayoutHarness.BoxOf(root, cell)!.BorderRect.Width)
            .ToArray();

        Check.That(cells.Length == 6, "the table has three columns across header and body");
        Check.That(cells.Length == 6 && cells[0] >= 119f && cells[3] >= 119f,
            "a colgroup width hint applies to its unwrapped column",
            cells.Length > 3 ? $"header={cells[0]:0.#}, body={cells[3]:0.#}" : "");
        Check.That(cells.Length == 6 && cells[1] >= 79f && cells[4] >= 79f,
            "a col width hint applies in auto table layout",
            cells.Length > 4 ? $"header={cells[1]:0.#}, body={cells[4]:0.#}" : "");
        Check.Done();
    }

    [Fact]
    public void BdoRtlOverridesInlineTextDirection()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body><p>before <bdo id='forced' dir='rtl'>BDO with dir=rtl</bdo> after</p></body></html>");
        var bdo = doc.ElementDescendants().First(e => e.GetAttr("id") == "forced");
        string visualText = string.Concat(root.Descendants()
            .Where(box => ReferenceEquals(box.Element, bdo) && !string.IsNullOrEmpty(box.TextRun))
            .OrderBy(box => box.X)
            .Select(box => box.TextRun));

        Check.That(bdo.Style?.Direction == Retro96.Engine.Css.DirectionValue.Rtl &&
                   bdo.Style.UnicodeBidi == "bidi-override",
            "dir=rtl activates the BDO directional override");
        Check.That(visualText == "ltr=rid htiw ODB",
            "the BDO text paints in forced right-to-left order", visualText);
        Check.Done();
    }

    [Fact]
    public void VerticalAlignLengthShiftsBaselineByPixels()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}p{margin:0}</style></head><body>" +
            "<p id='line'>baseline <span id='down' style='vertical-align:-6px'>sub -6px</span> and " +
            "<span id='up' style='vertical-align:8px'>super +8px</span> by length.</p>" +
            "<p id='following'>following line</p><p id='normal'>ordinary baseline line</p></body></html>");

        float TextY(string id)
        {
            var el = doc.ElementDescendants().First(e => e.GetAttr("id") == id);
            return root.Descendants().First(b => b.Element == el && b.TextRun != null).Y;
        }
        var line = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == "line"))!;
        var following = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == "following"))!;
        var normal = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == "normal"))!;
        var baselineY = root.Descendants().First(b =>
            b.Element?.GetAttr("id") == "line" && b.TextRun == "baseline").Y;

        Check.That(Math.Abs((TextY("down") - baselineY) - 6f) < 1.5f &&
                   Math.Abs((TextY("up") - baselineY) + 8f) < 1.5f,
            "signed vertical-align lengths position sub/super text relative to the baseline",
            $"baseline={baselineY:0.#}, down={TextY("down"):0.#}, up={TextY("up"):0.#}");
        Check.That(line.Height >= normal.Height + 10f &&
                   following.Y >= line.Y + line.Height - 0.5f,
            "the line box reserves the raised and lowered vertical-align extents",
            $"aligned={line.Height:0.#}, normal={normal.Height:0.#}, " +
            $"followingY={following.Y:0.#}, lineBottom={line.Y + line.Height:0.#}");
        Check.Done();
    }

    [Fact]
    public void TableCellSpansOutsideTableRowsFlowSideBySide()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            "table.bt{border-collapse:separate;border-spacing:0}" +
            ".tblcell{display:table-cell;border:1px solid #999;padding:4px}" +
            "</style></head><body>" +
            "<div id='cells'><span id='cell-one' class='tblcell'>table-cell one</span>" +
            "<span id='cell-two' class='tblcell'>table-cell two</span></div>" +
            "</body></html>");
        var first = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "cell-one"))!;
        var second = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(element => element.GetAttr("id") == "cell-two"))!;

        Check.That(first.BoxType == BoxType.InlineBlock &&
                   second.BoxType == BoxType.InlineBlock &&
                   Math.Abs(first.Y - second.Y) < 0.5f &&
                   second.X >= first.BorderRect.Right - 0.5f,
            "table-cell spans without a table row stay side-by-side in the inline flow",
            $"types={first.BoxType}/{second.BoxType}, rects={first.BorderRect}/{second.BorderRect}");
        Check.Done();
    }

    [Fact]
    public void FirstLetterFloatExcludesTextFromItsInitialLine()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}p{width:180px;margin:0}" +
            "p:first-letter{float:left;font-size:48px}</style></head>" +
            "<body><p id='dropcap'>Floating initials wrap beside the first letter, then continue " +
            "across several more lines until they reach the full paragraph width.</p></body></html>");
        var paragraph = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "dropcap");
        var letter = root.Descendants().First(box =>
            box.Element == paragraph && box.TextRun == "F" && box.StyleOverride != null);
        var followingWord = root.Descendants().First(box =>
            box.Element == paragraph && box.TextRun == "loating");
        bool resumesAtLeftBelowFloat = root.Descendants().Any(box =>
            box.Element == paragraph && box.TextRun is { Length: > 0 } &&
            box.TextRun != "F" && box.X < letter.BorderRect.Right - 1f &&
            box.Y >= letter.BorderRect.Bottom - 0.5f);

        Check.That(letter.IsFloated && letter.FloatSide == FloatValue.Left &&
                   letter.Width > 20f && letter.Height > 40f,
            "the first-letter pseudo box retains its float and enlarged glyph geometry",
            $"float={letter.IsFloated}/{letter.FloatSide}, size={letter.Width:0.#}x{letter.Height:0.#}");
        Check.That(followingWord.X >= letter.BorderRect.Right - 1f,
            "the first line wraps to the right of the floated initial letter",
            $"wordX={followingWord.X:0.#}, letterRight={letter.BorderRect.Right:0.#}");
        Check.That(resumesAtLeftBelowFloat,
            "later lines resume at the paragraph edge below the floated initial letter");
        Check.Done();
    }

    [Fact]
    public void FirstLetterAppliesToBlockTextButNotInlineDescendantsAndIncludesPunctuation()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}p{margin:0}" +
            "p:first-letter{color:red;padding:3px;border:2px solid blue;background:yellow}" +
            "span:first-letter{color:green}p.spacing:first-letter{margin:8px}" +
            "p.sup:first-letter{vertical-align:super}li:first-letter{color:purple}" +
            "</style></head><body>" +
            "<p id='sample'>&ldquo;Hello <span id='inline'>world</span></p>" +
            "<p id='nbsp'>&nbsp;This letter must not receive first-letter styling.</p>" +
            "<p class='spacing' id='spacing'>Margins apply horizontally only.</p>" +
            "<p class='sup' id='sup'>The first letter is superscripted.</p>" +
            "<ol><li id='list-item'>This list item receives first-letter styling.</li></ol>" +
            "</body></html>");
        var paragraph = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "sample");
        var inline = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "inline");
        var nbspParagraph = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "nbsp");
        var spacingParagraph = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "spacing");
        var superscriptParagraph = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "sup");
        var listItem = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "list-item");
        var firstLetter = root.Descendants().First(box =>
            box.Element == paragraph && box.StyleOverride != null);
        var inlineText = root.Descendants().First(box =>
            box.Element == inline && box.TextRun is { Length: > 0 });
        var nbspText = root.Descendants().First(box =>
            box.Element == nbspParagraph && box.TextRun is { Length: > 0 });
        var spacingLetter = root.Descendants().First(box =>
            box.Element == spacingParagraph && box.StyleOverride != null);
        var superscriptLetter = root.Descendants().First(box =>
            box.Element == superscriptParagraph && box.StyleOverride != null);
        var superscriptRest = root.Descendants().First(box =>
            box.Element == superscriptParagraph && box.TextRun == "he");
        var listLetter = root.Descendants().First(box =>
            box.Element == listItem && box.StyleOverride != null);

        Check.That(firstLetter.TextRun == "\u201cH",
            "the opening punctuation and first letter share the first-letter fragment",
            $"text={firstLetter.TextRun}");
        Check.That(firstLetter.StyleOverride == paragraph.Style!.FirstLetterStyle &&
                   firstLetter.PaddingLeft == 3f && firstLetter.PaddingRight == 3f &&
                   firstLetter.PaddingTop == 0f && firstLetter.BorderTop == 2f,
            "first-letter pseudo styling and box-model values are retained by layout",
            $"padding={firstLetter.PaddingLeft}/{firstLetter.PaddingTop}, border={firstLetter.BorderTop}");
        Check.That(inlineText.StyleOverride == null,
            "inline descendants do not receive their own first-letter pseudo styling",
            $"override={inlineText.StyleOverride != null}");
        Check.That(firstLetter.BorderRect.Height > firstLetter.Height,
            "first-letter padding and border enlarge the border box without inflating its content height",
            $"content={firstLetter.Height}, borderBox={firstLetter.BorderRect.Height}");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        var borderPixel = bitmap.GetPixel(
            (int)(firstLetter.BorderRect.Left + 10f),
            (int)(firstLetter.BorderRect.Top + 0.5f));
        var paddingPixel = bitmap.GetPixel(
            (int)(firstLetter.BorderRect.Left + firstLetter.BorderLeft + 1f),
            (int)(firstLetter.BorderRect.Top + firstLetter.BorderTop + 10f));
        Check.That(borderPixel.B > 180 && borderPixel.R < 100,
            "the first-letter border is painted using its pseudo-element style",
            $"border pixel={borderPixel}, box={firstLetter.BorderRect}, bitmap={bitmap.Width}x{bitmap.Height}");
        Check.That(paddingPixel.R > 220 && paddingPixel.G > 180 && paddingPixel.B < 100,
            "the first-letter background is painted through its padding area",
            $"padding pixel={paddingPixel}, box={firstLetter.BorderRect}, bitmap={bitmap.Width}x{bitmap.Height}");
        Check.That(nbspText.StyleOverride == null,
            "a non-breaking space is not skipped as collapsible whitespace for :first-letter",
            $"text={nbspText.TextRun}, override={nbspText.StyleOverride != null}");
        Check.That(spacingLetter.MarginLeft == 8f && spacingLetter.MarginRight == 8f &&
                   spacingLetter.MarginTop == 0f && spacingLetter.MarginBottom == 0f,
            "non-floated first-letter margins apply horizontally only",
            $"margins={spacingLetter.MarginLeft}/{spacingLetter.MarginTop}/" +
            $"{spacingLetter.MarginRight}/{spacingLetter.MarginBottom}");
        Check.That(superscriptLetter.StyleOverride?.VerticalAlign == VerticalAlign.Super &&
                   superscriptLetter.Y < superscriptRest.Y,
            "vertical-align on :first-letter shifts the pseudo box upward",
            $"first={superscriptLetter.Y}, following={superscriptRest.Y}");
        Check.That(listLetter.TextRun == "T" &&
                   listLetter.StyleOverride == listItem.Style!.FirstLetterStyle,
            "list-item elements participate in :first-letter styling",
            $"text={listLetter.TextRun}, styled={listLetter.StyleOverride != null}");
        Check.Done();
    }

    [Fact]
    public void RichInStyleFirstLetterBorderAndBackgroundCasesRender()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style><!--\nbody{margin:0}p{margin:0}" +
            "P.firstborder:first-letter{border:20px solid red}" +
            "P.bg2:first-letter{background:red}\n--></style></head><body>" +
            "<p class='firstborder' id='border'>This first letter should be bordered in red.</p>" +
            "<p class='bg2' id='background'>This should have a red background on its first letter.</p>" +
            "</body></html>");
        var borderParagraph = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "border");
        var backgroundParagraph = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "background");
        var borderLetter = root.Descendants().First(box =>
            box.Element == borderParagraph && box.StyleOverride != null);
        var backgroundLetter = root.Descendants().First(box =>
            box.Element == backgroundParagraph && box.StyleOverride != null);

        Check.That(borderLetter.BorderTop == 20f &&
                   borderLetter.StyleOverride?.BorderTopStyle == BorderStyleValue.Solid &&
                   borderLetter.StyleOverride.BorderTopColor == Color.Red,
            "the RichInStyle class selector computes the full red first-letter border",
            $"width={borderLetter.BorderTop}, style={borderLetter.StyleOverride?.BorderTopStyle}, " +
            $"color={borderLetter.StyleOverride?.BorderTopColor}");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        var borderPixel = bitmap.GetPixel(
            (int)(borderLetter.BorderRect.Left + 10f),
            (int)(borderLetter.BorderRect.Top + 0.5f));
        var backgroundPixel = bitmap.GetPixel(
            (int)(backgroundLetter.BorderRect.Left + backgroundLetter.BorderLeft + 1f),
            (int)(backgroundLetter.BorderRect.Top + backgroundLetter.BorderTop + 1f));

        Check.That(borderPixel.R > 180 && borderPixel.G < 100 && borderPixel.B < 100,
            "the RichInStyle first-letter border is painted red",
            $"pixel={borderPixel}, rect={borderLetter.BorderRect}");
        Check.That(backgroundPixel.R > 180 && backgroundPixel.G < 100 && backgroundPixel.B < 100,
            "the RichInStyle first-letter background is painted red",
            $"pixel={backgroundPixel}, rect={backgroundLetter.BorderRect}");
        Check.Done();
    }

    [Fact]
    public void FloatedFirstLetterIncludesItsGlyphAndPseudoPaddingInFloatGeometry()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}p{width:640px;margin:0;" +
            "font:italic 15px/22px Georgia,serif}" +
            "p:first-letter{float:left;font-size:46px;line-height:40px;" +
            "padding:3px 8px 0 0}</style></head><body>" +
            "<p id='dropcap'>A large floated initial should not collide with the second line " +
            "or allow text to pass underneath its right padding.</p></body></html>");
        var paragraph = doc.ElementDescendants()
            .First(element => element.GetAttr("id") == "dropcap");
        var letter = root.Descendants().First(box =>
            box.Element == paragraph && box.TextRun == "A" && box.StyleOverride != null);
        var followingWord = root.Descendants().First(box =>
            box.Element == paragraph && box.TextRun == "large");
        var fullFontHeight = LayoutHarness.Fonts.Resolve(
            letter.StyleOverride!.FontFamily, letter.StyleOverride.FontSize,
            (int)letter.StyleOverride.FontWeight,
            letter.StyleOverride.FontStyle == FontStyleValue.Italic,
            letter.StyleOverride.FontStyle == FontStyleValue.Oblique).GetHeight();

        Check.That(letter.PaddingTop == 3f && letter.PaddingRight == 8f,
            "first-letter padding participates in the floated box",
            $"padding={letter.PaddingTop}/{letter.PaddingRight}");
        Check.That(letter.Height >= fullFontHeight + letter.PaddingTop - 0.5f,
            "the float exclusion height contains the enlarged glyph, not only its shorter line-height",
            $"float={letter.Height:0.#}, glyph={fullFontHeight:0.#}");
        Check.That(followingWord.X >= letter.BorderRect.Right - 0.5f,
            "following text starts after the drop cap's right padding",
            $"wordX={followingWord.X:0.#}, floatRight={letter.BorderRect.Right:0.#}");
        Check.Done();
    }

    [Fact]
    public void LargeUnitlessLineHeightTitleDoesNotPaintIntoFollowingParagraph()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>body{margin:0}h1{margin:0}" +
            "#year{display:block;font:bold 148px/0.95 Georgia,serif;color:#ff4e00}" +
            "#stand{font:italic 15px/22px Georgia,serif}</style></head><body>" +
            "<h1><span id='year'>1999</span></h1><p id='stand'>A hands-on museum introduction.</p>" +
            "</body></html>");
        var year = doc.ElementDescendants().First(e => e.GetAttr("id") == "year");
        var stand = doc.ElementDescendants().First(e => e.GetAttr("id") == "stand");
        var standBox = LayoutHarness.BoxOf(root, stand)!;
        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);
        int orangePixelsBelowStandfirst = 0;
        for (int y = (int)MathF.Ceiling(standBox.BorderRect.Top); y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.R > 180 && pixel.G < 160 && pixel.B < 100)
                    orangePixelsBelowStandfirst++;
            }

        Check.That(year.Style?.LineHeightMode == LineHeightMode.Number &&
                   Math.Abs(year.Style.LineHeight - 0.95f) < 0.01f,
            "the title uses the authored unitless line-height");
        Check.That(orangePixelsBelowStandfirst == 0,
            "the title glyph does not overpaint the following paragraph",
            $"orange pixels below paragraph start={orangePixelsBelowStandfirst}, " +
            $"title={LayoutHarness.BoxOf(root, year)!.BorderRect}, " +
            $"paragraph={standBox.BorderRect}");
        Check.Done();
    }

    [Fact]
    public void KanaListMarkerSelectsATypefaceWithKanaGlyphs()
    {
        using var fonts = new FontCache();
        var latinFont = fonts.Resolve(["Times New Roman"], 16f, 400, false);
        var markerFont = fonts.ResolveForText(
            ["Times New Roman"], 16f, 400, false, false, "あ.ア.い.イ.");

        Check.That(!string.Equals(latinFont.FontFamily.Name, markerFont.FontFamily.Name,
                       StringComparison.OrdinalIgnoreCase),
            "kana markers fall back from the Latin text face to a kana-capable typeface",
            $"text face={latinFont.FontFamily.Name}, marker face={markerFont.FontFamily.Name}");
        Check.Done();
    }

    [Fact]
    public void CaptionSideBottomPlacesCaptionBelowTheGrid()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body>" +
            "<table id='top' border='1'><caption id='capTop'>above</caption><tr><td>cell</td></tr></table>" +
            "<table id='bot' border='1'><caption id='capBot' style='caption-side:bottom'>below</caption><tr><td>cell</td></tr></table>" +
            "</body></html>");

        var capTop = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == "capTop"))!;
        var capBot = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == "capBot"))!;
        var topTable = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == "top"))!;
        var bottomTable = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == "bot"))!;
        var tdTop = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == "top")
                .ElementDescendants().First(e => e.TagName == "td"))!;
        var tdBot = LayoutHarness.BoxOf(root,
            doc.ElementDescendants().First(e => e.GetAttr("id") == "bot")
                .ElementDescendants().First(e => e.TagName == "td"))!;

        Check.That(capTop.Y + capTop.BorderRect.Height <= tdTop.Y + 1f,
            "default caption-side:top places the caption above the grid");
        Check.That(capBot.Y >= tdBot.BorderRect.Bottom - 1f,
            "caption-side:bottom places the caption below the grid",
            $"capY={capBot.Y:0.#} gridBottom={tdBot.BorderRect.Bottom:0.#}");
        var topGrid = new Retro96.Drawing.RectangleF(
            topTable.BorderRect.X,
            topTable.BorderRect.Y + topTable.TableGridTopInset,
            topTable.BorderRect.Width,
            Math.Max(0f, topTable.BorderRect.Height -
                topTable.TableGridTopInset - topTable.TableGridBottomInset));
        var bottomGrid = new Retro96.Drawing.RectangleF(
            bottomTable.BorderRect.X,
            bottomTable.BorderRect.Y + bottomTable.TableGridTopInset,
            bottomTable.BorderRect.Width,
            Math.Max(0f, bottomTable.BorderRect.Height -
                bottomTable.TableGridTopInset - bottomTable.TableGridBottomInset));
        Check.That(topGrid.Top >= capTop.BorderRect.Bottom - 0.5f,
            "the table border starts below a top caption",
            $"grid={topGrid}, caption={capTop.BorderRect}");
        Check.That(bottomGrid.Bottom <= capBot.BorderRect.Top + 0.5f,
            "the table border ends above a bottom caption",
            $"grid={bottomGrid}, caption={capBot.BorderRect}");
        Check.Done();
    }

    [Fact]
    public void EmptyCellsHideSuppressesEmptyCellPainting()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body>" +
            "<table id='hide' border='1' style='empty-cells:hide'><tr><td></td><td>x</td></tr></table>" +
            "<table id='show' border='1'><tr><td></td><td>y</td></tr></table>" +
            "</body></html>");

        using var images = new ImageCache { CookieStore = new CookieStore() };
        using var loader = new ResourceLoader(new CookieStore());
        using var bitmap = LayoutHarness.Render(doc, root, images, loader);

        foreach (var id in new[] { "hide", "show" })
        {
            var table = doc.ElementDescendants().First(e => e.GetAttr("id") == id);
            var emptyTd = table.ElementDescendants().First(e => e.TagName == "td" &&
                string.IsNullOrEmpty(e.InnerText));
            var box = LayoutHarness.BoxOf(root, emptyTd)!;
            // Probe INSIDE the empty cell's own left border strip, away from
            // the neighbouring cell's border.
            var pixel = bitmap.GetPixel((int)(box.X + 0.5f),
                (int)(box.Y + box.BorderRect.Height / 2f));
            if (id == "hide")
                Check.That(pixel.R > 230 && pixel.G > 230 && pixel.B > 230,
                    "empty-cells:hide paints no border on the empty cell", pixel.ToString());
            else
                Check.That(pixel.R <= 140 && pixel.G <= 140 && pixel.B <= 140,
                    "default empty-cells:show keeps the grey cell border", pixel.ToString());
        }
        Check.Done();
    }

    [Fact]
    public void CssTableCellBordersAreIncludedInIntrinsicColumnWidths()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><head><style>" +
            ".show{border-collapse:separate;empty-cells:show}" +
            ".show td{border:2px solid #000;padding:10px}" +
            ".hide{border-collapse:separate;empty-cells:hide}" +
            ".hide td{border:2px solid #000;padding:10px}" +
            "</style></head><body>" +
            "<table class='show'><tr><td>Cell 1</td><td></td><td>Cell 3</td></tr>" +
            "<tr><td></td><td>Cell 5</td><td></td></tr></table>" +
            "<table class='hide'><tr><td>Cell 1</td><td></td><td>Cell 3</td></tr>" +
            "<tr><td></td><td>Cell 5</td><td></td></tr></table>" +
            "</body></html>");

        foreach (var table in doc.ElementDescendants()
                     .Where(element => element.GetAttr("class") is "show" or "hide"))
        {
            foreach (var text in new[] { "Cell 1", "Cell 3", "Cell 5" })
            {
                var cell = table.ElementDescendants().First(element =>
                    element.TagName == "td" && element.InnerText?.Trim() == text);
                var cellBox = LayoutHarness.BoxOf(root, cell)!;
                var textBoxes = cellBox.Descendants()
                    .Where(box => box.TextRun != null &&
                        !LayoutEngine.IsAsciiWhitespaceOnly(box.TextRun))
                    .ToList();
                Check.That(textBoxes.Count > 0 &&
                           textBoxes.Select(box => MathF.Round(box.Y, 1)).Distinct().Count() == 1,
                    $"{table.GetAttr("class")} cell '{text}' fits on one line",
                    string.Join(", ", textBoxes.Select(box => $"{box.TextRun}@{box.Y:0.0}")));
            }
        }
        Check.Done();
    }

    [Fact]
    public void OffsetWidthReadsTheRealLayoutBox()
    {
        var previousSettings = BrowserRuntime.Settings.Clone();
        try
        {
            BrowserRuntime.Apply(new UserSettings { EngineMode = RetroEngineMode.Retro96 });
            var page = new PageHarness();
            page.LoadHtml(
                "<html><body><div id='d' style='width:220px; padding:10px; border:5px solid black'>box</div></body></html>");
            Retro96.Engine.Css.StyleResolver.Resolve(page.Document, 800);
            LayoutEngine.BuildLayoutTree(page.Document, 800, 600);

            // The Retro96 union keeps the CSS content-box model: 220px content
            // plus 20px padding and 10px border gives a 250px border box.
            Check.That(page.EvalString("document.getElementById('d').offsetWidth") == "250",
                "offsetWidth reads the real layout box (CSS content width plus padding and border)",
                page.EvalString("document.getElementById('d').offsetWidth"));
            Check.That(page.EvalString("document.getElementById('d').clientWidth") == "240",
                "clientWidth = CSS content width plus padding",
                page.EvalString("document.getElementById('d').clientWidth"));
            Check.That(page.EvalString("document.getElementById('d').offsetHeight") != "0" &&
                      page.EvalString("document.getElementById('d').offsetHeight") != "",
                "offsetHeight is a real measured height once a box exists",
                page.EvalString("document.getElementById('d').offsetHeight"));
        }
        finally
        {
            BrowserRuntime.Apply(previousSettings);
        }
        Check.Done();
    }

    [Fact]
    public void MarqueeEventHookFiresStartBounceFinish()
    {
        var (doc, root) = LayoutHarness.Parse(
            "<html><body>" +
            "<marquee id='alt' behavior='alternate' scrollamount='10' scrolldelay='10'>bouncy marquee content</marquee>" +
            "<marquee id='sli' behavior='slide' scrollamount='10' scrolldelay='10'>slidey marquee content</marquee>" +
            "</body></html>");
        var alt = doc.ElementDescendants().First(e => e.GetAttr("id") == "alt");
        var sli = doc.ElementDescendants().First(e => e.GetAttr("id") == "sli");
        var altBox = LayoutHarness.BoxOf(root, alt)!;
        var sliBox = LayoutHarness.BoxOf(root, sli)!;

        var events = new List<(string Id, string Event)>();
        Renderer.MarqueeEventHook = (elem, eventName) =>
            events.Add((elem.GetAttr("id") ?? "", eventName));
        try
        {
            using var images = new ImageCache { CookieStore = new CookieStore() };
            using var loader = new ResourceLoader(new CookieStore());
            var renderer = new Renderer(LayoutHarness.Fonts, images, loader);

            const long t0 = 1_000_000;
            renderer.GetMarqueeTranslationX(altBox, t0);
            renderer.GetMarqueeTranslationX(sliBox, t0);
            Check.That(events.Count(e => e.Event == "onstart") == 2,
                "the first animation query of each marquee fires onstart",
                string.Join(",", events.Select(e => $"{e.Id}:{e.Event}")));

            // Advance past the first alternate turnaround (half a cycle).
            float contentW = 0f;
            foreach (var ch in altBox.Children)
                contentW = Math.Max(contentW,
                    ch.X + ch.BorderLeft + ch.PaddingLeft + ch.Width - altBox.X);
            float span = Math.Max(1f, altBox.ContentRect.Width - contentW);
            float pxPerMs = 10f / 10f * BrowserRuntime.MarqueeSpeedPercent / 100f;
            long halfCycle = (long)Math.Ceiling(span / pxPerMs) + 5;
            renderer.GetMarqueeTranslationX(altBox, t0 + halfCycle);
            Check.That(events.Count(e => e.Id == "alt" && e.Event == "onbounce") == 1,
                "crossing the first turnaround fires onbounce exactly once",
                string.Join(",", events.Select(e => $"{e.Id}:{e.Event}")));

            // Slide: advance far past the single traversal.
            renderer.GetMarqueeTranslationX(sliBox, t0 + 100_000);
            renderer.GetMarqueeTranslationX(sliBox, t0 + 200_000);
            Check.That(events.Count(e => e.Id == "sli" && e.Event == "onfinish") == 1,
                "the slide traversal completion fires onfinish exactly once",
                string.Join(",", events.Select(e => $"{e.Id}:{e.Event}")));
        }
        finally
        {
            Renderer.MarqueeEventHook = null;
        }
        Check.Done();
    }
}
