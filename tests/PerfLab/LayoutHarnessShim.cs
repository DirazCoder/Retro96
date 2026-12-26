// PerfLab-local namespace shim: tests/RetroTests/BrowserCanvasStub.cs
// references RetroTests.LayoutHarness.Fonts. The stub is compiled into
// this project for the headless canvas; provide the same harness symbol
// with a font cache shared with PageRig.
namespace RetroTests;

public static class LayoutHarness
{
    private static Retro96.Engine.Render.FontCache? _fonts;
    public static Retro96.Engine.Render.FontCache Fonts =>
        _fonts ??= new Retro96.Engine.Render.FontCache();
}
