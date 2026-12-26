#!/usr/bin/env python3
"""Forms/tables DOM batch (checklist §10):
- table.deleteRow(i), tr.insertCell(i), tr.deleteCell(i) — DOM Level 1.
- select.options.add/remove — the era IE5 options mutation pair (add appends
  an <option> built from an Option() constructor too), options[i] live.
- input.defaultValue + textarea.defaultValue — the HTML-at-parse value.
- input.readOnly / textArea.readOnly read+write (attribute-backed).
- select.remove(i) and option removal via remove() as conveniences.
"""
P = 'retro96/Engine/Js/DomBindings.cs'
s = open(P).read()

# 1) insertCell / deleteCell / deleteRow — add after the insertRow block.
anchor = '''                    RequestReflow();
                    return WrapChildValue(row);
                }, _scope, "insertRow"));'''
assert anchor in s
addition = '''                    RequestReflow();
                    return WrapChildValue(row);
                }, _scope, "insertRow"));

            // table.deleteRow(i) — DOM Level 1: -1 removes the last row.
            if (name == "deleteRow" && _element.TagName == "table")
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    if (args.Length == 0) return JsValue.Null;
                    double requested = JsValue.StringToNumber(args[0].ToJsString());
                    if (!double.IsFinite(requested)) return JsValue.Null;
                    int index = (int)Math.Truncate(requested);
                    var rows = TableRows(_element).ToList();
                    if (index == -1 && rows.Count > 0)
                        index = rows.Count - 1;
                    if (index < 0 || index >= rows.Count) return JsValue.Null;
                    rows[index].Parent?.RemoveChild(rows[index]);
                    RequestReflow();
                    return JsValue.Undefined;
                }, _scope, "deleteRow"));

            // tr.insertCell(i) — DOM Level 1; -1 appends at the end.
            if (name == "insertCell" && _element.TagName == "tr")
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    int index = -1;
                    if (args.Length > 0)
                    {
                        double requested = JsValue.StringToNumber(args[0].ToJsString());
                        if (!double.IsFinite(requested)) return JsValue.Null;
                        index = (int)Math.Truncate(requested);
                    }
                    var cells = _element.ElementChildren()
                        .Where(c => c.TagName == "td" || c.TagName == "th").ToList();
                    if (index == -1) index = cells.Count;
                    if (index < 0 || index > cells.Count) return JsValue.Null;
                    var cell = new DomElement("td");
                    if (index < cells.Count)
                        cells[index].Parent?.InsertBefore(cell, cells[index]);
                    else
                        _element.AppendChild(cell);
                    RequestReflow();
                    return WrapChildValue(cell);
                }, _scope, "insertCell"));

            // tr.deleteCell(i) — DOM Level 1; -1 removes the last cell.
            if (name == "deleteCell" && _element.TagName == "tr")
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    if (args.Length == 0) return JsValue.Null;
                    double requested = JsValue.StringToNumber(args[0].ToJsString());
                    if (!double.IsFinite(requested)) return JsValue.Null;
                    int index = (int)Math.Truncate(requested);
                    var cells = _element.ElementChildren()
                        .Where(c => c.TagName == "td" || c.TagName == "th").ToList();
                    if (index == -1 && cells.Count > 0)
                        index = cells.Count - 1;
                    if (index < 0 || index >= cells.Count) return JsValue.Null;
                    cells[index].Parent?.RemoveChild(cells[index]);
                    RequestReflow();
                    return JsValue.Undefined;
                }, _scope, "deleteCell"));'''
s = s.replace(anchor, addition, 1)

# 2) options.add/remove on select — patch the "options" case to return a LIVE
# collection object with add/remove, instead of a snapshot array.
old_opts = '''                    case "options":
                        {
                            var arr = new JsObject { Class = "Array", Prototype = JsInterpreter.ArrayPrototype };
                            int i = 0;
                            foreach (var o in OptionsOf(_element))
                            {
                                // Cached wrappers (with state!) so option
                                // identity is stable and handlers survive.
                                arr.Set(i.ToString(), JsValue.FromObject(
                                    _state != null ? WrapElement(o, _state)
                                                   : new ElementWrapper(o, _canvas, _scope)));
                                i++;
                            }
                            arr.Set("length", JsValue.From(i));
                            return JsValue.FromObject(arr);
                        }'''
new_opts = '''                    case "options":
                        {
                            // LIVE collection: numeric reads walk the select's
                            // current <option> children on every access (era
                            // pages mutate options then immediately read back).
                            var select = _element;
                            var arr = new SelectOptionsObject(select, _canvas, _scope, _state);
                            return JsValue.FromObject(arr);
                        }'''
assert old_opts in s, "options case"
s = s.replace(old_opts, new_opts)

# 3) defaultValue + readOnly on input/textarea.
old_routed = '''            if (RoutedAttrs.Contains(name))
            {
                var attr = _element.GetAttr(name);
                if (name == "checked")'''
new_routed = '''            // readOnly is the HTML attribute (Boolean): DOM property form.
            if (name.Equals("readOnly", StringComparison.OrdinalIgnoreCase) &&
                _element.TagName is "input" or "textarea")
                return JsValue.From(_element.GetAttr("readonly") != null);

            // defaultValue: the value the HTML carried at parse (the
            // attribute for inputs; the initial inner text for textarea).
            if (name.Equals("defaultValue", StringComparison.OrdinalIgnoreCase))
            {
                if (_element.TagName == "textarea")
                {
                    var initial = _element.GetAttr("data-default-value") ?? _element.InnerText;
                    return JsValue.From(initial);
                }
                if (_element.TagName == "input")
                    return JsValue.From(_element.GetAttr("value") ?? "");
            }

            if (RoutedAttrs.Contains(name))
            {
                var attr = _element.GetAttr(name);
                if (name == "checked")'''
assert old_routed in s, "routed anchor"
s = s.replace(old_routed, new_routed)

# 4) readOnly write in the Set path: find the element wrapper Set override's
# RoutedAttrs write block and add readOnly before it.
old_set = '''        public override void Set(string name, JsValue value)
        {
            // Assignments to value/checked on form controls update the DOM
'''
assert old_set in s, "Set anchor"
new_set = '''        public override void Set(string name, JsValue value)
        {
            // readOnly write: attribute-backed Boolean.
            if (name.Equals("readOnly", StringComparison.OrdinalIgnoreCase) &&
                _element.TagName is "input" or "textarea")
            {
                bool ro = value.ToBoolean();
                if (ro) _element.SetAttr("readonly", "readonly");
                else _element.RemoveAttr("readonly");
                RequestReflow();
                return;
            }

            // Assignments to value/checked on form controls update the DOM
'''
s = s.replace(old_set, new_set, 1)

# 5) SelectOptionsObject class — live, with add/remove.
anchor2 = '''    private sealed class LegacyTextRangeObject : JsObject'''
assert anchor2 in s
cls = '''    /// <summary>Live select.options collection: numeric/index reads walk the
    /// select's CURRENT option children (era pages mutate then read back),
    /// length is live, and add/remove are the IE5 option mutation pair.
    /// add(new Option(text, value)) builds the element; remove(i) removes.</summary>
    private sealed class SelectOptionsObject : JsObject
    {
        private readonly DomElement _select;
        private readonly BrowserCanvas? _canvas;
        private readonly JsScope _scope;
        private readonly DocumentBindingsState? _state;

        public SelectOptionsObject(DomElement select, BrowserCanvas? canvas,
                                   JsScope scope, DocumentBindingsState? state)
        {
            _select = select;
            _canvas = canvas;
            _scope = scope;
            _state = state;
            Class = "Array";
        }

        private List<DomElement> Options() => OptionsOf(_select).ToList();

        public override JsValue Get(string name)
        {
            if (name == "length")
                return JsValue.From(Options().Count);

            if (name == "add")
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    // add(new Option(...)) — or add(option, beforeIndex).
                    if (args.Length == 0) return JsValue.Undefined;
                    var opt = BuildOptionFrom(args[0]);
                    if (opt == null) return JsValue.Undefined;
                    if (args.Length > 1 && args[1].Type == JsType.Number)
                    {
                        int idx = (int)args[1].ToNumber();
                        var list = Options();
                        if (idx >= 0 && idx < list.Count)
                            _select.InsertBefore(opt, list[idx]);
                        else
                            _select.AppendChild(opt);
                    }
                    else
                        _select.AppendChild(opt);
                    RequestReflowSelect();
                    return JsValue.Undefined;
                }, _scope, "add"));

            if (name == "remove")
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    int idx = args.Length > 0 ? (int)args[0].ToNumber() : -1;
                    var list = Options();
                    if (idx == -1 && list.Count > 0) idx = list.Count - 1;
                    if (idx < 0 || idx >= list.Count) return JsValue.Undefined;
                    _select.RemoveChild(list[idx]);
                    RequestReflowSelect();
                    return JsValue.Undefined;
                }, _scope, "remove"));

            // numeric index -> live option wrapper
            if (int.TryParse(name, out int i))
            {
                var list = Options();
                if (i >= 0 && i < list.Count)
                    return _state != null
                        ? JsValue.FromObject(WrapElement(list[i], _state))
                        : JsValue.FromObject(new ElementWrapper(list[i], _canvas, _scope));
                return JsValue.Undefined;
            }

            return base.Get(name);
        }

        public override void Set(string name, JsValue value)
        {
            // Era pages set options.length to truncate the list.
            if (name == "length" && value.Type == JsType.Number)
            {
                int target = Math.Max(0, (int)value.ToNumber());
                var list = Options();
                while (list.Count > target)
                {
                    _select.RemoveChild(list[^1]);
                    list.RemoveAt(list.Count - 1);
                }
                RequestReflowSelect();
                return;
            }
            base.Set(name, value);
        }

        private DomElement? BuildOptionFrom(JsValue value)
        {
            if (value.Type != JsType.Object && value.Type != JsType.Function)
                return null;
            var obj = value.GetObjectOrFunction();
            var opt = new DomElement("option");
            if (obj is ElementWrapper wrapper)
            {
                // An existing <option> element: move it in.
                return wrapper.Element;
            }
            // new Option(text, value) shape: read text/value properties.
            var text = obj.Get("text");
            var val = obj.Get("value");
            if (text.Type == JsType.String) opt.AppendChild(new DomText(text.GetString()));
            if (val.Type == JsType.String) opt.SetAttr("value", val.GetString());
            return opt;
        }

        private void RequestReflowSelect()
        {
            _canvas?.RequestRerender();
        }
    }

''' + anchor2
s = s.replace(anchor2, cls, 1)

open(P, 'w').write(s)
print("forms/tables batch applied")
