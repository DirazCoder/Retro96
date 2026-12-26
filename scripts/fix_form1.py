#!/usr/bin/env python3
"""Insert the frame-content resolver as a proper class member in Form1."""
PATH = 'retro96/Form1.cs'
s = open(PATH).read()

anchor = '''    private string RunInlineScript(DomDocument document, string scriptSource, bool isVbScript,
                                  JsInterpreter interpreter,
                                  DocumentBindingsState state)'''
assert anchor in s

methods = '''    /// <summary>Frame element -> loaded child document, for the same-origin
    /// contentDocument reach. The frame box for the element holds the loaded
    /// view; the element wrapper's origin check decides whether to expose it.
    /// </summary>
    private DomDocument? ResolveFrameContent(DomElement frameEl)
    {
        var box = _canvas.FindFrameBox(frameEl);
        if (box == null)
        {
            // Frame not laid out yet (or a detached frame element): nothing.
            return null;
        }
        foreach (var (_, view) in _canvas.Frames)
        {
            if (ReferenceEquals(view.RootBox?.Element, frameEl))
                return view.Document;
            // The view's root box is INSIDE the frame; match the shell's box.
            if (ReferenceEquals(view, _canvas.Frames.FirstOrDefault(t =>
                    ReferenceEquals(t.Box, box)).View))
                return view.Document;
        }
        return null;
    }

'''
s = s.replace(anchor, methods + anchor, 1)
open(PATH, 'w').write(s)
print("resolver inserted as class member")
