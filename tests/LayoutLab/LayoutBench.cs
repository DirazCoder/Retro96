// LayoutBench — full rebuild vs incremental layout timing on the counter
// fixture, plus a tree-equality cross-check after 5 ticks.
// Usage: dotnet run --project tests/LayoutLab -- layout-bench [iterations]
using System.Diagnostics;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Html;
using Retro96.Engine.Layout;
using Retro96.Engine.Network;

namespace LayoutLab;

public static class LayoutBench
{
    public static void Run(string[] args)
    {
        string html = File.ReadAllText("testdata/incremental-counter.html");
        int iterations = args.Length > 1 && int.TryParse(args[^1], out var n) ? n : 200;

        static DomDocument FreshParse(string html)
        {
            var doc = HtmlParser.Parse(html, ParsedUrl.Parse("http://127.0.0.1/fixture.html"),
                new CookieStore());
            StyleResolver.Resolve(doc, 800f);
            _ = LayoutEngine.BuildLayoutTree(doc, 800f, 600);
            return doc;
        }

        void MutateOnce(DomDocument doc, int tick)
        {
            // The fixture's tick(): firstChild.data writes on three cells +
            // two counters + a className toggle on row 2.
            // The fixture addresses its cells structurally (row 0 cell 0/1,
            // row 1 cell 0), exactly like its tick() does.
            var cells = doc.ElementDescendants().First(e => e.GetAttr("id") == "cells");
            var row0 = cells.ElementChildren().First(e => e.TagName == "tr");
            var row1 = cells.ElementChildren().Where(e => e.TagName == "tr").Skip(1).First();
            var a = row0.ElementChildren().First();
            var b = row0.ElementChildren().Skip(1).First();
            var c = row1.ElementChildren().First();
            var hits = doc.ElementDescendants().First(e => e.GetAttr("id") == "hits");
            var total = doc.ElementDescendants().First(e => e.GetAttr("id") == "total");
            if (a?.FirstChild is DomText ta) ta.Data = tick.ToString("0000");
            if (b?.FirstChild is DomText tb) tb.Data = (tick * 7 % 10000).ToString("0000");
            if (c?.FirstChild is DomText tc)
            {
                tc.Data = (tick * 3 % 10000).ToString("0000");
                c.SetAttr("class", tick % 2 == 0 ? "row2" : "");
            }
            if (hits?.FirstChild is DomText th) th.Data = "hits: " + tick;
            if (total?.FirstChild is DomText tt) tt.Data = "total: " + (tick * 7 % 10000);
        }

        // ── Full-rebuild mode (incremental disabled) ───────────────────
        Environment.SetEnvironmentVariable("RETRO96_INCREMENTAL_LAYOUT", "0");
        {
            var doc = FreshParse(html);
            var sw = Stopwatch.StartNew();
            for (int i = 1; i <= iterations; i++)
            {
                MutateOnce(doc, i);
                StyleResolver.Resolve(doc, 800f);
                _ = LayoutEngine.BuildLayoutTree(doc, 800f, 600);
            }
            sw.Stop();
            Console.WriteLine($"full rebuild   : {iterations} mutations x (resolve+layout) = {sw.ElapsedMilliseconds} ms  " +
                $"({sw.Elapsed.TotalMilliseconds / iterations:F2} ms/tick, {LayoutInvalidation.FullLayouts} fulls)");
        }

        // ── Incremental mode ───────────────────────────────────────────
        Environment.SetEnvironmentVariable("RETRO96_INCREMENTAL_LAYOUT", "1");
        {
            var doc = FreshParse(html);
            var sw = Stopwatch.StartNew();
            for (int i = 1; i <= iterations; i++)
            {
                MutateOnce(doc, i);
                var root = LayoutEngine.BuildLayoutTree(doc, 800f, 600);
                if (root == null) throw new InvalidOperationException("null root");
            }
            sw.Stop();
            Console.WriteLine($"incremental    : {iterations} mutations x layout        = {sw.ElapsedMilliseconds} ms  " +
                $"({sw.Elapsed.TotalMilliseconds / iterations:F2} ms/tick, " +
                $"{LayoutInvalidation.IncrementalPasses} passes, {LayoutInvalidation.FullLayouts} fulls, " +
                $"{LayoutInvalidation.ReusedBoxes} reused, {LayoutInvalidation.LaidOutBoxes} laid)");
        }

        // ── Correctness cross-check: both modes, 5 ticks, compare trees ─
        {
            Environment.SetEnvironmentVariable("RETRO96_INCREMENTAL_LAYOUT", "1");
            var incDoc = FreshParse(html);
            for (int i = 1; i <= 5; i++)
            {
                MutateOnce(incDoc, i);
                _ = LayoutEngine.BuildLayoutTree(incDoc, 800f, 600);
            }

            Environment.SetEnvironmentVariable("RETRO96_INCREMENTAL_LAYOUT", "0");
            var fullDoc = FreshParse(html);
            for (int i = 1; i <= 5; i++)
            {
                MutateOnce(fullDoc, i);
                StyleResolver.Resolve(fullDoc, 800f);
                _ = LayoutEngine.BuildLayoutTree(fullDoc, 800f, 600);
            }

            int Compare(LayoutBox a, LayoutBox b, string path)
            {
                int diffs = 0;
                if (MathF.Abs(a.X - b.X) > 0.05f || MathF.Abs(a.Y - b.Y) > 0.05f ||
                    MathF.Abs(a.Width - b.Width) > 0.05f || MathF.Abs(a.Height - b.Height) > 0.05f)
                {
                    Console.WriteLine($"  DIFF {path}: inc=({a.X:F1},{a.Y:F1},{a.Width:F1},{a.Height:F1}) " +
                        $"full=({b.X:F1},{b.Y:F1},{b.Width:F1},{b.Height:F1}) " +
                        Trunc(a.TextRun ?? b.TextRun ?? ""));
                    diffs++;
                }
                int n = Math.Min(a.Children.Count, b.Children.Count);
                for (int i = 0; i < n; i++)
                    diffs += Compare(a.Children[i], b.Children[i], path + "/" + i);
                if (a.Children.Count != b.Children.Count)
                {
                    Console.WriteLine($"  CHILD-COUNT {path}: inc={a.Children.Count} full={b.Children.Count}");
                    diffs++;
                }
                return diffs;
            }

            int total = Compare(
                incDoc.ElementDescendants().First(e => e.TagName == "body").LayoutBox!,
                fullDoc.ElementDescendants().First(e => e.TagName == "body").LayoutBox!, "body");
            Console.WriteLine(total == 0
                ? "cross-check    : trees identical after 5 ticks"
                : $"cross-check    : {total} DIFFERENCES after 5 ticks");
        }
    }

    private static string Trunc(string s) => s.Length <= 24 ? s : s[..24] + "\u2026";
}
