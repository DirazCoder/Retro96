# Retro96 → 1999

A from-scratch browser engine that renders the web the way it looked in **1999** — upgraded from the original 1996 engine to the full IE5 / Netscape 4.7 era: HTML 4.01, CSS2, DOM Level 1, the IE5 DHTML object model AND the Navigator 4.7 layer DOM, JScript 5.0 / JavaScript 1.3 (ES3), a native VBScript 5.0 engine, and HTTP/1.1. Not "mostly." Not "quirks mode close enough." Actually correctly — frames, table layouts, the whole cursed thing. No Java: `<applet>` shows its fallback content.

**The engine speaks in personas.** The default is Internet Explorer 5 (March 1999): `document.all`, the DHTML object model, the IE5 box model (width includes padding and border), JScript 5.0 and HTTP/1.1 with keep-alive and 304 validation caching. Switch to the Netscape Navigator 4.7 persona and `document.all` disappears while `document.layers`, the capture event model and JavaScript 1.3 take over — pages sniff `document.all` then `document.layers` then `getElementById`, and each persona exposes exactly one branch. The native Retro96 Engine mode keeps the compatibility union of everything.

Built for fun. Runs on Windows. Has no chill.

![Retro96 home page](docs/retro96-homepage.png)

> ⚠️ **WARNING: this is a big, real browser engine, not a toy.** This checkout contains about 99k lines across tracked text files, including about 92k lines in source-code files — a hand-written HTML tokenizer/parser, CSS parser + selector engine + style resolver, block/inline/table layout, ES3 JavaScript and VBScript 5.0 engines, networking, and a Skia-backed renderer. If you don't already know C# and have never touched how a browser turns HTML into pixels, this is not a good first project to jump into — you'll spend most of your time lost in `Layout/`, `Js/` and `Vbs/` instead of shipping anything. Poke around the code out of curiosity, sure, but come in expecting a real codebase, not a weekend script.

## Why does this exist

Because Chrome opened a 1997 Geocities page and said "yeah this looks fine" and it did NOT look fine. The `<blink>` tags weren't blinking. The frames were broken. The Bravenet hit counter JavaScript was dead. Retro96 does not fix things. Retro96 renders things.

## Why use this instead of your "very secure" modern browser

### `<blink>` SUPPORT!!!

ok so you know how every modern browser just. REMOVED `<blink>`. gone. deleted. "accessibility concerns" they said. "we don't want people having seizures" they said. ok fair point actually BUT STILL. Chrome filed it as won't fix. Firefox caved in 2015. every single browser just quietly pretended it never existed and moved on with their lives

I made support for it

not just the tag either. `text-decoration: blink` in CSS? works. `String.prototype.blink()` in JavaScript? works. THREE SEPERATE PLACES TO MAKE YOU SEIZURE THREE TIMES IN A ROW hahaha to make things blink at you. THREE separate implementations of the same feature that the entire browser industry decided was too unhinged to ship. a page could hit you with the tag, then the CSS, then the JS one after another. back to back to back. the browser vendors didn't want that. I wanted that. you're welcome

> ⚠️ **DISCLAIMER: this is a joke and the blink thing is genuinely just for fun and historical accuracy. but for real — if you are photosensitive or prone to seizures please be careful, THREE separate blink mechanisms is not a small amount of blink. we think it's funny. we also think you should look after yourself. those two things can both be true. and if something happens to you, don't call us for medical help**

---

### Authentic period layout

Modern browsers in quirks mode still "helpfully" fix things they shouldn't touch. Retro96 doesn't:

- `align=middle` and `valign=center` — HTML 3.0 alignment synonyms that Chrome just ignores
- table layouts where percentage widths resolve against the *actual containing block*, not vibes
- `margin: auto` centering that works like it did in 1996
- per-side border shorthands that didn't get silently dropped
- `<font>` tags with authored colors that are actually honored instead of overridden by the browser going "actually no"

---

### DOM-0 scripting that isn't dead

`document.formName.fieldName`. `window.status`. The live clock JavaScript that was on every personal homepage in 1999. The Bravenet counter. The guestbook form. Retro96 implements the era's DOM-0 scripting and includes a separate VBScript 5.0 engine for classic `<script language="VBScript">` pages. wild concept

The VBScript engine is a native parser and interpreter, not a VBScript-to-JavaScript translator, upgraded from 1.0 to the full IE5-era **5.0** surface: `Class` with `Property Get/Let/Set`, `Public`/`Private`, `Class_Initialize`/`Class_Terminate`, `Set x = New`, `Me`, `With..End With`, `Eval` (comparison semantics), `Execute`/`ExecuteGlobal`, `GetRef`, the `VBScript.RegExp` object (`Test`/`Replace`/`Execute` with Matches), `Array`/`Filter`, `Debug.Write`, `Err.HelpFile`/`HelpContext`, and the ScriptEngine* version probes reporting 5.0.6325. It supports classic procedures and functions, Variants, arrays, runtime error handling, and the full intrinsic function set. Each document uses a persistent session so procedures and globals can be shared between VBScript blocks, and browser event handlers can call VBScript procedures. Browser-hosted scripts use browser dialogs and named document/form controls; Windows Script Host objects are intentionally not exposed to pages.

---

### Frames that work

not "frames mostly load." frames LOAD. nested iframes load. scripts run inside frames. clicking a link in a frame navigates that frame and not the entire window like some kind of animal. it all works because it was all actually implemented

---

### Plugins

Retro96 has a real plugin system, and it's a separate SDK, not some internal hook I bolted on and called extensible. The [Retro96 Plugin SDK](https://github.com/DirazCoder/Retro96-plugin-sdk) is a standalone C#/.NET 11 project — the browser host doesn't contain the SDK source and doesn't build it as part of the host solution. A plugin is a `.r96p` package: a manifest plus a DLL, nothing else, and it's installed disabled until you approve it.

The sandbox is what you'd expect from something running arbitrary third-party code next to a browser engine: separate worker process, Windows AppContainer isolation, Job Object resource limits, a named-pipe broker, and permission checks at both the worker and broker boundary. No plugin gets a real host filesystem path — file dialogs copy into the plugin's own sandbox on open and stream out on save, so the plugin never sees where things actually live on disk.

What a plugin can touch, gated behind explicit manifest permissions: reading and navigating the browser, adding UI (menu items, toolbar buttons, panels — constrained widgets, not raw WinForms controls handed to a stranger's code), making network requests, sandboxed file storage, key/value storage, clipboard access, sandbox-relative audio playback, OS notifications, and file pickers. The plugin permission reference is maintained in the [Retro96 Plugin SDK README](https://github.com/DirazCoder/Retro96-plugin-sdk#permission-reference), and the host only grants what a plugin actually asked for in `plugin.json` and what you actually approved.

---

---

Chrome won't add `<blink>` back. people have asked. the issues are closed. Retro96 did not ask

---

## This is a full rewrite of my old Rust project. it was bad. genuinely bad

[Retro1996 (Rust)](https://github.com/DirazCoder/Retro1996) — clone the master branch if you want to see for yourself — was my first attempt at this. it had bookmarks. it had downloads. it had a full feature list in the README. it also had a `crash.txt` in the repo that shows it panicking on a bullet point character inside its own welcome page HTML before it even loads anything from the internet

```
PANIC: panicked at src\engine.rs:740:38:
byte index 8712 is not a char boundary; it is inside '•' (bytes 8711..8714) of `<!DOCTYPE HTML PUBLIC "-//IETF//DTD HTML 2.0//EN">...
```

that's the welcome page. the one it ships with. it crashed loading itself

here's what actually happened under the hood:

**layout engine** — the Rust version had one function that did everything. every element, regardless of what it was, got stacked vertically with a hardcoded `current_y += height + 10.0`. that's it. that's the layout engine. ten pixels. between everything. always. framesets returned an empty node. inline layout didn't exist as a concept. Retro96 has `InlineLayout.cs`, `TableLayout.cs`, `LayoutEngine.cs` — actual separate layout passes, actual inline text flow, actual table column width resolution

**CSS parser** — the Rust version's parser handled only a small set of properties. Retro96 currently has a 741-line parser, a 1,170-line computed style system, an 845-line style resolver, and a 381-line selector engine. these are different things that do different things

**JavaScript engine** — both projects have a hand-written JS engine. the Rust engine is centered in a 2,399-line `javascript_engine.rs`. Retro96's is split across a lexer, parser, interpreter, runtime, DOM bindings, AST types, and scope — currently 7,160 tracked C# lines total, each piece doing one job. the Rust DOM bindings had `getElementById`, `createElement`, `write`, `writeln`, `window.status`, `window.location`. that's roughly it. Retro96's `DomBindings.cs` is currently 2,005 lines on its own

**testing** — the Rust checkout has 144 `#[test]` annotations across 25 tracked Rust files. Its separate 137-line `test_js_engine.rs` is a standalone smoke-test program, not a Rust `#[test]` suite. The latest Retro96 xUnit run passed all 410 tests. The VBScript suite has 54 tests, the live JS page harness has 28 passing contract checks across two browser personas, and the 1999 QA suite is 20 hand-authored pages with a 34-check headless battery on top. There is a layout lab, and a Playwright visual-diff harness. i tested Retro96 with my eyes AND with actual tests

**real websites** — Retro96 renders theoldnet.com. it renders spacejam.com/1996/. it renders period Geocities pages. the Rust version rendered 0% of 1996 websites correctly — the layout was broken enough that nothing looked right, and the JS engine was broken enough that nothing ran. the bookmarks and downloads worked great though. the thing they were supposed to navigate to did not render

here's spacejam.com/1996/ in Retro96, not photoshopped, not a mockup, just the browser loading the page:

![spacejam.com/1996/ running in Retro96](docs/spacejam-proof.png)

starfield background. planet nav icons. the logo. footer text. all of it.

here's what the Rust version looked like when I fixed it enough to launch and then searched frogfind.com:

![Retro1996 launched](docs/rust-launched.png)

it launched. "Welcome page not found." it showed me a fallback page. and then I typed frogfind.com into the address bar

![Retro1996 Not Responding](docs/rust-not-responding.png)

"Not Responding." it froze. on frogfind.com. a website that exists specifically to serve simple HTML to old browsers. the Rust browser looked at the simplest possible website on the internet and said no

and here's frogfind.com in Retro96, loaded instantly, no drama:

![frogfind.com in Retro96](docs/retro96-frogfind.png)

the Rust checkout has about 29.6k lines across tracked text files (including about 22.9k Rust source lines). Retro96 has about 99k tracked text lines, including about 92k source-code lines. one of them works

## Status

Side project built for fun, not production software. The latest .NET 11 xUnit run passed all **410 tests**. The suite includes the 34-check `Retro99SuiteTests` battery that loads the 1999 QA pages through parse → style → layout → script. Also: **54 VBScript 5.0 tests**, **28 passing** live JavaScript page contract checks against real period pages under both IE5 and NS4.7 personas, and the layout lab. The repository includes a 20-page 1999 QA suite in `tests/html-websites/` (one page per checklist section plus Acid1, a Y2K battery and a broken-HTML torture page), the real-world regression corpus in `testdata/`, and a Playwright pixel-diff harness.

## Rendering stack

The whole engine draws through SkiaSharp. `Engine/Drawing/` is a `System.Drawing`-shaped wrapper over `SKCanvas`/`SKBitmap`/`SKFont` — nothing links `System.Drawing.Common` or `libgdiplus`, so the engine builds and tests identically on Linux and Windows. The WinForms shell composites each frame onto the Skia surface and hands it to Windows through a single GDI blit — the one unavoidable GDI call in the whole codebase.

## Project layout

```
retro96/             the engine + WinForms shell (net11.0-windows)
  Engine/
    Css/              CSS2 parser, selectors (incl. attribute/[attr]/:first-child/:lang/:before), style resolution
    Dom/              DOM node tree (+ LayoutBox wiring for offset geometry)
    Drawing/          SkiaSharp-backed drawing primitives
    Forms/            form submission, hit-testing
    Html/             HTML 4.01 tokenizer + parser (implied tbody, concealment, 4.01 entities)
    Js/               hand-written ES3 lexer/parser/interpreter + DOM bindings (DOM1, IE5 DHTML, NS4 layers)
    Vbs/              native VBScript 5.0 lexer/parser/interpreter + runtime (+ RegExp, Class)
    Layout/           block/inline/table layout engine (positioning, z-order, min/max, optgroup)
    Network/          HTTP/1.1 client (keep-alive pool, 304 validation cache), cookies, URL parsing, frame loading
    Plugins/          plugin host, .r96p loading, sandbox worker + broker protocol
    Render/           renderer, font/image caches, glyph substitution, marquee events
tests/
  RetroTests/         xUnit regression suite (engine, JS, DOM, forms, frames, CSS2 + the 1999 suite)
  VbsTests/           VBScript 5.0 semantic regression suite (54 tests)
  JsPageTests/        live script-contract checks against real pages (IE5 + NS4.7 personas)
  LayoutLab/          layout laboratory + PageProbe (renders a page, dumps diagnostics)
  VisualDiff/         Retro96-vs-Chromium pixel/geometry diff harness (Playwright)
  html-websites/      the 1999 QA suite (one page per checklist section + Acid1 + Y2K + broken HTML)
testdata/             real-world period pages + generated era assets
docs/                 screenshots used in this README
scripts/              helper scripts (visual_analysis.py)
Retro96.sln           solution file
```

## Building

Requires the .NET 11 SDK. Engine and tests run on Linux; the WinForms shell needs `EnableWindowsTargeting` to cross-compile from Linux, or just build it natively on Windows.

```
cd retro96
dotnet build Retro96.sln
```

## Running the tests

```
cd tests/RetroTests  && dotnet test      # engine/JS/DOM/forms/frames + CSS2 + the 1999 QA suite (410)
cd tests/VbsTests    && dotnet test      # VBScript 5.0 semantics (54)
cd tests/JsPageTests && dotnet run       # live script-contract checks (28, IE5 + NS4.7 personas)
cd tests/LayoutLab   && dotnet run       # layout lab, all checks
cd tests/VisualDiff  && dotnet run       # pixel diff vs Chromium (needs playwright install)
```

Inspect a single page in detail:

```
cd tests/LayoutLab && dotnet run -- ../../testdata/voyagersisland.html 800 600 png
```

Browse the 1999 QA suite by opening `tests/html-websites/test-index.html` — every page
self-reports its era contracts in-page (the same lines the xUnit suite asserts).

Inspect a single page in detail:

```
cd tests/LayoutLab && dotnet run -- ../../testdata/voyagersisland.html 800 600 png
```

Full visual diff against Chromium (needs `playwright install` once):

```
cd tests/VisualDiff && dotnet run
```

## License

MIT
