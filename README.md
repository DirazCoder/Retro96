# Retro96

A from-scratch browser for Windows that renders the web the way it did in the late 1990s. Written in C# with its own HTML, CSS, layout, JavaScript and VBScript engines, and drawn with SkiaSharp.

The browser is about 102,000 lines of C#, roughly 72,000 of them in the engine (December 2026).

![Retro96 home page](docs/retro96-homepage.png)

## What it does

- HTML 4.01, CSS2 and DOM Level 1
- Frames, iframes, table layouts, `<font>`, `<marquee>` and `<blink>`
- JavaScript 1.3 / JScript 5.0 (ES3) with a JIT compiler, and VBScript 5.0
  with the same tiered design: a tree-walking reference interpreter, a
  bytecode VM and a JIT for hot procedures
- The IE5 DHTML object model and the Netscape 4.7 layer model
- HTTP and HTTPS, with cookies and caching
- Bookmarks, history, downloads, find, zoom and MIDI playback

There's no Java. `<applet>` shows its fallback content.

> **Photosensitivity warning:** pages can blink through HTML, CSS and JavaScript. Take care if flashing content affects you.

![spacejam.com/1996/ in Retro96](docs/spacejam-proof.png)

## Engine modes

Old pages often checked which browser they were running in. You can pick how Retro96 presents itself:

- **Retro96** (default), which combines features from both browser families
- Internet Explorer 3 or 5
- Netscape Navigator 3 or 4.7

## Plugins

Plugins are `.r96p` packages that run in a sandboxed process and only get the permissions you approve. Build them with the [Retro96 Plugin SDK](https://github.com/DirazCoder/Retro96-plugin-sdk).

## Architecture

```
network -> HTML/CSS parse -> DOM + scripts -> style -> layout -> SKPicture display lists
                         engine thread                             |
                                                         published frame
                                                                   v
                              UI thread: GPU tiles and layers -> screen
```

**Threads.** Each window has one long-lived engine thread that owns the DOM, scripts, style, layout, timers and display-list recording. It hands the UI thread immutable, reference-counted frames. The UI thread never waits on it: input goes into a queue (mouse moves and resizes collapse to the latest value), and scrolling moves the last frame right away.

**Incremental layout.** DOM changes mark nodes dirty. Only those get restyled and laid out again; a clean box is reused if its containing width and height haven't changed, and is just moved if something above it grew. Framesets, some float changes and table column re-measuring fall back to a full layout.

**Compositing.** Positioned content is recorded as separate paint chunks, so only dirty chunks are re-recorded. An element that script keeps moving can be promoted to its own bitmap layer, which is then moved without repainting. Layers are capped at 48 and 192 MB.

**GPU and culling.** SkiaSharp draws through an OpenGL surface. Display lists are rasterized into 512 px tiles, only for the visible area plus a margin, and reused while you scroll. A style change that only affects paint redraws the tiles under it. Inside clipped containers, subtrees that are out of view are skipped.

**Caches.** Fonts, decoded images (duplicate requests are merged, failures back off) and HTTP responses (LRU, 128 entries or 16 MB).

**Scripting.** Both engines have three tiers: a tree-walking reference interpreter, a bytecode VM and a JIT (the VM plus per-procedure IL for hot code — call and loop back-edge counting with on-stack replacement, guarded inline fast paths for integral and double arithmetic, statement fusion that keeps local/constant arithmetic chains in registers with no operand-stack traffic, and auto-tier refusals that keep shapes a lower tier wins — tiny and call-forwarding bodies on the reference walker, builtin-call-dense bodies on the VM). The browser uses the JIT for both by default; the interpreter stays the engine default so the differential test suites keep their reference baseline. `tests/VbsBench --tier all` measures all three tiers on every case interleaved in one process — the fair protocol when machine noise can slow a whole process by 2-5x.

To rule out an optimisation while debugging, set `RETRO96_INCREMENTAL_LAYOUT=0`, `RETRO96_COMPOSITE_LAYERS=0`, `RETRO96_JS_TIER=interpreter` or `RETRO96_VBS_TIER=interpreter`. The VBScript hot-procedure threshold can be tuned with `RETRO96_VBS_JIT_THRESHOLD` (1 = compile on first call).

## Building

You need Windows and the .NET 11 SDK.

```
dotnet run --project retro96
```

## License

MIT
