#!/usr/bin/env python3
"""Fix the accessor names in the new VBS window objects: use the real
Form1/BrowserCanvas surfaces (PageDocument, _history needs public bridges)."""
PATH_FILE = 'retro96/BrowserCanvas.cs'
s = open(PATH_FILE).read()

# CurrentDocument -> PageDocument
s = s.replace('_canvas.CurrentDocument?.BaseUrl?.ToAbsolute()',
              '_canvas.PageDocument?.BaseUrl?.ToAbsolute()')

# Form1 history bridges: add public properties to Form1
f = open('retro96/Form1.cs').read()
anchor = '''    internal string? PluginCurrentUrl => _currentPageUrl;'''
assert anchor in f
f = f.replace(anchor, anchor + '''

    /// <summary>History surface for the VBS window object (history.length,
    /// history.go(0) reload): the real navigation history.</summary>
    public int HistoryCount => _history.Count;
    public string? HistoryCurrent => _history.Current;''')
open('retro96/Form1.cs', 'w').write(f)

open(PATH_FILE, 'w').write(s)
print("accessors fixed")
