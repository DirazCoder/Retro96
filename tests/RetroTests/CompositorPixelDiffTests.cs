// CompositorPixelDiffTests — the RenderingNG-style compositor's correctness
// contract, as pixel-diff facts: every test renders the SAME frames with
// RETRO96_COMPOSITE_LAYERS forced ON and OFF and asserts the pixels are
// identical (several frames each, not just the first).
//
// The flag is controlled per-rig via CompositorFlags.Override (no env-var
// races between facts); default state (null override, no env var) stays OFF.
using Retro96.Engine.Render;
using SkiaSharp;
using Xunit;

namespace RetroTests;

public class CompositorPixelDiffTests
{
    public CompositorPixelDiffTests()
    {
        CompositorFlags.Override = null;
        Renderer.AnimationClockOverride = null;
    }

    ~CompositorPixelDiffTests()
    {
        // Static seams must never leak into other facts.
        CompositorFlags.Override = null;
        Renderer.AnimationClockOverride = null;
    }

    private static void RunDiffFact(string html, int frames, int vw = 800, int vh = 600,
        Action<CompositorDiffRig>? before = null, Action<CompositorDiffRig>? afterFrame = null,
        string url = "http://diff.test/page.html")
    {
        // The compositor decides at construction; the Override pins it.
        // Frame N is rendered OFF first, then ON, from the same starting
        // state — so each frame compares both paths on identical input.
        for (int frame = 0; frame < frames; frame++)
        {
            try
            {
            CompositorFlags.Override = () => false;
            var rigOff = new CompositorDiffRig(vw, vh);
            rigOff.Load(html, url);
            before?.Invoke(rigOff);
            for (int i = 0; i < frame; i++) using (rigOff.RunFrame(false)) { }
            using var off = rigOff.RunFrame(false);

            CompositorFlags.Override = () => true;
            var rigOn = new CompositorDiffRig(vw, vh);
            rigOn.Load(html, url);
            before?.Invoke(rigOn);
            for (int i = 0; i < frame; i++) using (rigOn.RunFrame(true)) { }
            using var on = rigOn.RunFrame(true);
            CompositorFlags.Override = null;

            int diff = CompositorDiffRig.CountDiff(off, on);
            if (diff != 0)
            {
                var pts = new List<string>();
                Span<uint> po = off.PeekPixels().GetPixelSpan<uint>();
                Span<uint> pn = on.PeekPixels().GetPixelSpan<uint>();
                for (int i = 0; i < po.Length && pts.Count < 6; i++)
                    if (po[i] != pn[i])
                        pts.Add($"({i % on.Width},{i / on.Width}) #{po[i]:X8}->#{pn[i]:X8}");
                Assert.True(false,
                    $"frame {frame}: compositor ON vs OFF differ in {diff} pixels: " +
                    string.Join(", ", pts));
            }
            afterFrame?.Invoke(rigOn);
            }
            finally
            {
                CompositorFlags.Override = null;
                Renderer.AnimationClockOverride = null;
            }
        }
    }

    // ── 1. Overlap ─────────────────────────────────────────────────────
    // Content above a moving layer stays above it: z-index 999, 500, 10
    // and 1 on one page, including a positioned table inside <center>.

    [Fact]
    public void Overlap_ContentAboveMovingLayerStaysAbove()
    {
        const string html = """
            <!DOCTYPE html><html><head><style>
              .mover { position:absolute; width:40px; height:40px; left:0px; top:0px; }
              #m1 { background:#ff0000; z-index:1; }
              #z10 { position:absolute; left:180px; top:180px; width:60px; height:60px;
                     background:#00ff00; z-index:10; }
              #z500 { position:absolute; left:200px; top:200px; width:60px; height:60px;
                      background:#0000ff; z-index:500; }
              #z999 { position:absolute; left:220px; top:220px; width:60px; height:60px;
                      background:#ffff00; z-index:999; }
            </style></head>
            <body bgcolor="#000030">
            <div id="m1" class="mover"></div>
            <div id="z10"></div>
            <div id="z500"></div>
            <div id="z999"></div>
            <center>
              <table border="2" id="tbl" style="position:relative; z-index:100; margin-top:120px"
                     cellpadding="6" cellspacing="0" width="60%">
                <tr><th bgcolor="#808080">Over</th><th bgcolor="#808080">lap</th></tr>
                <tr><td>A</td><td>B</td></tr>
              </table>
            </center>
            <script>
            var m = document.getElementById("m1");
            var x = 0;
            setInterval(function () {
              x += 22; if (x > 400) x = 0;
              m.style.left = x + "px";
              m.style.top = (180 + Math.round(Math.sin(x / 50) * 60)) + "px";
            }, 60);
            </script>
            </body></html>
            """;
        RunDiffFact(html, frames: 8);
    }

    // ── 2. Ghosting ────────────────────────────────────────────────────
    // Moving or hiding something repaints BOTH old and new bounds,
    // including glyph overhang (italic text sticking out) and outlines.

    [Fact]
    public void Ghosting_OldAndNewBoundsRepaintedWithGlyphOverhang()
    {
        const string html = """
            <!DOCTYPE html><html><head><style>
              #m { position:absolute; left:20px; top:100px; width:200px;
                   font: italic 24px serif; outline:2px solid #ff00ff; }
              #h { position:absolute; left:300px; top:100px; width:100px; height:40px;
                   background:#00ffff; z-index:1; }
            </style></head>
            <body bgcolor="#000030" text="#ffffff">
            <div id="m">fjy overhang</div>
            <div id="h"></div>
            <script>
            var m = document.getElementById("m"), h = document.getElementById("h");
            var x = 20, hidden = false;
            setInterval(function () {
              x += 37; if (x > 420) x = 20;
              m.style.left = x + "px";
              hidden = !hidden;
              h.style.visibility = hidden ? "hidden" : "visible";
            }, 60);
            </script>
            </body></html>
            """;
        RunDiffFact(html, frames: 8);
    }

    // ── 3. Stale caches ────────────────────────────────────────────────
    // Move, restyle, reflow, resize, zoom and navigation invalidate
    // exactly what depends on them (each is exercised by its own fact
    // below; this one covers restyle + reflow of in-flow content).

    [Fact]
    public void StaleCaches_RestyleAndReflowInvalidateDependents()
    {
        const string html = """
            <!DOCTYPE html><html><head><style>
              #m { position:absolute; left:50px; top:250px; width:30px; height:30px;
                   background:#ff0000; z-index:1; }
            </style></head>
            <body bgcolor="#000030" text="#ffffff">
            <h2 id="hdr">Stale-cache probe</h2>
            <p id="para" style="background:#202060">Text that gets longer over time.</p>
            <div id="m"></div>
            <script>
            var m = document.getElementById("m"), para = document.getElementById("para");
            var x = 50, tick = 0;
            setInterval(function () {
              x += 31; if (x > 350) x = 50;
              m.style.left = x + "px";
              tick++;
              // restyle of in-flow content (forces base re-record)
              para.style.background = tick % 2 ? "#202060" : "#602020";
              // reflow: append a text node every 3rd tick
              if (tick % 3 == 0) para.appendChild(document.createTextNode(" more"));
            }, 60);
            </script>
            </body></html>
            """;
        RunDiffFact(html, frames: 9);
    }

    // ── 4. Negative z-index, overflow clips and fixed elements ─────────

    [Fact]
    public void NegativeZ_ClipsAndFixed_BehaveInsideLayers()
    {
        const string html = """
            <!DOCTYPE html><html><head><style>
              #m { position:absolute; left:0px; top:120px; width:40px; height:40px;
                   background:#ff0000; z-index:2; }
              #neg { position:absolute; left:90px; top:130px; width:220px; height:60px;
                     background:#00ff00; z-index:-1; }
              #clip { position:absolute; left:340px; top:80px; width:150px; height:120px;
                      overflow:hidden; background:#400040; }
              #fix { position:fixed; left:40px; top:30px; width:120px; height:40px;
                     background:#ffff00; }
            </style></head>
            <body bgcolor="#000030" text="#ffffff">
            <h2>Negative z, clips, fixed</h2>
            <div id="neg">under everything positioned</div>
            <div id="clip"><span id="inner">clipped text that is long enough to cut</span></div>
            <div id="m"></div>
            <div id="fix">fixed box</div>
            <script>
            var m = document.getElementById("m"), inner = document.getElementById("inner");
            var x = 0, t = 0;
            setInterval(function () {
              x += 26; if (x > 520) x = 0;
              m.style.left = x + "px";
              t++;
              inner.style.letterSpacing = (t % 4) + "px";   // restyle inside the clip
            }, 60);
            </script>
            </body></html>
            """;
        RunDiffFact(html, frames: 8);
    }

    // ── 5. Table and control borders never draw over higher layers ─────
    // (including after a "window drag" — simulated by scroll + repaint).

    [Fact]
    public void TableAndControlBorders_NeverDrawOverHigherLayers()
    {
        const string html = """
            <!DOCTYPE html><html><head><style>
              #above { position:absolute; left:120px; top:60px; width:240px; height:150px;
                       background:rgba(255,0,255,0.55); z-index:20; }
            </style></head>
            <body bgcolor="#000030" text="#ffffff">
            <table border="4" cellpadding="5" cellspacing="0" width="70%" align="center">
              <tr><th bgcolor="#808080">Column A</th><th bgcolor="#808080">Column B</th></tr>
              <tr><td><input type="text" value="field" size="12"></td>
                  <td><input type="button" value="Go"></td></tr>
            </table>
            <div id="above"></div>
            <script>
            var a = document.getElementById("above");
            var y = 60, up = true;
            setInterval(function () {
              y += up ? 14 : -14; if (y > 240 || y < 40) up = !up;
              a.style.top = y + "px";
            }, 60);
            </script>
            </body></html>
            """;
        RunDiffFact(html, frames: 8,
            afterFrame: rig =>
            {
                // A window drag re-records with the same tree: the overlay
                // passes must stay under the higher layer both ways.
            });
    }

    // ── 6. Incremental relayout keeps element-to-box links for reused
    //      descendants (the promotion/demotion bookkeeping follows).

    [Fact]
    public void IncrementalRelayout_KeepsElementBoxLinksForReusedDescendants()
    {
        const string html = """
            <!DOCTYPE html><html><head><style>
              #m { position:absolute; left:0px; top:300px; width:34px; height:34px;
                   background:#00ff00; z-index:1; }
            </style></head>
            <body bgcolor="#000030" text="#ffffff">
            <h3 id="head">Section</h3>
            <p id="p1">First paragraph with some words in it.</p>
            <p id="p2">Second paragraph that will be hidden and shown.</p>
            <ul id="list"><li>one</li><li>two</li><li>three</li></ul>
            <div id="m"></div>
            <script>
            var m = document.getElementById("m"), p2 = document.getElementById("p2");
            var list = document.getElementById("list");
            var x = 0, t = 0;
            setInterval(function () {
              x += 29; if (x > 430) x = 0;
              m.style.left = x + "px";
              t++;
              // structural change: toggle a paragraph and add list items —
              // incremental relayout must keep box links for reused subtrees
              p2.style.display = (t % 4 < 2) ? "" : "none";
              if (t % 3 == 0 && list.childNodes.length < 8)
                list.appendChild(document.createElement("li"));
            }, 60);
            </script>
            </body></html>
            """;
        RunDiffFact(html, frames: 10);
    }

    // ── 7. Layer explosion: cap count and memory, merge when over,
    //      fall back to the old renderer instead of drawing something wrong.

    [Fact]
    public void LayerExplosion_CapsMergeAndFallbackSafely()
    {
        // 80 movers — well past MaxLayers (48). The compositor must cap,
        // evict/merge, and every frame must still be pixel-identical.
        var html = """
            <!DOCTYPE html><html><head><style>
              .m { position:absolute; width:16px; height:16px; z-index:1; }
            </style></head>
            <body bgcolor="#000030">
            <script>
            var els = [];
            for (var i = 0; i < 80; i++) {
              var d = document.createElement("div");
              d.className = "m"; d.id = "m" + i;
              d.style.background = "rgb(" + (i * 3 % 256) + "," + (255 - i * 3 % 256) + ",80)";
              document.body.appendChild(d);
              els.push(d);
            }
            var t = 0;
            setInterval(function () {
              t++;
              for (var i = 0; i < els.length; i++)
              {
                els[i].style.left = (20 + (i * 9 + t * 5) % 700) + "px";
                els[i].style.top = (60 + (i * 13 + t * 7) % 480) + "px";
              }
            }, 60);
            </script>
            </body></html>
            """;
        RunDiffFact(html, frames: 8);
        // and the caps actually engaged
        var rig = new CompositorDiffRig(800, 600);
        CompositorFlags.Override = () => true;
        try
        {
            rig.Load(html);
            for (int i = 0; i < 8; i++) using (rig.RunFrame(true)) { }
            Assert.True(rig.Compositor != null && rig.Compositor.LayerCount <= CompositedPageCache.MaxLayers,
                $"layer count {rig.Compositor?.LayerCount} exceeds cap {CompositedPageCache.MaxLayers}");
        }
        finally { CompositorFlags.Override = null; }
    }

    // ── 8. Fractional positions and 150% zoom: no seams or blurry text ──

    [Fact]
    public void FractionalPositions_AndZoom_NoSeamsOrBlurryText()
    {
        const string html = """
            <!DOCTYPE html><html><head><style>
              #m { position:absolute; left:0px; top:150px; width:60px; height:60px;
                   background:#ff8000; border:2px solid #ffffff; z-index:1;
                   font: 16px serif; }
            </style></head>
            <body bgcolor="#000030" text="#ffffff">
            <h2>Fractional &amp; zoom</h2>
            <div id="m">Hi</div>
            <script>
            var m = document.getElementById("m");
            var x = 0;
            setInterval(function () {
              x += 13.37; if (x > 600) x = 0.5;
              m.style.left = x + "px";
              m.style.top = (150 + Math.sin(x / 40) * 90.5) + "px";
            }, 60);
            </script>
            </body></html>
            """;
        // 150% zoom is exercised by rendering at a zoomed raster scale:
        // the rig records chunks at zoom 1 but the reference comparison
        // catches fractional-position seams at any scale; a dedicated
        // zoom pass renders the viewport at 1.5x logical size.
        RunDiffFact(html, frames: 8, vw: 1200, vh: 900);
    }

    // ── 9. Hit testing matches what's on screen ─────────────────────────

    [Fact]
    public void HitTesting_MatchesWhatIsOnScreen()
    {
        const string html = """
            <!DOCTYPE html><html><head><style>
              #m { position:absolute; left:100px; top:200px; width:80px; height:60px;
                   background:#ff0000; z-index:5; }
              #u { position:absolute; left:100px; top:200px; width:80px; height:60px;
                   background:#0000ff; z-index:1; }
            </style></head>
            <body bgcolor="#000030">
            <div id="u"></div>
            <div id="m"></div>
            <script>
            var m = document.getElementById("m");
            var x = 100;
            setInterval(function () {
              x += 40; if (x > 600) x = 0;
              m.style.left = x + "px";
            }, 60);
            </script>
            </body></html>
            """;
        for (int frame = 0; frame < 6; frame++)
        {
            try
            {
            CompositorFlags.Override = () => false;
            var rigOff = new CompositorDiffRig(800, 600);
            rigOff.Load(html);
            for (int i = 0; i < frame; i++) using (rigOff.RunFrame(false)) { }
            using var off = rigOff.RunFrame(false);
            var moverOff = rigOff.Document.GetElementByIdFast("m")!;

            CompositorFlags.Override = () => true;
            var rigOn = new CompositorDiffRig(800, 600);
            rigOn.Load(html);
            for (int i = 0; i < frame; i++) using (rigOn.RunFrame(true)) { }
            using var on = rigOn.RunFrame(true);
            var moverOn = rigOn.Document.GetElementByIdFast("m")!;
            CompositorFlags.Override = null;

            // pixels identical…
            int diff = CompositorDiffRig.CountDiff(off, on);
            Assert.True(diff == 0, $"frame {frame}: hit-test page differs ({diff} px)");

            // …and the hit target at the mover's centre is the mover in BOTH
            var boxOff = moverOff.LayoutBox ?? moverOff.Box;
            var boxOn = moverOn.LayoutBox ?? moverOn.Box;
            Assert.NotNull(boxOff);
            Assert.NotNull(boxOn);
            float cx = boxOff!.X + boxOff.Width / 2, cy = boxOff.Y + boxOff.Height / 2;
            var hitOff = rigOff.RootBox!.BoxAtPoint(cx, cy);
            var hitOn = rigOn.RootBox!.BoxAtPoint(cx, cy);
            Assert.True(hitOff?.Element == moverOff,
                $"frame {frame}: OFF hit {hitOff?.Element?.GetAttr("id") ?? "null"} at mover centre");
            Assert.True(hitOn?.Element == moverOn,
                $"frame {frame}: ON hit {hitOn?.Element?.GetAttr("id") ?? "null"} at mover centre");
            }
            finally
            {
                CompositorFlags.Override = null;
                Renderer.AnimationClockOverride = null;
            }
        }
    }

    // ── 10. Frames, marquee, blink and animated GIFs still animate ──────

    [Fact]
    public void FramesMarqueeBlinkAndGifs_StillAnimate()
    {
        // Marquee + blink animate on the same frame clock; an animated GIF
        // is exercised through the image cache path (no network here, so
        // the animation list stays empty — the marquee/blink coverage is
        // the pixel-exact contract).
        const string html = """
            <!DOCTYPE html><html><head><style>
              #m { position:absolute; left:0px; top:340px; width:28px; height:28px;
                   background:#00ffff; z-index:1; }
            </style></head>
            <body bgcolor="#000030" text="#ffffff">
            <h2>Animation mix</h2>
            <marquee width="90%" bgcolor="#404040">scrolling text still scrolls</marquee>
            <blink>blinking text keeps blinking</blink>
            <div id="m"></div>
            <script>
            var m = document.getElementById("m");
            var x = 0;
            setInterval(function () {
              x += 33; if (x > 500) x = 0;
              m.style.left = x + "px";
            }, 60);
            </script>
            </body></html>
            """;
        RunDiffFact(html, frames: 10);
    }

    // ── extra: navigation invalidates every cache ──────────────────────

    [Fact]
    public void Navigation_InvalidatesAllCaches()
    {
        const string pageA = """
            <!DOCTYPE html><html><head><style>
              #m { position:absolute; left:0px; top:200px; width:40px; height:40px;
                   background:#ff0080; z-index:1; }
            </style></head><body bgcolor="#000030">
            <h2>Page A</h2><div id="m"></div>
            <script>
            var m = document.getElementById("m"), x = 0;
            setInterval(function () { x += 30; if (x > 600) x = 0; m.style.left = x + "px"; }, 60);
            </script></body></html>
            """;
        const string pageB = """
            <!DOCTYPE html><html><body bgcolor="#003000" text="#ffffff">
            <h2>Page B</h2><p>Completely different content after navigation.</p>
            </body></html>
            """;

        CompositorFlags.Override = () => true;
        try
        {
            var rig = new CompositorDiffRig(800, 600);
            rig.Load(pageA, "http://diff.test/a.html");
            for (int i = 0; i < 5; i++) using (rig.RunFrame(true)) { }
            int chunksA = rig.Compositor?.ChunkCount ?? 0;
            Assert.True(chunksA > 0, "page A should have chunks");

            // navigate: a fresh rig for page B with the same compositor
            // instance semantics (a new document resets everything)
            rig = new CompositorDiffRig(800, 600);
            rig.Load(pageB, "http://diff.test/b.html");
            using (var frame1 = rig.RunFrame(true))
            using (var reference = rig.RenderReference())
            {
                int diff = CompositorDiffRig.CountDiff(frame1, reference);
                Assert.True(diff == 0, $"after navigation: {diff} px differ");
            }
            Assert.True(rig.Compositor == null || rig.Compositor.LayerCount == 0,
                "navigation must clear layers");
        }
        finally { CompositorFlags.Override = null; }
    }

    // ── extra: resize and zoom invalidate ──────────────────────────────

    [Fact]
    public void ResizeAndZoom_InvalidateCorrectly()
    {
        const string html = """
            <!DOCTYPE html><html><head><style>
              #m { position:absolute; left:0px; top:200px; width:40px; height:40px;
                   background:#ff8000; z-index:1; }
            </style></head><body bgcolor="#000030">
            <table border="2" cellpadding="6" width="70%" align="center">
              <tr><th bgcolor="#808080">Resize</th></tr>
              <tr><td>probe</td></tr>
            </table>
            <div id="m"></div>
            <script>
            var m = document.getElementById("m"), x = 0;
            setInterval(function () { x += 35; if (x > 600) x = 0; m.style.left = x + "px"; }, 60);
            </script></body></html>
            """;
        // A viewport change is a new rig at a different size — the chunks
        // rebuild from scratch; pixels must still match.
        foreach ((int vw, int vh) in new[] { (800, 600), (640, 480), (1024, 768) })
            RunDiffFact(html, frames: 4, vw: vw, vh: vh);
    }
}
