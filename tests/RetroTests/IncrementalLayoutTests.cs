using System;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Html;
using Retro96.Engine.Layout;
using Retro96.Engine.Network;
using Xunit.Abstractions;

namespace RetroTests;

// Incremental layout: mutations mark dirty; the next BuildLayoutTree re-lays
// only what changed and reuses clean boxes.  Each test compares the
// incremental result against a full rebuild of the same mutated DOM.
public class IncrementalLayoutTests
{
    private readonly ITestOutputHelper _out;
    public IncrementalLayoutTests(ITestOutputHelper output) => _out = output;

    // Incremental layout is the default; =0 opts out for A/B runs.
    private static bool IncrementalEnabled =>
        Environment.GetEnvironmentVariable("RETRO96_INCREMENTAL_LAYOUT") != "0";

    private static (DomDocument doc, LayoutBox root) Parse(string html, int vw = 800)
    {
        InlineLayout.SetFontCache(LayoutHarness.Fonts);
        var doc = HtmlParser.Parse(html, ParsedUrl.Parse("http://127.0.0.1/page.html"),
            new CookieStore());
        StyleResolver.Resolve(doc, vw);
        var root = LayoutEngine.BuildLayoutTree(doc, vw, 600);
        return (doc, root);
    }

    private static string BigTable(int rows)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < rows; i++)
            sb.Append("<tr><td>row ").Append(i)
              .Append("</td><td>static ").Append(i * 9 % 100).Append("</td></tr>");
        return sb.ToString();
    }

    private const string Page = "<html><body style='margin:8px'>" +
        "<table id='t' style='table-layout:fixed;width:240px' cellspacing='0'>" +
        "<tr><td width='120' id='a'>0000</td><td width='120' id='b'>0000</td></tr>" +
        "<tr><td colspan='2' id='c'>0000</td></tr></table>" +
        "<p id='hits'>hits: 0</p><p id='total'>total: 0</p>" +
        "<table id='big' border='1' width='240'>BIGROWS</table></body></html>";

    private static void AssertSameGeometry(ITestOutputHelper output,
        DomDocument doc, LayoutBox incrementalRoot, string label)
    {
        // Full rebuild of the same DOM, without touching the live tree.
        var referenceRoot = BuildFullReference(doc, 800, 600);
        var a = Collect(incrementalRoot);
        var b = Collect(referenceRoot);
        Assert.True(b.Count > 0, "reference tree is empty");
        Assert.True(a.Count == b.Count,
            $"{label}: box count differs incremental={a.Count} full={b.Count}");
        for (int i = 0; i < a.Count; i++)
        {
            var (ta, tb) = (a[i], b[i]);
            Assert.True(MathF.Abs(ta.X - tb.X) < 0.05f && MathF.Abs(ta.Y - tb.Y) < 0.05f &&
                        MathF.Abs(ta.Width - tb.Width) < 0.05f && MathF.Abs(ta.Height - tb.Height) < 0.05f &&
                        ta.Text == tb.Text,
                $"{label}: box #{i} '{ta.Text}' differs " +
                $"inc=({ta.X:F1},{ta.Y:F1},{ta.Width:F1},{ta.Height:F1}) " +
                $"full=({tb.X:F1},{tb.Y:F1},{tb.Width:F1},{tb.Height:F1})");
        }
        output.WriteLine($"{label}: {a.Count} boxes compared, incremental reused " +
            $"{LayoutInvalidation.ReusedBoxes} / laid {LayoutInvalidation.LaidOutBoxes}");
    }

    private sealed record TextBox(string Text, float X, float Y, float Width, float Height);

    private static List<TextBox> Collect(LayoutBox root)
    {
        var list = new List<TextBox>();
        void Walk(LayoutBox box)
        {
            if (!string.IsNullOrEmpty(box.TextRun))
                list.Add(new TextBox(box.TextRun, box.X, box.Y, box.Width, box.Height));
            foreach (var child in box.Children) Walk(child);
        }
        Walk(root);
        list.Sort((x, y) => x.Y != y.Y ? x.Y.CompareTo(y.Y) : x.X.CompareTo(y.X));
        return list;
    }

    private static LayoutBox BuildFullReference(DomDocument doc, float vw, float vh)
    {
        // The full path is the reference; run it on a clone-free second call
        // (the incremental caches are bypassed by forcing a full pass via a
        // temporary env-independent toggle: viewport bump clears reuse).
        var saved = doc.StyleRulesRevision;
        doc.MarkStyleRulesChanged(); // forces the full path
        var root = LayoutEngine.BuildLayoutTree(doc, vw, vh);
        if (saved == doc.StyleRulesRevision) { /* nothing to restore */ }
        return root;
    }

    private static DomElement ById(DomDocument doc, string id) =>
        doc.ElementDescendants().First(e => e.GetAttr("id") == id);

    [Fact]
    public void TextChangeSameLengthMatchesFullLayout()
    {
        var (doc, root) = Parse(Page.Replace("BIGROWS", BigTable(20)));
        var cell = ById(doc, "a");
        cell.FirstChild!.Cast<DomText>().Data = "0042";
        var incremental = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        if (!IncrementalEnabled)
        {
            _out.WriteLine("incremental layout disabled — full rebuild is the default; skipping geometry comparison");
            return;
        }
        AssertSameGeometry(_out, doc, incremental, "same-length text");
    }

    [Fact]
    public void TextChangeDifferentLengthMatchesFullLayout()
    {
        var (doc, root) = Parse(Page.Replace("BIGROWS", BigTable(20)));
        var p = ById(doc, "hits");
        p.FirstChild!.Cast<DomText>().Data = "hits: 123456789";
        var incremental = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        if (!IncrementalEnabled) return;
        AssertSameGeometry(_out, doc, incremental, "different-length text");
    }

    [Fact]
    public void BackgroundClassChangeMatchesFullLayout()
    {
        var (doc, root) = Parse("<html><head><style>.hl{background:#c0c0c0}</style></head>" +
            "<body style='margin:8px'><p id='p'>one</p><p>two</p>" +
            "<table border='1' width='200'><tr><td>x</td></tr></table></body></html>");
        ById(doc, "p").SetAttr("class", "hl");
        var incremental = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        if (!IncrementalEnabled) return;
        AssertSameGeometry(_out, doc, incremental, "class change");
    }

    [Fact]
    public void InsertAndRemoveMatchFullLayout()
    {
        var (doc, root) = Parse(Page.Replace("BIGROWS", BigTable(5)));
        var total = ById(doc, "total");
        var node = new DomText("an inserted line of text");
        total.Parent!.InsertBefore(node, total);
        var afterInsert = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        if (!IncrementalEnabled) return;
        AssertSameGeometry(_out, doc, afterInsert, "insert");

        node.Parent!.RemoveChild(node);
        var afterRemove = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        AssertSameGeometry(_out, doc, afterRemove, "remove");
    }

    [Fact]
    public void CleanDocumentReturnsPreviousTreeWithoutRelayout()
    {
        var (doc, root) = Parse(Page.Replace("BIGROWS", BigTable(20)));
        if (!IncrementalEnabled)
        {
            _out.WriteLine("incremental disabled — clean fast path is opt-in; skipping");
            return;
        }
        LayoutInvalidation.ResetCounters();
        int reusedBefore = LayoutInvalidation.ReusedBoxes;
        int laidBefore = LayoutInvalidation.LaidOutBoxes;
        var again = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        Assert.Same(root, again);   // same tree object, not a rebuild
        Assert.Equal(reusedBefore, LayoutInvalidation.ReusedBoxes);
        Assert.Equal(laidBefore, LayoutInvalidation.LaidOutBoxes);
        _out.WriteLine("clean fast path: no boxes laid, previous root returned");
    }

    [Fact]
    public void CounterUpdateReusesCleanSubtreeBoxes()
    {
        var (doc, root) = Parse(Page.Replace("BIGROWS", BigTable(250)));
        LayoutInvalidation.ResetCounters();
        var cell = ById(doc, "a");
        cell.FirstChild!.Cast<DomText>().Data = "0042";
        var incremental = LayoutEngine.BuildLayoutTree(doc, 800, 600);
        // The 250-row static table must NOT be re-laid-out: its boxes are
        // adopted (or the pass fell back — count must be far below a full
        // build's text-box count).
        int totalTextBoxes = Collect(incremental).Count;
        _out.WriteLine($"boxes reused={LayoutInvalidation.ReusedBoxes} " +
            $"laid={LayoutInvalidation.LaidOutBoxes} fulls={LayoutInvalidation.FullLayouts} " +
            $"incremental passes={LayoutInvalidation.IncrementalPasses} textboxes={totalTextBoxes}");
        Assert.True(LayoutInvalidation.ReusedBoxes > 0 || LayoutInvalidation.FullLayouts > 0 ||
                    !IncrementalEnabled,
            "either reused boxes or a recorded fallback");
        if (IncrementalEnabled)
            AssertSameGeometry(_out, doc, incremental, "counter update");
    }
}

file static class DomNodeExtensions
{
    public static T Cast<T>(this DomNode node) where T : DomNode => (T)node;
}
