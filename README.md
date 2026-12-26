# Retro96

A from-scratch browser for Windows that renders the web the way it did in the late 1990s. Written in C# with its own HTML, CSS, layout, JavaScript and VBScript engines, and drawn with SkiaSharp.

The browser is about 102,000 lines of C#, roughly 72,000 of them in the engine (December 2026).

![Retro96 home page](docs/retro96-homepage.png)

## What it does

- HTML 4.01, CSS2 and DOM Level 1
- Frames, iframes, table layouts, `<font>`, `<marquee>` and `<blink>`
- JavaScript 1.3 / JScript 5.0 (ES3) with a JIT compiler, and VBScript 5.0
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

## Building

You need Windows and the .NET 11 SDK.

```
dotnet run --project retro96
```

## License

MIT
