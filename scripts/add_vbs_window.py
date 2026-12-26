#!/usr/bin/env python3
"""VBS window surface batch (checklist §6):
- location: a real object (href read/write navigates; protocol/host read)
- screen: width/height/colorDepth from the shell canvas
- history: back/forward/go wired to the shell's real navigation methods
- moveTo/moveBy/resizeTo/resizeBy: routed to the form (era pages sized
  their popups; the shell owns the real window, so route to the host form)
"""
PATH_FILE = 'retro96/BrowserCanvas.cs'
s = open(PATH_FILE).read()

# 1) location + screen on TryGetMember
old_get = '''                case "history":
                    value = VbsVariant.Of(new VbsHistoryObject(_canvas));
                    return true;'''
new_get = '''                case "history":
                    value = VbsVariant.Of(new VbsHistoryObject(_canvas));
                    return true;
                case "location":
                    value = VbsVariant.Of(new VbsLocationObject(_canvas));
                    return true;
                case "screen":
                    value = VbsVariant.Of(new VbsScreenObject(_canvas));
                    return true;'''
assert old_get in s, "get-member history anchor"
s = s.replace(old_get, new_get)

# 2) moveTo/moveBy/resizeTo/resizeBy in TryInvoke (near scroll cases)
old_scroll = '''                case "settimeout":
                case "setinterval":
                {'''
new_scroll = '''                case "moveto":
                {
                    // Era popups positioned themselves; the shell owns the
                    // real OS window, so this routes to the host form.
                    var form = _canvas.FindForm();
                    if (form != null && args.Length >= 2)
                        form.Location = new System.Drawing.Point(
                            (int)args[0].ToDoubleMath(), (int)args[1].ToDoubleMath());
                    return true;
                }
                case "moveby":
                {
                    var form = _canvas.FindForm();
                    if (form != null && args.Length >= 2)
                        form.Location = new System.Drawing.Point(
                            form.Location.X + (int)args[0].ToDoubleMath(),
                            form.Location.Y + (int)args[1].ToDoubleMath());
                    return true;
                }
                case "resizeto":
                {
                    var form = _canvas.FindForm();
                    if (form != null && args.Length >= 2)
                        form.Size = new System.Drawing.Size(
                            Math.Max(200, (int)args[0].ToDoubleMath()),
                            Math.Max(150, (int)args[1].ToDoubleMath()));
                    return true;
                }
                case "resizeby":
                {
                    var form = _canvas.FindForm();
                    if (form != null && args.Length >= 2)
                        form.Size = new System.Drawing.Size(
                            Math.Max(200, form.Width + (int)args[0].ToDoubleMath()),
                            Math.Max(150, form.Height + (int)args[1].ToDoubleMath()));
                    return true;
                }
                case "settimeout":
                case "setinterval":
                {'''
assert old_scroll in s, "invoke scroll anchor"
s = s.replace(old_scroll, new_scroll)

# 3) real history back/forward/go
old_hist = '''    /// <summary>window.history for VBScript pages — back/forward lengths.</summary>
    private sealed class VbsHistoryObject : IVbsDispatchObject
    {
        private readonly BrowserCanvas _canvas;
        public VbsHistoryObject(BrowserCanvas canvas) => _canvas = canvas;
        public string VbsTypeName => "history";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            if (name.Equals("length", StringComparison.OrdinalIgnoreCase))
            {
                value = VbsVariant.FromLong(0);
                return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        { result = VbsVariant.Empty; return false; }'''
new_hist = '''    /// <summary>window.history for VBScript pages — the real navigation
    /// history through the shell's public back/forward (Go maps to the
    /// history entry and requests navigation like the JS side).</summary>
    private sealed class VbsHistoryObject : IVbsDispatchObject
    {
        private readonly BrowserCanvas _canvas;
        public VbsHistoryObject(BrowserCanvas canvas) => _canvas = canvas;
        public string VbsTypeName => "history";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            if (name.Equals("length", StringComparison.OrdinalIgnoreCase))
            {
                var form = _canvas.FindForm();
                value = form is Form1 f ? VbsVariant.FromLong(f.HistoryCount) : VbsVariant.FromLong(0);
                return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            result = VbsVariant.Empty;
            switch (name.ToLowerInvariant())
            {
                case "back":
                {
                    if (_canvas.FindForm() is Form1 f) f.NavigateBack();
                    return true;
                }
                case "forward":
                {
                    if (_canvas.FindForm() is Form1 f) f.NavigateForward();
                    return true;
                }
                case "go":
                {
                    int n = args.Length > 0 ? (int)args[0].ToDoubleMath() : 0;
                    if (n == 0)
                    {
                        // Go(0) = reload the current page.
                        if (_canvas.FindForm() is Form1 f && f.HistoryCurrent is { } cur)
                            f.NavigateTo(cur);
                        return true;
                    }
                    if (n < 0)
                    {
                        if (_canvas.FindForm() is Form1 f)
                            for (int i = 0; i < -n; i++) f.NavigateBack();
                    }
                    else
                    {
                        if (_canvas.FindForm() is Form1 f)
                            for (int i = 0; i < n; i++) f.NavigateForward();
                    }
                    return true;
                }
            }
            return false;
        }'''
assert old_hist in s, "history object anchor"
s = s.replace(old_hist, new_hist)

# 4) location + screen objects (append near VbsHistoryObject)
anchor = '''    /// <summary>Converts a DOM element to the VBScript variant surface.</summary>'''
assert anchor in s
objs = '''    /// <summary>window.location for VBScript pages: href reads the current
    /// URL and a write navigates; protocol/host/port/read-only pieces come
    /// from the parsed current URL. Era pages did location.href = "..." both
    /// ways and read location.protocol/host.</summary>
    private sealed class VbsLocationObject : IVbsDispatchObject
    {
        private readonly BrowserCanvas _canvas;
        public VbsLocationObject(BrowserCanvas canvas) => _canvas = canvas;
        public string VbsTypeName => "location";

        private string CurrentUrl =>
            _canvas.CurrentDocument?.BaseUrl?.ToAbsolute() ?? "about:blank";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            var url = Retro96.Engine.Network.ParsedUrl.Parse(CurrentUrl);
            switch (name.ToLowerInvariant())
            {
                case "href":
                    value = VbsVariant.Of(CurrentUrl);
                    return true;
                case "protocol":
                    value = VbsVariant.Of(url.Scheme + ":");
                    return true;
                case "host":
                    value = VbsVariant.Of(url.Host);
                    return true;
                case "hostname":
                    value = VbsVariant.Of(url.Host);
                    return true;
                case "port":
                    value = VbsVariant.Of(url.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    return true;
                case "pathname":
                case "path":
                    value = VbsVariant.Of(url.Path ?? "/");
                    return true;
                case "search":
                    value = VbsVariant.Of(string.IsNullOrEmpty(url.Query) ? "" : "?" + url.Query);
                    return true;
                case "hash":
                    value = VbsVariant.Of(string.IsNullOrEmpty(url.Fragment) ? "" : "#" + url.Fragment);
                    return true;
            }
            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value)
        {
            if (name.Equals("href", StringComparison.OrdinalIgnoreCase))
            {
                if (_canvas.FindForm() is Form1 f)
                {
                    f.NavigateTo(value.ToStringVariant());
                    return true;
                }
            }
            return false;
        }

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            result = VbsVariant.Empty;
            switch (name.ToLowerInvariant())
            {
                case "tostring":
                    result = VbsVariant.Of(CurrentUrl);
                    return true;
                // location.reload/replace navigate to the given/current URL.
                case "reload":
                    if (_canvas.FindForm() is Form1 f && f.HistoryCurrent is { } cur)
                        f.NavigateTo(cur);
                    return true;
                case "replace":
                    if (args.Length > 0 && _canvas.FindForm() is Form1 f2)
                        f2.NavigateTo(args[0].ToStringVariant());
                    return true;
            }
            return false;
        }

        public bool TryGetDefault(out VbsVariant value)
        { value = VbsVariant.Of(CurrentUrl); return true; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    /// <summary>window.screen for VBScript pages — real shell metrics.</summary>
    private sealed class VbsScreenObject : IVbsDispatchObject
    {
        private readonly BrowserCanvas _canvas;
        public VbsScreenObject(BrowserCanvas canvas) => _canvas = canvas;
        public string VbsTypeName => "screen";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "width":
                    value = VbsVariant.FromLong((long)_canvas.Width);
                    return true;
                case "height":
                    value = VbsVariant.FromLong((long)_canvas.Height);
                    return true;
                case "colordepth":
                case "bufferdepth":
                    value = VbsVariant.FromLong(32);
                    return true;
                case "availwidth":
                case "availheight":
                    // The canvas IS the available screen for a page script.
                    value = VbsVariant.FromLong((long)_canvas.Height);
                    if (name.ToLowerInvariant() == "availwidth")
                        value = VbsVariant.FromLong((long)_canvas.Width);
                    return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        { result = VbsVariant.Empty; return false; }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

''' + anchor
s = s.replace(anchor, objs, 1)

open(PATH_FILE, 'w').write(s)
print("VBS location/screen/history/move-resize added")
