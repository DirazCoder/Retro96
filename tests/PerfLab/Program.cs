// PerfLab — headless benchmark + pixel-verify driver for the RenderingNG-style
// work. Modes:
//
//   bench      run N animation frames of a page, print per-stage timings
//   diff       pixel-diff composited frames across several frames, flag-on vs off
//
// Usage:
//   dotnet run -- bench --page tests/PerfLab/trail-stars-marquee.html --frames 120
//   dotnet run -- diff  --page <html> --frames 8 --out <dir>
using System.Diagnostics;
using PerfLab;
using SkiaSharp;

string mode = args.Length > 0 ? args[0] : "bench";
string? page = Arg("--page");
int frames = IntArg("--frames", 120);
int vw = IntArg("--vw", 800), vh = IntArg("--vh", 600);
string outDir = Arg("--out") ?? "perfout";
int tickMs = IntArg("--tick", 60);

if (page == null)
{
    string root = FindRepoRoot(AppContext.BaseDirectory);
    page = Path.Combine(root, "tests", "PerfLab", "trail-stars-marquee.html");
}

string html = File.ReadAllText(page);
Console.WriteLine($"PerfLab {mode}: {Path.GetFileName(page)} {vw}x{vh}, {frames} frames");

if (mode == "bench") return Bench(page, html, frames, vw, vh, tickMs);
string diffMode = Environment.GetEnvironmentVariable("RETRO96_DIFF_MODE") ?? "full";
if (mode == "diff") return Diff(page, html, frames, vw, vh, outDir,
    diffMode == "notiles", diffMode == "chunksonly");
Console.WriteLine("unknown mode (bench|diff)");
return 2;

// ── bench ────────────────────────────────────────────────────────────

static int Bench(string page, string html, int frames, int vw, int vh, int tickMs = 60)
{
    var rig = new PageRig(vw, vh);
    bool baseOnly = Environment.GetEnvironmentVariable("RETRO96_DIFF_MODE") == "baseonly";
    rig.SuppressLayersInChunksOnly = baseOnly;
    rig.Load(html, "file://" + Path.GetFullPath(page));

    // Warm-up: 5 frames so fonts/images/layout reach steady state.
    var warm = new StageTimings { Name = "warmup" };
    for (int i = 0; i < 5; i++) { Thread.Sleep(tickMs); rig.RunFrame(warm); }

    var t = new StageTimings { Name = "measured" };
    var sw = Stopwatch.StartNew();
    for (int i = 0; i < frames; i++)
    {
        Thread.Sleep(tickMs);   // real-time pacing: timers are wall-clock driven
        rig.RunFrame(t);
    }
    sw.Stop();

    double n = frames;
    Console.WriteLine();
    Console.WriteLine($"frames              : {frames} in {sw.Elapsed.TotalMilliseconds:F1} ms " +
                      $"({sw.Elapsed.TotalMilliseconds / n:F2} ms/frame, {1000.0 * n / sw.Elapsed.TotalMilliseconds:F1} fps)");
    Console.WriteLine($"script              : {t.ScriptMs / n,8:F2} ms/frame  ({t.ScriptCalls} calls)");
    Console.WriteLine($"layout              : {t.LayoutMs / n,8:F2} ms/frame  ({t.LayoutCalls} layouts)");
    Console.WriteLine($"record-page         : {t.RecordMs / n,8:F2} ms/frame  ({t.RecordCalls} records)");
    Console.WriteLine($"raster-tiles        : {t.RasterMs / n,8:F2} ms/frame  " +
                      $"(rasterized {t.TilesRasterized}, reused {t.TilesReused})");
    Console.WriteLine($"composite           : {t.CompositeMs / n,8:F2} ms/frame");
    Console.WriteLine($"TOTAL (frame)       : {t.FrameMs / n,8:F2} ms/frame");
    var rigCanvas = rig.Canvas as RigCanvas;
    if (rigCanvas != null)
        Console.WriteLine($"fast paths          : moves={rigCanvas.MovesWithoutReflow} " +
                          $"reflows={rigCanvas.Reflows} rerenders={rigCanvas.Rerenders} " +
                          $"composited={rigCanvas.CompositedUpdates}");
    if (rig.Compositor != null)
        Console.WriteLine($"compositor          : {rig.Compositor.Describe()}");
    var log = rig.Compositor?.LayerLog;
    if (log != null)
        foreach (var entry in log.Take(6))
            Console.WriteLine($"  layer: {entry.Name} {entry.Reason} ({entry.Detail})");
    var baseReason = rig.Compositor?.BaseDirtyReason;
    if (baseReason != null)
        Console.WriteLine($"  base dirty because of: {baseReason}");
    return 0;
}

// ── diff ─────────────────────────────────────────────────────────────

static int Diff(string page, string html, int frames, int vw, int vh, string outDir,
                bool noTiles = false, bool chunksOnly = false)
{
    Directory.CreateDirectory(outDir);
    bool compositorOn = Environment.GetEnvironmentVariable("RETRO96_COMPOSITE_LAYERS") == "1";
    Console.WriteLine($"[diag] diff running with compositor={(compositorOn ? "ON" : "OFF")}" +
                      (noTiles ? " [NO TILES]" : "") + (chunksOnly ? " [CHUNKS ONLY]" : ""));
    var rig = new PageRig(vw, vh);
    bool baseOnly = Environment.GetEnvironmentVariable("RETRO96_DIFF_MODE") == "baseonly";
    rig.SuppressLayersInChunksOnly = baseOnly;
    rig.Load(html, "file://" + Path.GetFullPath(page));

    int worst = 0;
    for (int f = 0; f < frames; f++)
    {
        var t = new StageTimings { Name = $"frame{f}" };
        rig.RunFrame(t);
        // Compare what the compositor produced vs a full re-render of the
        // current tree (the ground-truth non-layered renderer output).
        using SKBitmap composited = (chunksOnly || baseOnly)
            ? rig.RenderChunksOnly(vw, vh)
            : noTiles
                ? rig.RenderCompositedDirect(vw, vh)
                : rig.RenderComposited(vw, vh);
        using SKBitmap reference = (chunksOnly || baseOnly)
            ? rig.RenderPagePictureReference(vw, vh)
            : rig.RenderReference(vw, vh);
        if (Environment.GetEnvironmentVariable("RETRO96_DIFF_SAVEALL") == "1")
        {
            Save(composited, Path.Combine(outDir, $"composited-f{f}.png"));
            Save(reference, Path.Combine(outDir, $"reference-f{f}.png"));
        }
        int diff = CountDiffPixels(composited, reference, out int worstDelta);
        worst = Math.Max(worst, diff);
        Console.WriteLine($"frame {f,3}: diff pixels = {diff,6}  (max channel delta {worstDelta})");
        if (diff > 0 && f == frames - 1)
        {
            Save(composited, Path.Combine(outDir, "composited.png"));
            Save(reference, Path.Combine(outDir, "reference.png"));
            SaveDiff(composited, reference, Path.Combine(outDir, "diff.png"));
            Console.WriteLine($"  saved composited/reference/diff.png to {outDir}");
        }
    }
    Console.WriteLine(worst == 0 ? "PIXEL-DIFF: PASS (all frames identical)" : $"PIXEL-DIFF: FAIL ({worst} pixels)");
    return worst == 0 ? 0 : 1;
}

static int CountDiffPixels(SKBitmap a, SKBitmap b, out int worstDelta)
{
    worstDelta = 0;
    if (a.Width != b.Width || a.Height != b.Height) return Math.Max(a.Width * a.Height, b.Width * b.Height);
    int diff = 0;
    Span<uint> pa = a.PeekPixels().GetPixelSpan<uint>();
    Span<uint> pb = b.PeekPixels().GetPixelSpan<uint>();
    for (int i = 0; i < pa.Length; i++)
    {
        uint x = pa[i], y = pb[i];
        if (x == y) continue;
        int dr = Math.Abs((int)(x & 0xFF) - (int)(y & 0xFF));
        int dg = Math.Abs((int)((x >> 8) & 0xFF) - (int)((y >> 8) & 0xFF));
        int db = Math.Abs((int)((x >> 16) & 0xFF) - (int)((y >> 16) & 0xFF));
        int delta = Math.Max(dr, Math.Max(dg, db));
        if (delta > worstDelta) worstDelta = delta;
        diff++;
    }
    return diff;
}

static void SaveDiff(SKBitmap a, SKBitmap b, string path)
{
    using var bmp = new SKBitmap(a.Info);
    Span<uint> pa = a.PeekPixels().GetPixelSpan<uint>();
    Span<uint> pb = b.PeekPixels().GetPixelSpan<uint>();
    Span<uint> pd = bmp.PeekPixels().GetPixelSpan<uint>();
    for (int i = 0; i < pd.Length; i++)
    {
        uint x = pa[i], y = pb[i];
        pd[i] = x == y ? 0xFF000000u : 0xFFFFFF00u; // black match, yellow diff
    }
    Save(bmp, path);
}

static void Save(SKBitmap bmp, string path)
{
    using var image = SKImage.FromPixels(bmp.Info, bmp.GetPixels(), bmp.RowBytes);
    using var data = image.Encode(SKEncodedImageFormat.Png, 100);
    using var fs = File.OpenWrite(path);
    data.SaveTo(fs);
}

// ── args ─────────────────────────────────────────────────────────────

string? Arg(string name)
{
    for (int i = 0; i < args.Length - 1; i++)
        if (args[i] == name) return args[i + 1];
    return null;
}

int IntArg(string name, int fallback)
{
    string? v = Arg(name);
    return int.TryParse(v, out int n) ? n : fallback;
}

static string FindRepoRoot(string start)
{
    var dir = new DirectoryInfo(start);
    for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        if (Directory.Exists(Path.Combine(dir.FullName, "retro96")) &&
            Directory.Exists(Path.Combine(dir.FullName, "tests")))
            return dir.FullName;
    throw new InvalidOperationException("repo root not found above " + start);
}
