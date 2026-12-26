#!/usr/bin/env python3
"""userData behavior persistence (checklist row 164) — the era IE5 store:
element.addBehavior('#default#userData') turns the element into a userData
store node; setAttribute/getAttribute work in-memory; save(storeName)
flushes to a per-origin XML file; load(storeName) reads it back (survives
page reloads and browser restarts). Storage: %LOCALAPPDATA%/Retro96/userData
/<origin-hash>/<storeName>.xml — one directory per origin so pages cannot
read another origin's stores (the era's only real guarantee).

Surface on ElementWrapper.Get:
  addBehavior -> marks the element (returns true when accepted)
  removeBehavior -> unmarks
  load/save -> persistence pair (flush/read)
  getAttribute/setAttribute/removeAttribute already exist via the generic
  path, but userData getAttribute must read the STORE's attributes, so the
  load()ed store dictionary shadows element attributes for store keys.
  XMLDocument -> a read-only XML string view (era pages checked it exists).
"""
P = 'retro96/Engine/Js/DomBindings.cs'
s = open(P).read()

# 1) state: per-page userData behaviors map (element -> store name->attrs)
old_state = '''    /// <summary>Per-frame document objects (contentDocument), cached per
    /// page so identity is stable across reads.</summary>
    public readonly Dictionary<DomDocument, JsObject> FrameDocumentObjects = new();'''
new_state = '''    /// <summary>Per-frame document objects (contentDocument), cached per
    /// page so identity is stable across reads.</summary>
    public readonly Dictionary<DomDocument, JsObject> FrameDocumentObjects = new();

    /// <summary>userData behavior backing: element -> (storeName ->
    /// attribute bag). Populated by load(), mutated by setAttribute via
    /// the userData element surface, flushed by save().</summary>
    public readonly Dictionary<DomElement, Dictionary<string, Dictionary<string, string>>> UserDataStores = new();

    /// <summary>Elements carrying the userData behavior (addBehavior'd).</summary>
    public readonly HashSet<DomElement> UserDataBehaviors = new();'''
assert old_state in s, "state anchor"
s = s.replace(old_state, new_state)

# 2) ElementWrapper surface — early in Get(), after the rows/cells readers.
anchor = '''            // table.rows / tr.cells — live era collections (BEFORE routed
            // attrs: "rows" is also a textarea attribute name).'''
assert anchor in s
addition = '''            // ── userData behavior (IE5 persistence, checklist §12) ──────
            // addBehavior('#default#userData') marks the element; load/save
            // read/persist the per-origin store; get/setAttribute mirror the
            // era contract through the store's attribute bag.
            if (name.Equals("addBehavior", StringComparison.OrdinalIgnoreCase) &&
                BrowserRuntime.SupportsInternetExplorerLegacy)
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    string url = args.Length > 0 ? args[0].ToJsString() : "";
                    if (!url.Contains("#default#userData", StringComparison.OrdinalIgnoreCase))
                        return JsValue.From(false);
                    _state?.UserDataBehaviors.Add(_element);
                    return JsValue.From(true);
                }, _scope, "addBehavior"));

            if (name.Equals("removeBehavior", StringComparison.OrdinalIgnoreCase) &&
                BrowserRuntime.SupportsInternetExplorerLegacy)
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    _state?.UserDataBehaviors.Remove(_element);
                    return JsValue.Undefined;
                }, _scope, "removeBehavior"));

            if (name.Equals("load", StringComparison.OrdinalIgnoreCase) &&
                _state?.UserDataBehaviors.Contains(_element) == true)
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    string storeName = args.Length > 0 ? args[0].ToJsString() : "";
                    var bag = UserDataStore.Load(_element, _state, storeName);
                    return JsValue.From(bag != null);
                }, _scope, "load"));

            if (name.Equals("save", StringComparison.OrdinalIgnoreCase) &&
                _state?.UserDataBehaviors.Contains(_element) == true)
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    string storeName = args.Length > 0 ? args[0].ToJsString() : "";
                    UserDataStore.Save(_element, _state, storeName);
                    return JsValue.Undefined;
                }, _scope, "save"));

            if (name.Equals("XMLDocument", StringComparison.OrdinalIgnoreCase) &&
                _state?.UserDataBehaviors.Contains(_element) == true)
            {
                // Era pages touched .XMLDocument; a light string view of the
                // loaded store is enough for existence checks.
                return JsValue.FromObject(UserDataStore.XmlView(_element, _state));
            }

            if (name.Equals("getAttribute", StringComparison.OrdinalIgnoreCase) &&
                _state?.UserDataBehaviors.Contains(_element) == true)
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    string key = args.Length > 0 ? args[0].ToJsString() : "";
                    var bag = UserDataStore.BagFor(_element, _state);
                    return bag != null && bag.TryGetValue(key, out var v)
                        ? JsValue.From(v) : JsValue.Null;
                }, _scope, "getAttribute"));

            if (name.Equals("setAttribute", StringComparison.OrdinalIgnoreCase) &&
                _state?.UserDataBehaviors.Contains(_element) == true)
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    string key = args.Length > 0 ? args[0].ToJsString() : "";
                    string val = args.Length > 1 ? args[1].ToJsString() : "";
                    UserDataStore.BagFor(_element, _state, create: true)?[key] = val;
                    return JsValue.Undefined;
                }, _scope, "setAttribute"));

            if (name.Equals("removeAttribute", StringComparison.OrdinalIgnoreCase) &&
                _state?.UserDataBehaviors.Contains(_element) == true)
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    string key = args.Length > 0 ? args[0].ToJsString() : "";
                    UserDataStore.BagFor(_element, _state)?.Remove(key);
                    return JsValue.Undefined;
                }, _scope, "removeAttribute"));

''' + anchor
s = s.replace(anchor, addition, 1)

# 3) The static UserDataStore helper class (file-backed, per-origin).
anchor2 = '''    /// <summary>Live element collection: index/length reads re-walk the
    /// document on every access (table.rows, tr.cells).</summary>'''
assert anchor2 in s
helper = '''    /// <summary>userData behavior persistence (IE5): per-origin XML store
    /// files under %LOCALAPPDATA%/Retro96/userData/&lt;origin&gt;/. save()
    /// flushes the element's attribute bag; load() reads it back. One
    /// directory per origin — a page never sees another origin's stores.</summary>
    internal static class UserDataStore
    {
        private static string RootDirectory()
        {
            string appData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            return System.IO.Path.Combine(appData, "Retro96", "userData");
        }

        private static string OriginDirectory(DomElement element)
        {
            var url = element.OwnerDocument()?.BaseUrl;
            string origin = url != null
                ? (url.Scheme + "://" + url.Host +
                   (url.Port is 80 or 443 ? "" : ":" + url.Port))
                : "about";
            // Avoid path-tricks in the origin itself.
            foreach (char c in System.IO.Path.GetInvalidFileNameChars())
                origin = origin.Replace(c, '_');
            return System.IO.Path.Combine(RootDirectory(), origin);
        }

        private static string StorePath(DomElement element, string storeName)
        {
            foreach (char c in System.IO.Path.GetInvalidFileNameChars())
                storeName = storeName.Replace(c, '_');
            return System.IO.Path.Combine(OriginDirectory(element), storeName + ".xml");
        }

        /// <summary>The element's in-memory bag (its LAST loaded store).</summary>
        public static Dictionary<string, string>? BagFor(
            DomElement element, DocumentBindingsState? state, bool create = false)
        {
            if (state == null) return null;
            if (!state.UserDataStores.TryGetValue(element, out var byStore))
                return null;
            // The bag for the element's CURRENT store name is the LAST entry.
            return byStore.Count > 0 ? byStore.Values.Last() : null;
        }

        /// <summary>load(storeName): read the store file into a fresh bag and
        /// make it the element's current bag.</summary>
        public static Dictionary<string, string>? Load(
            DomElement element, DocumentBindingsState? state, string storeName)
        {
            if (state == null) return null;
            var bag = new Dictionary<string, string>(StringComparer.Ordinal);
            string path = StorePath(element, storeName);
            if (System.IO.File.Exists(path))
            {
                foreach (var line in System.IO.File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0)
                        bag[line[..eq]] = System.Uri.UnescapeDataString(line[(eq + 1)..]);
                }
            }
            if (!state.UserDataStores.TryGetValue(element, out var byStore))
            {
                byStore = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                state.UserDataStores[element] = byStore;
            }
            // Point the element at this bag: a marker entry keeps the CURRENT
            // store under a stable key, previous ones dropped (era behavior:
            // load() resets the element's store view).
            byStore.Clear();
            byStore[storeName] = bag;
            return bag;
        }

        /// <summary>save(storeName): flush the element's current bag.</summary>
        public static void Save(DomElement element, DocumentBindingsState? state, string storeName)
        {
            if (state == null) return;
            var byStore = state.UserDataStores.TryGetValue(element, out var s)
                ? s : null;
            var bag = byStore != null && byStore.Count > 0
                ? byStore.Values.Last()
                : new Dictionary<string, string>(StringComparer.Ordinal);
            string path = StorePath(element, storeName);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var lines = new List<string>();
            foreach (var kvp in bag)
                lines.Add(kvp.Key + "=" + System.Uri.EscapeDataString(kvp.Value));
            lines.Insert(0, "<?xml version=\\"1.0\\"?>");
            lines.Insert(1, "<root>");
            lines.Add("</root>");
            System.IO.File.WriteAllLines(path, lines);
        }

        /// <summary>A tiny XML-ish string view for .XMLDocument probes.</summary>
        public static JsObject XmlView(DomElement element, DocumentBindingsState? state)
        {
            var o = new JsObject { Class = "XMLDocument" };
            var bag = BagFor(element, state);
            if (bag != null)
                foreach (var kvp in bag)
                    o.Set(kvp.Key, JsValue.From(kvp.Value));
            return o;
        }
    }

''' + anchor2
s = s.replace(anchor2, helper, 1)

open(P, 'w').write(s)
print("userData behavior store implemented")
