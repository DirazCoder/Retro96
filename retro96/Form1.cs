namespace Retro96;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using Retro96.Engine;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Html;
using Retro96.Engine.Js;
using Retro96.Engine.Layout;
using Retro96.Engine.Network;
using Retro96.Engine.Render;
using Retro96.Plugins;
using LayoutEngineApi = Retro96.Engine.Layout.LayoutEngine;

/// <summary>
/// Opt-in diagnostic logger. Set RETRO96_DEBUG=1 before launching to write
/// retro96-debug.log next to the executable.
/// </summary>
public static class DebugLog
{
    public static readonly bool Enabled =
        Environment.GetEnvironmentVariable("RETRO96_DEBUG") == "1";

    // Focused JavaScript/DOM diagnostics. RETRO96_DEBUG also enables JS logs.
    public static readonly bool JsEnabled =
        Enabled || Environment.GetEnvironmentVariable("RETRO96_JS_DEBUG") == "1";

    // Extra-verbose JavaScript property/function tracing.
    public static readonly bool JsTraceEnabled =
        Environment.GetEnvironmentVariable("RETRO96_JS_TRACE") == "1";

    internal static readonly bool PerformanceDiagnosticsEnabled =
        Environment.GetEnvironmentVariable("RETRO96_PERF_DEBUG") == "1";
    private static readonly string Path =
        System.IO.Path.Combine(AppContext.BaseDirectory, "retro96-debug.log");
    private static readonly object Lock = new();
    private static readonly Dictionary<string, int> PerformanceCounts = new(StringComparer.Ordinal);

    public static void Write(string message)
    {
        if (!Enabled) return;
        try
        {
            lock (Lock)
            {
                File.AppendAllText(Path,
                    $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never be the thing that crashes the app.
        }
    }

    // TODO: temporary, remove once the slow table scroll is found. Set
    // RETRO96_PERF_DEBUG=1 to write it; the header line shows this build is running.
    private static readonly string TimingPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        "retro96-timing.log");
    private static bool _timingHeaderWritten;

    public static void TimingNote(string note)
    {
        if (PerformanceDiagnosticsEnabled) AppendTiming($"| {note}");
    }

    private static void AppendTiming(string line)
    {
        try
        {
            System.IO.File.AppendAllText(TimingPath,
                $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch (System.IO.IOException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    [ThreadStatic] private static ScopeTimer? _currentScope;
    [ThreadStatic] private static Dictionary<string, int>? _notes;

    /// <summary>Attaches a cause to the next reflow line in the timing log.</summary>
    public static void Note(string note)
    {
        if (!PerformanceDiagnosticsEnabled) return;
        var notes = _notes ??= new(StringComparer.Ordinal);
        if (notes.TryGetValue(note, out int count)) notes[note] = count + 1;
        else if (notes.Count < 32) notes[note] = 1;
    }

    /// <summary>Times the enclosing scope. A slow outermost scope is logged on
    /// one line together with every scope nested inside it.</summary>
    public static IDisposable? Time(string label)
    {
        if (!PerformanceDiagnosticsEnabled) return null;
        if (!_timingHeaderWritten)
        {
            _timingHeaderWritten = true;
            AppendTiming("| timing started");
        }
        return _currentScope = new ScopeTimer(label, _currentScope);
    }

    private sealed class ScopeTimer(string label, ScopeTimer? parent) : IDisposable
    {
        private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();
        // One entry per nested scope: its own line, then its subtree already indented.
        private readonly List<List<string>> _children = new();
        private double _childMs;

        public void Dispose()
        {
            double ms = System.Diagnostics.Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            _currentScope = parent;

            string notes = "";
            if (label == "reflow" && _notes is { Count: > 0 })
            {
                notes = " {" + string.Join("; ", _notes.Select(note =>
                    note.Value == 1 ? note.Key : $"{note.Key} x{note.Value}")) + "}";
                _notes.Clear();
            }

            var tree = new List<string>();
            int count = _children.Count == 0 ? 0 : _children.Count + 1;
            for (int i = 0; i < count; i++)
            {
                bool last = i == count - 1;
                var child = last ? new List<string> { $"other: {ms - _childMs:F0} ms" } : _children[i];
                tree.Add((last ? "└─ " : "├─ ") + child[0]);
                tree.AddRange(child.Skip(1).Select(line => (last ? "    " : "│   ") + line));
            }

            if (parent != null)
            {
                tree.Insert(0, $"{label}: {ms:F0} ms{notes}");
                parent._children.Add(tree);
                parent._childMs += ms;
                return;
            }

            // Every presented frame is logged, however quick, so the gaps between them show.
            if (ms < 8 && label != "present")
                return;

            string text = $"| {label} | {ms:F0} ms{notes}";
            if (tree.Count > 0)
                text += string.Concat(tree.Select(line => $"{Environment.NewLine}             |   {line}")) +
                    Environment.NewLine;
            AppendTiming(text);
        }
    }

    public static void WritePerformanceOnce(string key, string message)
    {
        if (!PerformanceDiagnosticsEnabled) return;
        try
        {
            lock (Lock)
            {
                int count = PerformanceCounts.GetValueOrDefault(key) + 1;
                PerformanceCounts[key] = count;
                // Log the 1st, 10th, 100th... hit so repeats show without flooding.
                int step = count;
                while (step % 10 == 0) step /= 10;
                if (step != 1) return;
                string times = count == 1 ? "" : $" (x{count})";
                File.AppendAllText(Path,
                    $"[{DateTime.Now:HH:mm:ss.fff}] [PERF] {message}{times}{Environment.NewLine}");
            }
        }
        catch
        {
            // Performance diagnostics must not interfere with page execution.
        }
    }

    public static void WriteException(string context, Exception ex) =>
        Write($"{context} THREW: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");

    public static void JsWrite(string message)
    {
        if (!JsEnabled) return;
        try
        {
            lock (Lock)
            {
                File.AppendAllText(Path,
                    $"[{DateTime.Now:HH:mm:ss.fff}] [JSDBG] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Diagnostics must never affect page execution.
        }
    }
}

public partial class Form1 : Form
{
    private static readonly HashSet<string> SavedHtmlVoidElements =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "area", "base", "basefont", "br", "col", "embed", "frame",
            "hr", "img", "input", "isindex", "link", "meta", "param",
            "source", "track", "wbr"
        };
    private static readonly HashSet<string> ReservedFileNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5",
            "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4",
            "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

    // Controls
    private readonly ToolStrip _toolbar = new();
    private readonly ToolStripDropDownButton _btnFile = new("File");
    private readonly ToolStripButton _btnBack = new("←");
    private readonly ToolStripButton _btnForward = new("→");
    private readonly ToolStripButton _btnReload = new("⟳");
    private readonly ToolStripButton _btnStop = new("■");
    private readonly ToolStripButton _btnPrint = new("Print");
    private float _textSizeScale = 1f;
    private readonly ToolStripMenuItem _textOnlyModeMenuItem = new("Text-Only mode")
    {
        CheckOnClick = true
    };
    private readonly ToolStripTextBox _txtUrl = new();
    private readonly ToolStripButton _btnGo = new("Go");
    private readonly BrowserCanvas _canvas = new();
    private readonly StatusStrip _statusStrip = new();
    private readonly ToolStripStatusLabel _statusLabel = new();
    private const bool ThrobberEnabled = false;
    private readonly SKGLControl _throbberBox = new();

    // Throbber state
    private DecodedImage? _throbberDecoded;
    private int _throbberFrameIndex;
    private System.Windows.Forms.Timer? _throbberTimer;
    private SKBitmap? _staticBitmap;
    private string? _throbberDiag;   // why static.png is missing, drawn into the box
    private bool _isLoading;

    // Session state
    private readonly NavigationHistory _history = new();
    private BrowserCanvas.FrameView? _lastNavigatedFrame;

    // Certificate-error recovery: the URL whose TLS failed, kept so the
    // error page's window.acceptCertRisk() hook (registered while this is
    // set) can re-navigate.  Capped to avoid a confirm-dialog retry loop.
    private string? _pendingCertRetryUrl;
    private int _certRetryCount;
    private readonly HashSet<string> _visitedUrls = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Form1> _childWindows = new();
    private CancellationTokenSource? _loadCts;
    private readonly Dictionary<string, Task<HttpResult>> _prefetchedScripts = new();
    private System.Windows.Forms.Timer? _metaRefreshTimer;
    private string? _currentPageUrl;
    private string? _referrerUrl;          // document.referrer for the next page
    private string? _selectedStyleSheetTitle;
    private string? _styleSelectionPageUrl;
    private bool _pageStylesDisabled;

    // User preferences (search engine etc.); persisted per-user with a portable retro96.ini mirror
    private readonly UserSettings _settings;
    // Process DPI awareness is selected by Program before any controls exist,
    // so keep the startup value separate from the editable preference. This
    // prevents changing the checkbox at runtime from making a live monitor
    // transition half-scaled before the required restart.
    private bool _highDpiScaleModeActive;

    // Guards against meta-refresh chains that loop forever
    private string? _metaRefreshChainStartUrl;
    private int _metaRefreshChainCount;
    private bool _isMetaRefreshNav;
    private int _pluginRedirectDepth;
    private const int MaxMetaRefreshChain = 10;

    private long _navGeneration;

    // Engine components
    private readonly CookieStore _cookieStore;
    private readonly System.Windows.Forms.Timer _cookieSaveTimer = new() { Interval = 30_000 };
    private readonly ImageCache _imageCache = new();
    private readonly FontCache _fontCache = new();
    private ResourceLoader? _resourceLoader;
    private readonly HttpClient _httpClient = new();
    private static readonly System.Net.Http.HttpClient _pluginHttpClient = new(new System.Net.Http.HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
    });
    private bool _hostOpenedLocalDocument;
    /// <summary>First page of a window another window opened.</summary>
    private string? _startUrl;

    // Per-page JS
    private JsScope? _globalScope;
    private JsInterpreter? _jsInterpreter;
    private DocumentBindingsState? _jsState;

    // C# plugin host. Plugins are loaded after the shell/engine are initialized
    // so their APIs can safely target the live browser window.
    private PluginManager? _pluginManager;
    private ToolStripMenuItem? _pluginCommandsMenu;
    internal BrowserCanvas PluginCanvas => _canvas;

    internal string? PluginCurrentUrl => _currentPageUrl;

    /// <summary>History surface for the VBS window object (history.length,
    /// history.go(0) reload): the real navigation history.</summary>
    public int HistoryCount => _history.Count;
    public string? HistoryCurrent => _history.Current;
    internal bool PluginDevMode => _settings.PluginDevMode;

    internal string PluginCurrentTitle => Text;

    internal string PluginUserAgent => BrowserRuntime.UserAgent;

    internal sealed record PluginEmbeddedSource(
        Stream Body, int StatusCode, IReadOnlyDictionary<string, string> Headers,
        string? ContentType, string? Charset, string EffectiveUrl, bool CanSeek, long? Length) : IDisposable
    {
        public void Dispose() { Body.Dispose(); }
    }

    internal async Task<PluginEmbeddedSource> OpenPluginEmbeddedSourceAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw new InvalidDataException("Embedded source URL is invalid.");
        if (uri.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = ParsedUrl.Parse(uri.AbsoluteUri);
            string? path = LocalPathFromFileUrl(parsed);
            if (path == null || !File.Exists(path)) throw new FileNotFoundException("Embedded source was not found.", path);
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            return new PluginEmbeddedSource(fs, 200, new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase),
                MimeFromExtension(path), null, CanonicalFileUrl(path), true, fs.Length);
        }
        if (uri.Scheme.Equals("data", StringComparison.OrdinalIgnoreCase))
        {
            int comma = url.IndexOf(',');
            if (comma < 0) throw new InvalidDataException("Malformed data URL.");
            string meta = url[..comma];
            string dataPart = url[(comma + 1)..];
            byte[] bytes = meta.Contains(";base64", StringComparison.OrdinalIgnoreCase)
                ? Convert.FromBase64String(Uri.UnescapeDataString(dataPart))
                : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(dataPart));
            return new PluginEmbeddedSource(new MemoryStream(bytes, writable: false), 200, new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase),
                meta.Split(';').FirstOrDefault(x => x.StartsWith("data:", StringComparison.OrdinalIgnoreCase))?[5..] ?? "text/plain", null, uri.AbsoluteUri, true, bytes.Length);
        }
        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            throw new SecurityException("Embedded sources may only use http, https, file, or data URLs.");

        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", PluginUserAgent);
        if (BrowserRuntime.ReferrerEnabled && !string.IsNullOrWhiteSpace(_currentPageUrl))
            request.Headers.TryAddWithoutValidation("Referer", _currentPageUrl);
        try
        {
            string cookie = _cookieStore.Get(ParsedUrl.Parse(uri.AbsoluteUri));
            if (!string.IsNullOrEmpty(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }
        catch { }
        var response = await _pluginHttpClient.SendAsync(request, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            int status = (int)response.StatusCode;
            response.Dispose();
            throw new InvalidOperationException($"Embedded source request failed with HTTP {status}.");
        }
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        string? contentType = response.Content.Headers.ContentType?.MediaType;
        string? charset = response.Content.Headers.ContentType?.CharSet;
        string effective = response.RequestMessage?.RequestUri?.AbsoluteUri ?? uri.AbsoluteUri;
        long? length = response.Content.Headers.ContentLength;
        // Keep the HttpResponseMessage alive by wrapping its content stream.
        return new PluginEmbeddedSource(new ResponseOwnedStream(response, stream), (int)response.StatusCode,
            response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase),
            contentType, charset, effective, false, length);
    }

    internal async Task<PluginSandboxSession.PluginNetworkStream> OpenPluginNetworkStreamAsync(
        PluginSandboxProtocol.NetworkRequestPayload request, PluginManager.PluginRecord record, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri)) throw new InvalidDataException("Plugin network URL is invalid.");
        if (uri.Scheme is not ("http" or "https" or "file" or "data"))
            throw new SecurityException("Plugin network requests may only use http, https, file, or data URLs.");

        if (uri.Scheme is "file" or "data")
        {
            var local = await OpenPluginEmbeddedSourceAsync(uri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
            return new PluginSandboxSession.PluginNetworkStream(local.Body, local.StatusCode, local.Headers, local.ContentType, local.Charset, local.EffectiveUrl, local.CanSeek, local.Length);
        }

        var method = new System.Net.Http.HttpMethod(request.Method?.Trim().ToUpperInvariant() ?? "GET");
        using var message = new System.Net.Http.HttpRequestMessage(method, uri);
        message.Headers.TryAddWithoutValidation("User-Agent", PluginUserAgent);
        if (BrowserRuntime.ReferrerEnabled && !string.IsNullOrWhiteSpace(_currentPageUrl))
            message.Headers.TryAddWithoutValidation("Referer", _currentPageUrl);
        foreach (var pair in request.Headers ?? new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase))
            message.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        try
        {
            string cookie = _cookieStore.Get(ParsedUrl.Parse(uri.AbsoluteUri));
            if (!string.IsNullOrEmpty(cookie) && !(request.Headers?.Keys.Any(k => k.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) ?? false))
                message.Headers.TryAddWithoutValidation("Cookie", cookie);
        }
        catch { }
        if (!string.IsNullOrEmpty(request.BodyBase64))
        {
            var bytes = Convert.FromBase64String(request.BodyBase64);
            message.Content = new ByteArrayContent(bytes);
            if (!string.IsNullOrWhiteSpace(request.ContentType)) message.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(request.ContentType);
        }
        var response = await _pluginHttpClient.SendAsync(message, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var detached = await ResponseOwnedStream.DetachAsync(response, cancellationToken).ConfigureAwait(false);
        return new PluginSandboxSession.PluginNetworkStream(detached.Stream, (int)response.StatusCode, detached.Headers, detached.ContentType, detached.Charset, detached.EffectiveUrl, false, detached.Length);
    }

    private static string MimeFromExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".dcr" or ".dir" or ".dxr" => "application/x-director",
        ".mov" => "video/quicktime",
        _ => "application/octet-stream"
    };

    private sealed class ResponseOwnedStream : Stream
    {
        private readonly System.Net.Http.HttpResponseMessage _response;
        private readonly Stream _inner;
        public ResponseOwnedStream(System.Net.Http.HttpResponseMessage response, Stream inner) { _response=response; _inner=inner; }
        public static async Task<(Stream Stream, IReadOnlyDictionary<string,string> Headers, string? ContentType, string? Charset, string EffectiveUrl, long? Length, IDisposable Owner)> DetachAsync(System.Net.Http.HttpResponseMessage response, CancellationToken ct)
        {
            var inner = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var stream = new ResponseOwnedStream(response, inner);
            return (stream, response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase), response.Content.Headers.ContentType?.MediaType, response.Content.Headers.ContentType?.CharSet, response.RequestMessage?.RequestUri?.AbsoluteUri ?? "", response.Content.Headers.ContentLength, stream);
        }
        protected override void Dispose(bool disposing) { if (disposing) { try { _inner.Dispose(); } catch { } try { _response.Dispose(); } catch { } } base.Dispose(disposing); }
        public override bool CanRead => _inner.CanRead; public override bool CanSeek => _inner.CanSeek; public override bool CanWrite => _inner.CanWrite; public override long Length => _inner.Length; public override long Position { get=>_inner.Position; set=>_inner.Position=value; }
        public override void Flush()=>_inner.Flush(); public override int Read(byte[] buffer,int offset,int count)=>_inner.Read(buffer,offset,count); public override long Seek(long offset,SeekOrigin origin)=>_inner.Seek(offset,origin); public override void SetLength(long value)=>_inner.SetLength(value); public override void Write(byte[] buffer,int offset,int count)=>_inner.Write(buffer,offset,count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct=default)=>_inner.ReadAsync(buffer,ct);
    }

    public Form1() : this(UserSettings.Load())
    {
    }

    internal Form1(UserSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        // A window that discards its state gets a private jar that never reaches disk.
        _cookieStore = _settings.DiscardPageStateOnClose ? new CookieStore() : CookieDatabase.Jar;
        _cookieSaveTimer.Tick += (_, _) => PersistCookies();
        _cookieSaveTimer.Start();
        _highDpiScaleModeActive = _settings.HighDpiScaleMode;
        BrowserRuntime.Apply(_settings);
        InitializeComponent();
        InitializeBrowser();
        // One dedicated engine thread per tab-window: DOM, JS, VBScript,
        // style, layout, timers and display-list recording move off the UI
        // thread. Same-window frames share it (they live in the canvas).
        // STA + message loop; cooperative shutdown; no Thread.Abort.
        var engine = new Engine.Threading.EngineThread("Retro96-Engine");
        _canvas.AttachEngineThread(engine);
        _canvas.ZoomFactor = _settings.DefaultPageZoomPercent / 100f;
        InitializeBuiltInFeatures();
        _pluginManager = new PluginManager(this);
        _httpClient.PluginRuleEvaluator = _pluginManager.EvaluateNetworkRules;
    }

    // ─────────────────────────────────────────────────────────────────────
    // UI setup
    // ─────────────────────────────────────────────────────────────────────

    private void InitializeComponent()
    {
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;

        Text = "Retro96";
        Size = new Size(1024, 760);
        MinimumSize = new Size(640, 480);
        StartPosition = FormStartPosition.CenterScreen;
        FormClosing += (s, e) =>
        {
            // window_onunload is page script: run it ON the engine as the
            // engine's last batch, then shut down. Order matters: script
            // first (it may save state), cancel+join after.
            _canvas.RunEngineWork(() => _canvas.FireUnload());
            if (IsWelcomeUrl(_currentPageUrl))
            {
                _settings.WelcomeDismissed = true;
                _settings.Save();
            }
            _loadCts?.Cancel();
            // Cancel running scripts cooperatively and join the engine
            // thread BEFORE disposing the caches/interpreters it may still
            // be touching. RequestCancel unwinds within 32-64 nodes, so
            // this join is prompt even mid-script.
            _canvas.ShutdownEngine();
            if (_settings.DiscardPageStateOnClose)
            {
                _canvas.ClearForNavigation();
                _cookieStore.ClearAll();
            }
            _cookieSaveTimer.Dispose();
            PersistCookies();
            _pluginManager?.RaiseHostShuttingDown();
            _pluginManager?.Dispose();
            _pluginManager = null;
            _pluginPcmMixer.Dispose();
            DisposeBuiltInFeatures();
            _resourceLoader?.Dispose();
            _imageCache?.Dispose();
            _fontCache?.Dispose();
            _globalScope = null;
            _jsState = null;
            _jsInterpreter = null;
            _currentPageUrl = null;
            foreach (var child in _childWindows.ToArray())
                child.Close();
        };

        _txtUrl.AutoSize = false;
        _txtUrl.Width = 480;

        _toolbar.Items.Add(_btnFile);
        _toolbar.Items.Add(_btnBack);
        _toolbar.Items.Add(_btnForward);
        _toolbar.Items.Add(_btnReload);
        _toolbar.Items.Add(_btnStop);
        _toolbar.Items.Add(new ToolStripSeparator());
        _toolbar.Items.Add(_txtUrl);
        _toolbar.Items.Add(_btnGo);
        _toolbar.Items.Add(new ToolStripSeparator());
        _toolbar.Items.Add(_btnPrint);
        _btnBack.Enabled = false;
        _btnForward.Enabled = false;
        _btnStop.Enabled = false;

        _btnFile.DropDownItems.Add("Plugin Addons\u2026").Click += (s, e) => _pluginManager?.OpenManager(this);
        _btnFile.DropDownItems.Add(new ToolStripSeparator());
        _btnFile.DropDownItems.Add("Open Local HTML\u2026").Click += (s, e) => OpenHtmlFile();
        _btnFile.DropDownItems.Add("Open New Window").Click += (s, e) => OpenNewBrowserWindow("about:blank");
        _btnFile.DropDownItems.Add("Preferences\u2026").Click += (s, e) => ShowPreferencesDialog();
        _btnFile.DropDownItems.Add(new ToolStripSeparator());
        _btnFile.DropDownItems.Add("Save As\u2026").Click += (s, e) => SaveCurrentPageAs();
        _btnFile.DropDownItems.Add("Send Page\u2026").Click += (s, e) => SendCurrentPage();
        _btnFile.DropDownItems.Add(new ToolStripSeparator());
        var textSizeMenu = new ToolStripMenuItem("Text Size");
        foreach (var (label, zoom) in new[]
        {
            ("Smallest", 0.75f),
            ("Small", 0.875f),
            ("Medium", 1f),
            ("Large", 1.25f),
            ("Largest", 1.5f)
        })
        {
            var item = new ToolStripMenuItem(label)
            {
                Tag = zoom,
                Checked = zoom == _textSizeScale,
                CheckOnClick = true
            };
            item.Click += (_, _) =>
            {
                _textSizeScale = (float)item.Tag;
                foreach (ToolStripMenuItem option in textSizeMenu.DropDownItems)
                    option.Checked = ReferenceEquals(option, item);
                if (_currentPageUrl != null)
                    Reload();
            };
            textSizeMenu.DropDownItems.Add(item);
        }
        _btnFile.DropDownItems.Add(textSizeMenu);
        _textOnlyModeMenuItem.Checked = !_settings.LoadImages;
        _textOnlyModeMenuItem.CheckedChanged += (_, _) =>
        {
            bool loadImages = !_textOnlyModeMenuItem.Checked;
            if (_settings.LoadImages == loadImages) return;
            _settings.LoadImages = loadImages;
            _settings.Save();
            BrowserRuntime.Apply(_settings);
            if (_currentPageUrl != null)
                Reload();
        };
        _btnFile.DropDownItems.Add(_textOnlyModeMenuItem);
        _btnFile.DropDownItems.Add(new ToolStripSeparator());
        _btnFile.DropDownItems.Add("Exit").Click += (s, e) => Application.Exit();
        _pluginCommandsMenu = new ToolStripMenuItem("Plugin Commands");
        _pluginCommandsMenu.Visible = false;
        _btnFile.DropDownItems.Add(_pluginCommandsMenu);

        _throbberBox.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _throbberBox.PaintSurface += (s, e) =>
        {
            var canvas = e.Surface.Canvas;
            canvas.Clear(SKColors.Transparent);

            var target = new SKRect(0, 0, e.Info.Width, e.Info.Height);
            if (_isLoading && _throbberDecoded != null && _throbberDecoded.Frames.Count > 0)
            {
                var frame = _throbberDecoded.Frames[_throbberFrameIndex % _throbberDecoded.Frames.Count];
                if (frame?.SkBitmap != null)
                    canvas.DrawBitmap(frame.SkBitmap, target, SKSamplingOptions.Default);
            }
            else if (_staticBitmap != null)
            {
                canvas.DrawBitmap(_staticBitmap, target, SKSamplingOptions.Default);
            }
            else if (_throbberDiag != null)
            {
                using var bg = new SKPaint { Color = SKColors.MistyRose, IsAntialias = false };
                canvas.DrawRect(target, bg);
                using var typeface = SKTypeface.FromFamilyName("Segoe UI");
                using var font = new SKFont(typeface, 7f);
                using var text = new SKPaint { Color = SKColors.DarkRed, IsAntialias = true };
                canvas.DrawText(_throbberDiag, 4f, Math.Max(10f, 4f + font.Size), SKTextAlign.Left, font, text);
            }
        };

        _canvas.Dock = DockStyle.Fill;
        _canvas.NavigateRequested += url => OnUiThread(() => OnCanvasNavigateRequested(url));
        _canvas.StatusChanged += OnCanvasStatusChanged;
        _canvas.NewWindowRequested += url => OnUiThread(() => OpenNewBrowserWindow(url));
        _canvas.FrameNavigationRequested += request => OnUiThread(() => OnFrameNavigationRequested(request));
        _canvas.ExternalProtocolRequested += url => OnUiThread(() => OpenExternalProtocol(url));
        _canvas.FormSubmitRequested += submit => OnUiThread(() => OnFormSubmitted(submit));

        // Context-menu navigation hooks
        _canvas.BackRequested += NavigateBack;
        _canvas.FrameReloadRequested += view => OnUiThread(() => ReloadFrame(view));
        _canvas.FrameSourceApplier = ApplyFrameSourceAsync;
        _canvas.ScriptNavigationAllowed = url =>
            ScriptMayNavigate(url, _canvas.PageDocument?.BaseUrl?.ToAbsolute());
        _canvas.FileNavigationBlocked += () => OnUiThread(ReportFileBlocked);
        _canvas.ForwardRequested += NavigateForward;
        _canvas.ReloadRequested += Reload;

        _statusStrip.Items.Add(_statusLabel);
        _statusStrip.Dock = DockStyle.Bottom;
        // Keep enough vertical room for the native status-strip renderer's
        // border/padding plus the full status-font ascent/descent.  A fixed
        // 24px strip could clip the lower part of short live-status messages
        // such as "Done" on some font/DPI combinations.
        _statusStrip.AutoSize = false;
        var statusFont = SystemFonts.StatusFont ?? SystemFonts.DefaultFont;
        _statusStrip.Height = Math.Max(28, statusFont.Height + 10);
        _statusStrip.Padding = Padding.Empty;
        _statusStrip.Visible = true;
        _statusStrip.SizingGrip = false;
        _statusStrip.RenderMode = ToolStripRenderMode.System;
        _statusLabel.AutoSize = false;
        _statusLabel.Font = statusFont;
        _statusLabel.Margin = Padding.Empty;
        _statusLabel.Padding = new Padding(4, 0, 4, 0);
        _statusLabel.DisplayStyle = ToolStripItemDisplayStyle.Text;
        // Website-driven window.status tickers rely on the native status bar's
        // leading edge and often pad/rotate the string themselves. Centering the
        // label made those updates appear trapped in a small band in the middle
        // of the strip. Use the full spring-expanded strip from the left edge so
        // the site's own horizontal ticker can traverse the entire available area.
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _statusLabel.Text = "Ready";
        _statusLabel.Spring = true;

        Controls.Add(_canvas);
        Controls.Add(_statusStrip);
        Controls.Add(_toolbar);
        Controls.Add(_throbberBox);
        _throbberBox.Visible = ThrobberEnabled;

        _btnBack.Click += (s, e) => NavigateBack();
        _btnForward.Click += (s, e) => NavigateForward();
        _btnReload.Click += (s, e) => Reload();
        _btnStop.Click += (s, e) => _loadCts?.Cancel();
        _btnPrint.Click += (s, e) => PrintPage();

        _btnGo.Click += (s, e) => NavigateOrSearch(_txtUrl.Text);
        KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.D)
            {
                AddCurrentPageBookmark();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if (_pluginShortcuts.TryGetValue(e.KeyData, out var shortcut)) { try { shortcut.Callback(); } catch (Exception ex) { DebugLog.WriteException($"Plugin shortcut '{shortcut.PluginId}'", ex); } e.Handled = true; e.SuppressKeyPress = true; }
        };

        _txtUrl.KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                NavigateOrSearch(_txtUrl.Text);
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };

        Load += (s, e) =>
        {
            float scale = _highDpiScaleModeActive && DeviceDpi > 0
                ? DeviceDpi / 96f : 1f;
            if (scale > 1.01f)
            {
                Size = new Size((int)(Width * scale), (int)(Height * scale));
                _txtUrl.Width = (int)(480 * scale);
            }

            // Land on the configured home page instead of a blank canvas.
            NavigateTo(_startUrl ??
                (_settings.WelcomeDismissed ? _settings.HomePageUrl : "retro96:welcome"));
            SetAppIcon();
        };

        Resize += (s, e) => PositionThrobber();
        DpiChanged += (s, e) =>
        {
            if (!_highDpiScaleModeActive) return;

            // PerMonitorV2 delivers the monitor transition here.  Form1 uses
            // AutoScaleMode.None because the retro shell owns its pixel layout,
            // so update the handful of explicitly sized shell controls here and
            // let Windows provide the recommended window bounds.
            Bounds = e.SuggestedRectangle;
            float scale = Math.Max(1f, e.DeviceDpiNew / 96f);
            _txtUrl.Width = (int)Math.Round(480f * scale);
            PositionThrobber();
        };
    }

    // Base size at 96 DPI; scaled by the monitor's DPI in PositionThrobber.
    private const int ThrobberBaseSize = 56;

    private void PositionThrobber()
    {
        if (!ThrobberEnabled || _throbberBox == null || _throbberBox.IsDisposed) return;

        float scale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int size = (int)(ThrobberBaseSize * scale);
        int margin = (int)(6 * scale);

        _throbberBox.Size = new Size(size, size);
        // ClientSize, not Width: Width includes the window frame and pushed
        // the old 20px box off the right edge.
        _throbberBox.Location = new Point(ClientSize.Width - size - margin, margin);
        _throbberBox.BringToFront();
    }

    private void InitializeBrowser()
    {
        _resourceLoader = new ResourceLoader(_cookieStore);
        _imageCache.CookieStore = _cookieStore;
        _imageCache.HostOpenedLocalPage = _hostOpenedLocalDocument;

        // An image that failed transiently and later recovered (cooldown
        // refetch triggered from a paint) has nobody awaiting it — repaint
        // so it actually appears instead of waiting for an unrelated redraw.
        _imageCache.ImageRecovered += _ =>
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(() => _canvas.RequestRerender());
            }
            catch (ObjectDisposedException) { /* closing */ }
            catch (InvalidOperationException) { /* handle gone */ }
        };

        _canvas.SetResourceLoader(_resourceLoader);

        // THE measurement hookup: InlineLayout measures every text run,
        // table column, button label and select width — and it was never
        // given the FontCache, so every width fell back to the
        // characters × 8px heuristic. The renderer and layout now share
        // the same SkiaSharp font metrics, so measured and drawn widths
        // stay aligned. This fixes drifting/colliding text, incorrectly
        // sized buttons, and table columns that used to overestimate width.
        InlineLayout.SetFontCache(_fontCache);

        // JS history.back()/forward()/go() actually navigates
        _history.NavigationRequested += url => BeginInvoke(() => NavigateTo(url));
    }

    // ─────────────────────────────────────────────────────────────────────
    // Address bar: URL or search
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Address-bar dispatch: URL-looking text navigates, anything else is
    /// a web search through the configured engine (FrogFind by default,
    /// user-changeable in File → Preferences… or retro96.ini).
    /// </summary>
    private void NavigateOrSearch(string text)
    {
        string t = (text ?? "").Trim();
        if (t.Length == 0) return;

        // Local paths/URLs get first-class treatment. This prevents Windows
        // paths containing spaces from being sent to search, and lets a
        // locally-opened page address another existing file beside it.
        if (FileUrls.TryResolveAddressBarInput(t, _currentPageUrl, out string localUrl))
        {
            NavigateTo(localUrl);
            return;
        }

        if (LooksLikeUrl(t))
        {
            NavigateTo(t);
            return;
        }

        string template = UserSettings.NormalizeSearchTemplate(_settings.SearchQueryUrl);
        NavigateTo(template.Replace("%s", ParsedUrl.PercentEncode(t)));
    }

    private static bool LooksLikeUrl(string t)
    {
        if (t.Contains(' ')) return false;
        if (t.StartsWith("//")) return true;

        // scheme:path — a letter first, then letters/digits/+/-/. up to ':'
        int colon = t.IndexOf(':');
        if (colon > 0 && char.IsLetter(t[0]) &&
            t[..colon].All(c => char.IsLetterOrDigit(c) || c is '+' or '-' or '.'))
            return true;

        if (t.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.Contains('.')) return true;
        if (t.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void ShowPreferencesDialog()
    {
        using var dialog = new PreferencesDialog(_settings, _pluginManager);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var updated = dialog.Settings;
        bool highDpiModeChanged = updated.HighDpiScaleMode != _settings.HighDpiScaleMode;
        _settings.SearchQueryUrl = UserSettings.NormalizeSearchTemplate(updated.SearchQueryUrl);
        _settings.HomePageUrl = updated.HomePageUrl;
        _settings.EngineMode = updated.EngineMode;
        _settings.UserAgentOverride = updated.UserAgentOverride;
        _settings.BackgroundMode = updated.BackgroundMode;
        _settings.ForcedBackgroundColor = updated.ForcedBackgroundColor;
        _settings.LoadImages = updated.LoadImages;
        _settings.EnableJavaScript = updated.EnableJavaScript;
        _settings.EnableVBScript = updated.EnableVBScript;
        _settings.AllowScriptedWindows = updated.AllowScriptedWindows;
        _settings.HighDpiScaleMode = updated.HighDpiScaleMode;
        _settings.DefaultPageZoomPercent = updated.DefaultPageZoomPercent;
        _settings.LoadStylesheets = updated.LoadStylesheets;
        _settings.LoadFrames = updated.LoadFrames;
        _settings.AllowFormSubmissions = updated.AllowFormSubmissions;
        _settings.EnableExternalScripts = updated.EnableExternalScripts;
        _settings.EnableJavaScriptEval = updated.EnableJavaScriptEval;
        _settings.EnableJavaScriptTimers = updated.EnableJavaScriptTimers;
        _settings.EnableJavaScriptDialogs = updated.EnableJavaScriptDialogs;
        _settings.JavaScriptMaxExecutionSeconds = updated.JavaScriptMaxExecutionSeconds;
        _settings.JavaScriptMemoryLimitMb = updated.JavaScriptMemoryLimitMb;
        _settings.JavaScriptMaxCallDepth = updated.JavaScriptMaxCallDepth;
        _settings.MaxScriptSpliceTokens = updated.MaxScriptSpliceTokens;
        _settings.FollowHttpRedirects = updated.FollowHttpRedirects;
        _settings.RequestCompressedResponses = updated.RequestCompressedResponses;
        _settings.MaxHttpRedirects = updated.MaxHttpRedirects;
        _settings.HttpConnectTimeoutSeconds = updated.HttpConnectTimeoutSeconds;
        _settings.HttpResponseTimeoutSeconds = updated.HttpResponseTimeoutSeconds;
        _settings.MaxConcurrentResourceFetches = updated.MaxConcurrentResourceFetches;
        _settings.MaxResourceFetchesPerPage = updated.MaxResourceFetchesPerPage;
        _settings.FollowMetaRefresh = updated.FollowMetaRefresh;
        _settings.EnableCookies = updated.EnableCookies;
        _settings.SendReferrer = updated.SendReferrer;
        _settings.AnimateImages = updated.AnimateImages;
        _settings.AnimatedGifSpeedPercent = updated.AnimatedGifSpeedPercent;
        _settings.BlinkText = updated.BlinkText;
        _settings.BlinkIntervalMilliseconds = updated.BlinkIntervalMilliseconds;
        _settings.MarqueeText = updated.MarqueeText;
        _settings.MarqueeSpeedPercent = updated.MarqueeSpeedPercent;
        _settings.TrustMode = updated.TrustMode;
        _settings.HostCheckImages = updated.HostCheckImages;
        _settings.DiscardPageStateOnClose = updated.DiscardPageStateOnClose;
        _settings.PluginDevMode = updated.PluginDevMode;
        _settings.Save();
        BrowserRuntime.Apply(_settings);
        _textOnlyModeMenuItem.Checked = !_settings.LoadImages;
        _canvas.ZoomFactor = _settings.DefaultPageZoomPercent / 100f;

        // Preferences are live for the current page where possible.  A reload
        // is required for navigator/User-Agent, scripting and newly tightened
        // resource policy to apply consistently to the active document.
        if (_currentPageUrl != null)
            Reload();
        else
            _canvas.RequestRerender();

        if (highDpiModeChanged)
        {
            MessageBox.Show(this,
                "High-DPI scale mode has been saved. Restart Retro96 for the new Windows DPI awareness mode to take effect.",
                "Retro96", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void ResolveDocumentStyles(DomDocument document, float viewportWidth = 800f)
    {
        document.TextSizeScale = _textSizeScale;
        // CSS expression() bodies run in the page's live JS interpreter —
        // the same engine that ran the page scripts, with its sandbox limits
        // (time cap, call depth, memory). Null when no interpreter is live.
        ComputedStyle.ExpressionEvaluator =
            _jsInterpreter != null && BrowserRuntime.ScriptingEnabled
                ? body =>
                  {
                      try
                      {
                          var v = _jsInterpreter.ExecuteString("(" + body + ")");
                          return v.Type == Engine.Js.JsType.String
                              ? v.GetString()
                              : v.ToJsString();
                      }
                      catch
                      {
                          return null;
                      }
                  }
                : null;
        StyleResolver.Resolve(document, viewportWidth);
    }

    private static string EscapeHtmlText(string? s) =>
        (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;")
                 .Replace(">", "&gt;").Replace("\"", "&quot;");

    // ─────────────────────────────────────────────────────────────────────
    // Navigation
    // ─────────────────────────────────────────────────────────────────────

    public async void NavigateTo(string rawUrl) => await NavigateAsync(rawUrl);

    /// <summary>Supersedes whatever is still loading: its token is cancelled
    /// and its generation goes stale.</summary>
    private long BeginNavigation()
    {
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();

        // The superseded load skips its own cleanup, and about: or file:
        // targets never touch these.
        Cursor = Cursors.Default;
        _btnStop.Enabled = false;
        _isLoading = false;
        _throbberBox.Invalidate();
        return ++_navGeneration;
    }

    public async Task NavigateAsync(string rawUrl, string? postData = null,
                                     bool replaceHistory = false)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || _canvas.IsUnloading) return;

        string requestedUrl = rawUrl.Trim();
        if (FileUrls.TryResolveAddressBarInput(requestedUrl, _currentPageUrl, out string localUrl))
            requestedUrl = localUrl;
        rawUrl = requestedUrl;

        if (_styleSelectionPageUrl != null &&
            !SamePageUrl(rawUrl, _styleSelectionPageUrl))
        {
            _selectedStyleSheetTitle = null;
            _styleSelectionPageUrl = null;
            _pageStylesDisabled = false;
        }

        if (!_settings.WelcomeDismissed && IsWelcomeUrl(_currentPageUrl) && !IsWelcomeUrl(rawUrl))
        {
            _settings.WelcomeDismissed = true;
            _settings.Save();
        }

        // Keep the address bar/history URL synchronized with the navigation
        // attempt before any error page is rendered.  Local file failures use
        // RenderErrorAsync(), which historically took _txtUrl.Text; leaving
        // the old page URL there caused the generated error page to be
        // treated as a duplicate of the current entry, so Back skipped the
        // page that was actually being left.
        _txtUrl.Text = rawUrl;
        _lastNavigatedFrame = null;

        if (rawUrl.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            !_hostOpenedLocalDocument && !BrowserRuntime.AllowPageFileAccess)
        {
            _statusLabel.Text = "Blocked by the current security mode: page-directed file access.";
            return;
        }

        if (!rawUrl.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            _hostOpenedLocalDocument = false;
            _imageCache.HostOpenedLocalPage = false;
        }

        long myGeneration = BeginNavigation();
        var ct = _loadCts!.Token;
        _canvas.ClearForNavigation();
        _midiPlayer.Stop();
        _midiUiSuppressed = false;
        UpdateMidiUi();
        _pendingCertRetryUrl = null;   // a fresh navigation invalidates any stale acceptCertRisk hook
        DebugLog.Write($"NavigateAsync ENTER gen={myGeneration} rawUrl='{rawUrl}' postData={(postData != null ? "yes" : "no")} replaceHistory={replaceHistory}");

        bool isMetaRefreshNav = _isMetaRefreshNav;
        _isMetaRefreshNav = false;
        if (!isMetaRefreshNav)
        {
            _metaRefreshChainStartUrl = null;
            _metaRefreshChainCount = 0;
        }

        try
        {
            var url = ParsedUrl.Parse(rawUrl.Trim());

            if (_pluginManager != null)
            {
                var decision = await _pluginManager.BeforeNavigateAsync(rawUrl, ct).ConfigureAwait(true);
                if (myGeneration != _navGeneration) return;
                if (decision.Action == PluginBeforeNavigateAction.Cancel)
                {
                    _statusLabel.Text = "Navigation cancelled by a plugin.";
                    return;
                }
                if (decision.Action == PluginBeforeNavigateAction.Redirect && !string.IsNullOrWhiteSpace(decision.RedirectUrl))
                {
                    if (decision.RedirectUrl.Equals(rawUrl, StringComparison.OrdinalIgnoreCase)) return;
                    if (_pluginRedirectDepth >= 3)
                    {
                        await RenderErrorAsync(ErrorPage.NetworkError(rawUrl, "Too many plugin navigation redirects."), myGeneration);
                        return;
                    }
                    _pluginRedirectDepth++;
                    try { await NavigateAsync(decision.RedirectUrl, postData, replaceHistory).ConfigureAwait(true); }
                    finally { _pluginRedirectDepth--; }
                    return;
                }
            }

            if (_pluginManager != null && !url.IsHttp && url.Scheme is not ("about" or "file" or "mailto" or "retro96" or "data" or "javascript"))
            {
                var protocolResponse = await _pluginManager.HandleProtocolAsync(url.Scheme, rawUrl, postData == null ? "GET" : "POST", ct).ConfigureAwait(true);
                if (myGeneration != _navGeneration) return;
                if (protocolResponse != null)
                {
                    await RenderPluginProtocolResponseAsync(rawUrl, protocolResponse, replaceHistory, myGeneration).ConfigureAwait(true);
                    return;
                }
            }

            switch (url.Scheme)
            {
                case "about":
                    // about:home (and bare "about:") is the same page as
                    // retro96://home; other about: URLs keep the stub below.
                    string aboutTarget = (url.Path ?? "").Trim('/');
                    if (aboutTarget.Equals("home", StringComparison.OrdinalIgnoreCase) ||
                        aboutTarget.Length == 0)
                    {
                        await RenderHtmlAsync(Retro96HomePageHtml(), rawUrl, replaceHistory, myGeneration);
                        return;
                    }
                    await RenderHtmlAsync(Retro96AboutPageHtml(), rawUrl, replaceHistory, myGeneration);
                    return;

                case "mailto":
                    {
                        // Hand the link to the OS default mail app (ShellExecute).
                        // Only if there is no handler, or the link is malformed,
                        // fall back to telling the user what the page asked for.
                        string mailTarget = url.Path ?? "";
                        _statusLabel.Text = "Mail: " + mailTarget;

                        if (TryBuildMailtoUri(mailTarget, out string mailUri))
                        {
                            try
                            {
                                System.Diagnostics.Process.Start(
                                    new System.Diagnostics.ProcessStartInfo(mailUri)
                                    { UseShellExecute = true })?.Dispose();
                                return;
                            }
                            catch (Exception mailEx)   // no default mail app registered, or launch refused
                            {
                                DebugLog.WriteException("mailto launch", mailEx);
                            }
                        }

                        MessageBox.Show(this,
                            "Retro96 couldn't open a mail program.\n\n" +
                            "The page requested:\n  " + mailTarget,
                            "Retro96 — Mail",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }

                case "ftp":
                    await RenderErrorAsync(ErrorPage.ProtocolNotSupported(
                        rawUrl, url.Scheme), myGeneration);
                    return;

                case "file":
                    {
                        // file:// links from locally-opened pages used to hit the
                        // "protocol not supported" wall; now they load from disk
                        // so a local page's relative links actually navigate.
                        string? localPath = LocalPathFromFileUrl(url);
                        if (localPath == null || !File.Exists(localPath))
                        {
                            await RenderErrorAsync(ErrorPage.LocalFileNotFound(
                                localPath ?? url.Path), myGeneration);
                            return;
                        }

                        try
                        {
                            string fileHtml = BodyDecoder.Decode(
                                await File.ReadAllBytesAsync(localPath), null);
                            await RenderHtmlAsync(fileHtml, CanonicalFileUrl(localPath),
                                replaceHistory, myGeneration);
                        }
                        catch (Exception ex)
                        {
                            await RenderErrorAsync(ErrorPage.LocalFileNotFound(localPath),
                                myGeneration);
                            if (myGeneration == _navGeneration)
                                _statusLabel.Text = ex.Message;
                        }
                        return;
                    }

                case "javascript":
                    try { _jsInterpreter?.ExecuteString(url.Path); }
                    catch (Exception ex) { _statusLabel.Text = $"Script error: {ex.Message}"; }
                    return;

                case "retro96":
                    if (url.Path.Equals("welcome", StringComparison.OrdinalIgnoreCase))
                    {
                        await RenderHtmlAsync(Retro96WelcomePageHtml(), rawUrl, replaceHistory, myGeneration);
                    }
                    else if (url.Path.Equals("home", StringComparison.OrdinalIgnoreCase) ||
                        string.IsNullOrEmpty(url.Path))
                    {
                        await RenderHtmlAsync(Retro96HomePageHtml(), rawUrl, replaceHistory, myGeneration);
                    }
                    else if (url.Path.Equals("customise", StringComparison.OrdinalIgnoreCase))
                    {
                        await RenderHtmlAsync(HomeCustomization.Load().SettingsPage(), rawUrl, replaceHistory, myGeneration);
                    }
                    else
                    {
                        HandleInternalScheme(url.Path);
                    }
                    return;
            }

            if (!url.IsHttp)
            {
                await RenderErrorAsync(ErrorPage.MalformedUrl(rawUrl), myGeneration);
                return;
            }

            _txtUrl.Text = url.ToAbsolute();
            Text = "Loading… — Retro96";
            _statusLabel.Text = "Connecting…";
            Cursor = Cursors.WaitCursor;
            _btnStop.Enabled = true;
            _isLoading = true;
            _throbberBox.Invalidate();
            _metaRefreshTimer?.Stop();
            _metaRefreshTimer?.Dispose();
            _metaRefreshTimer = null;

            _referrerUrl = BrowserRuntime.ReferrerEnabled ? _currentPageUrl : null;
            _httpClient.ReferrerOverride = BrowserRuntime.ReferrerEnabled ? _referrerUrl : null;

            try
            {
                HttpResult result = postData != null
                    ? await _httpClient.PostAsync(url, postData, _cookieStore, ct)
                    : await _httpClient.GetAsync(url, _cookieStore, ct);
                if (myGeneration != _navGeneration) return;

                if (result is HttpSuccess unauthorized && unauthorized.StatusCode == 401)
                {
                    var creds = PromptForCredentials(url.Host);
                    if (creds != null)
                    {
                        _httpClient.BasicAuthHeader =
                            "Basic " + Convert.ToBase64String(
                                Encoding.ASCII.GetBytes($"{creds.Value.User}:{creds.Value.Pass}"));
                        _httpClient.BasicAuthOrigin = $"{url.Scheme.ToLowerInvariant()}://{url.Host.ToLowerInvariant()}:{url.Port}";
                        try
                        {
                            result = await _httpClient.GetAsync(url, _cookieStore, ct);
                        }
                        finally
                        {
                            _httpClient.BasicAuthHeader = null;
                            _httpClient.BasicAuthOrigin = null;
                        }

                        if (result is HttpSuccess ok2 && ok2.StatusCode == 401)
                        {
                            await RenderErrorAsync(ErrorPage.Unauthorized(
                                url.ToAbsolute(),
                                unauthorized.Headers.TryGetValue("www-authenticate", out var realm)
                                    ? realm : null), myGeneration);
                            return;
                        }
                    }
                    else
                    {
                        await RenderErrorAsync(ErrorPage.Unauthorized(url.ToAbsolute()), myGeneration);
                        return;
                    }
                }

                switch (result)
                {
                    case HttpSuccess s:
                        _pluginManager?.RaiseLoadProgress(url.ToAbsolute(), 0.75);
                        await ProcessSuccessAsync(s, url, ct, postData, replaceHistory, isMetaRefreshNav, myGeneration);
                        break;
                    case CertError ce:
                        _pluginManager?.RaiseNavigationFailed(url.ToAbsolute(), ce.Message);
                        _pendingCertRetryUrl = url.ToAbsolute();
                        _certRetryCount++;
                        await RenderErrorAsync(ErrorPage.CertificateError(url.ToAbsolute(), ce.Message), myGeneration);
                        break;
                    case HttpError he:
                        _pluginManager?.RaiseNavigationFailed(url.ToAbsolute(), he.Message);
                        await RenderErrorAsync(he.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                            ? ErrorPage.Timeout(url.ToAbsolute())
                            : ErrorPage.NetworkError(url.ToAbsolute(), he.Message), myGeneration);
                        break;
                    case TooManyRedirects:
                        _pluginManager?.RaiseNavigationFailed(url.ToAbsolute(), "Too many redirects.");
                        await RenderErrorAsync(ErrorPage.TooManyRedirects(url.ToAbsolute()), myGeneration);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                BeginInvoke(() =>
                {
                    if (myGeneration == _navGeneration)
                        _statusLabel.Text = "Cancelled";
                });
            }
            catch (Exception ex)
            {
                _pluginManager?.RaiseNavigationFailed(url.ToAbsolute(), ex.Message);
                BeginInvoke(async () =>
                    await RenderErrorAsync(ErrorPage.NetworkError(url.ToAbsolute(), ex.Message), myGeneration));
            }
            finally
            {
                BeginInvoke(() =>
                {
                    if (myGeneration != _navGeneration) return;
                    Cursor = Cursors.Default;
                    _btnStop.Enabled = false;
                    _isLoading = false;
                    _throbberBox.Invalidate();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Stop pressed, or superseded, while a plugin was still deciding.
            if (myGeneration == _navGeneration)
                _statusLabel.Text = "Cancelled";
        }
        catch (UnsafeUrlException)
        {
            await RenderErrorAsync(ErrorPage.MalformedUrl(rawUrl), myGeneration);
        }
        catch (Exception ex)
        {
            await RenderErrorAsync(ErrorPage.NetworkError(rawUrl, ex.Message), myGeneration);
        }
    }

    private void HandleInternalScheme(string command)
    {
        switch (command.ToLowerInvariant())
        {
            case "home":
                NavigateTo("retro96://home");
                return;
            case "back":
                NavigateBack();
                return;
            case "reload":
                Reload();
                return;
        }

        if (command.ToLowerInvariant().StartsWith("home/"))
        {
            NavigateTo("retro96://home");
            return;
        }
    }

    private void PersistCookies() =>
        CookieDatabase.Save(keep: !_settings.DiscardPageStateOnClose);

    private void SaveHomeCustomization(string formBody)
    {
        try
        {
            HomeCustomization.Save(formBody);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.WriteException("Save home customisation", ex);
            _statusLabel.Text = "Couldn't save the home page settings: " + ex.Message;
            return;
        }
        NavigateTo("retro96:home");
    }

    private static bool IsInternalPage(string? value, string page)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !value.StartsWith("retro96:", StringComparison.OrdinalIgnoreCase))
            return false;
        return value["retro96:".Length..].Trim('/').Equals(page, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWelcomeUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        try
        {
            var url = ParsedUrl.Parse(value);
            return url.Scheme.Equals("retro96", StringComparison.OrdinalIgnoreCase) &&
                   url.Path.Trim('/').Equals("welcome", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ── file:// helpers (shared with ImageCache's URL scheme) ────────────

    /// <summary>Builds the string handed to the OS for a mailto: link.  The
    /// scheme is always re-attached here (never trusted from the page), and
    /// anything that could break out of the mail client's command line is
    /// refused: ShellExecute substitutes the URL into the handler's
    /// registered command template, so a raw quote or control character
    /// from a hostile page must never reach it.  Spaces become %20 so
    /// "?subject=Hi there" survives an unquoted template.</summary>
    internal static bool TryBuildMailtoUri(string? target, out string uri)
    {
        uri = "";
        string s = (target ?? "").Trim();
        if (s.Length > 2000) return false;
        foreach (char c in s)
            if (c < ' ' || c == '"' || c == '\x7F') return false;

        uri = "mailto:" + s.Replace(" ", "%20");
        return true;
    }

    /// <summary>Local path behind a file: URL, accepting both
    /// file:///C:/x and file://C:/x forms; null when unmappable.</summary>
    internal static string? LocalPathFromFileUrl(ParsedUrl url) =>
        FileUrls.LocalPathFromFileUrl(url);

    /// <summary>Canonical file:/// URL for a local path (used as base URL
    /// so every relative resolution downstream is well-formed).</summary>
    internal static string CanonicalFileUrl(string localPath) =>
        FileUrls.CanonicalFileUrl(localPath);

    // ─────────────────────────────────────────────────────────────────────
    // Response processing
    // ─────────────────────────────────────────────────────────────────────

    private async Task ProcessSuccessAsync(HttpSuccess success, ParsedUrl url,
                                          CancellationToken ct,
                                          string? postData, bool replaceHistory,
                                          bool isMetaRefreshNav, long myGeneration)
    {
        // Redirects are followed inside HttpClient. Use the final response
        // URL for the address bar, history, base URL, and relative resources.
        if (!string.IsNullOrEmpty(success.EffectiveUrl))
        {
            try { url = ParsedUrl.Parse(success.EffectiveUrl); }
            catch { }
        }

        if (success.StatusCode >= 400)
        {
            string errorHtml = success.StatusCode switch
            {
                400 => ErrorPage.BadRequest(url.ToAbsolute()),
                401 => ErrorPage.Unauthorized(url.ToAbsolute()),
                403 => ErrorPage.AccessDenied(url.ToAbsolute()),
                404 => ErrorPage.NotFound(url.ToAbsolute()),
                500 => ErrorPage.ServerError(url.ToAbsolute()),
                503 => ErrorPage.ServiceUnavailable(url.ToAbsolute()),
                _ => ErrorPage.GenericHttpError(success.StatusCode, url.ToAbsolute())
            };
            await RenderHtmlAsync(errorHtml, url.ToAbsolute(), replaceHistory, myGeneration);
            return;
        }

        if (success.Body.Length <= 8 * 1024 * 1024 && _pluginManager != null)
        {
            string? transformed = await _pluginManager.TransformContentAsync(success.ContentType, url.ToAbsolute(), success.Charset, success.Body, ct).ConfigureAwait(true);
            if (transformed != null)
            {
                success = success with { Body = Encoding.UTF8.GetBytes(transformed), ContentType = "text/html", Charset = "utf-8" };
            }
        }

        if (await TryHandleBinaryNavigationAsync(success, url, ct, myGeneration).ConfigureAwait(true))
            return;

        // ── Content-Type drives interpretation (checklist): standalone
        //    images display in a page, plain text wraps in <pre> — the
        //    era behaviours.  Everything else is parsed as HTML.
        if (success.ContentType.StartsWith("image/", StringComparison.Ordinal))
        {
            string name = Path.GetFileName(url.Path);
            string page =
                "<html><head><title>" + EscapeHtmlText(name) + "</title></head>" +
                "<body bgcolor=\"#c0c0c0\" text=\"#000000\"><p>&nbsp;</p>" +
                "<img src=\"" + EscapeHtmlText(url.ToAbsolute()) + "\"" +
                " alt=\"" + EscapeHtmlText(name) + "\"></body></html>";
            await RenderHtmlAsync(page, url.ToAbsolute(), replaceHistory, myGeneration);
            return;
        }
        if (success.ContentType == "text/plain")
        {
            string text = EscapeHtmlText(DecodeBody(success));
            await RenderHtmlAsync(
                "<html><head><title>" + EscapeHtmlText(url.ToAbsolute()) + "</title></head>" +
                "<body bgcolor=\"#c0c0c0\"><pre>" + text + "</pre></body></html>",
                url.ToAbsolute(), replaceHistory, myGeneration);
            return;
        }

        string html = DecodeBody(success);
        string metaCharset = ScanMetaCharset(html);
        if (metaCharset.Length > 0 &&
            !metaCharset.Equals(success.Charset ?? "iso-8859-1",
                StringComparison.OrdinalIgnoreCase))
        {
            html = DecodeBody(success, metaCharset);
        }

        ShowLoadStage("Parsing…");

        _pluginManager?.RaiseLoadProgress(url.ToAbsolute(), 0.8);
        success.Headers.TryGetValue("last-modified", out var lastMod);
        var (document, interpreter, state) = PrepareScripting(url, html, lastMod);
        state.Referrer = _referrerUrl ?? "";

        ShowLoadStage("Fetching stylesheets…");
        ApplyPageStyleSelection(document);
        HttpLinkHeaderParser.AddStylesheetLinks(document,
            success.Headers.TryGetValue("link", out string? linkHeader) ? linkHeader : null);
        await FetchStylesheetsAsync(document, url, ct);
        ApplyPluginPageStyle(document);

        _visitedUrls.Add(url.ToAbsolute());
        document.VisitedUrls.UnionWith(_visitedUrls);

        if (myGeneration != _navGeneration) return;

        // The canvas may have been resized while stylesheets were loading.
        // Navigation has cleared the old page at that point, so its Resize
        // handler cannot reflow anything; sample the viewport only now, just
        // before resolving media queries and building the first layout.
        Size canvasSize = GetCanvasSize();
        ResolveDocumentStyles(document, canvasSize.Width);

        ShowLoadStage("Laying out…");
        _pluginManager?.RaiseLoadProgress(url.ToAbsolute(), 0.9);

        var rootBox = LayoutEngineApi.BuildLayoutTree(
            document, canvasSize.Width, canvasSize.Height);

        RegisterBindings(document, interpreter!, state!);

        // Page install + onload + frames are ENGINE work (SetPage, script
        // dispatch, display-list recording). Post the whole batch through
        // the canvas's engine dispatcher; the batch-end publish hands the UI
        // a frame built from fully-installed state. Generation staleness is
        // checked inside the batch (the fields are volatile-ish longs; the
        // engine may read them cross-thread without a torn read in
        // practice, and a stale batch is dropped, never half-applied).
        _canvas.RunEngineWork(() =>
        {
            if (myGeneration != _navGeneration)
            {
                DebugLog.Write($"ProcessSuccessAsync gen={myGeneration} STALE (current={_navGeneration}) — UpdatePage dropped for {url.ToAbsolute()}");
                return;
            }
            try
            {
                UpdatePage(document, rootBox, url.ToAbsolute(),
                    new HistoryEntry(url.ToAbsolute(), postData));
                _ = LoadImagesThenFireOnloadAsync(document, url, interpreter, ct, myGeneration);
                if (BrowserRuntime.FramesEnabled)
                    _ = LoadFramesAsync(document, rootBox);
            }
            catch (Exception ex)
            {
                // A render failure must surface as an era-style error page,
                // not a dead canvas. Same contract as before the flip.
                DebugLog.WriteException($"UpdatePage gen={myGeneration}", ex);
                OnUiThread(() => _ = RenderErrorAsync(ErrorPage.NetworkError(url.ToAbsolute(),
                    $"Layout error: {ex.Message}"), myGeneration));
            }
        });

        // The HTTP "Refresh:" response header (Netscape/IE extension, later
        // standardized as RFC 7231's Refresh) behaves exactly like
        // <meta http-equiv=refresh>: "5; url=next.html". The meta tag wins
        // when both are present.
        if (string.IsNullOrEmpty(document.MetaRefresh) &&
            success.Headers.TryGetValue("refresh", out var httpRefresh) &&
            !string.IsNullOrWhiteSpace(httpRefresh))
        {
            document.MetaRefresh = httpRefresh;
        }

        if (BrowserRuntime.MetaRefreshEnabled && !string.IsNullOrEmpty(document.MetaRefresh))
        {
            var (delay, refreshUrl) = ParseMetaRefresh(document.MetaRefresh, url);
            if (refreshUrl != null)
            {
                BeginInvoke(() =>
                {
                    if (myGeneration != _navGeneration)
                        return;

                    if (_metaRefreshChainStartUrl == null || !isMetaRefreshNav)
                    {
                        _metaRefreshChainStartUrl = url.ToAbsolute();
                        _metaRefreshChainCount = 0;
                    }

                    _metaRefreshChainCount++;

                    if (_metaRefreshChainCount > MaxMetaRefreshChain)
                    {
                        _statusLabel.Text =
                            $"Stopped an automatic refresh loop after {MaxMetaRefreshChain} redirects.";
                        _metaRefreshChainStartUrl = null;
                        _metaRefreshChainCount = 0;
                        return;
                    }

                    _metaRefreshTimer = new System.Windows.Forms.Timer { Interval = Math.Max(100, delay) };
                    _metaRefreshTimer.Tick += (s, e) =>
                    {
                        _metaRefreshTimer?.Stop();
                        _isMetaRefreshNav = true;
                        NavigateTo(refreshUrl);
                    };
                    _metaRefreshTimer.Start();
                });
            }
        }
    }

    // Runs after the first paint. onload still waits for images, as pages expect.
    private async Task LoadImagesThenFireOnloadAsync(DomDocument document, ParsedUrl url,
        JsInterpreter interpreter, CancellationToken ct, long myGeneration)
    {
        try
        {
            // The canvas batches repaints as images arrive; one more at the end.
            await PrefetchImagesAsync(document, url, ct,
                reflowWhenLoaded: false, myGeneration, repaintWhenLoaded: false);
            if (myGeneration != _navGeneration) return;
            _canvas.RequestRerender();

            bool mayHaveResized = BrowserRuntime.ImagesEnabled &&
                document.ElementDescendants().Any(e => e.IsImage() &&
                    !(e.HasAttr("width") && e.HasAttr("height")));
            ApplyLoadedImageDimensions(document, url);
            if (mayHaveResized)
                _canvas.ReflowDocument();

            DispatchImageLoadEvents(document, url, interpreter);
            var win = interpreter.WindowObject;
            if (win != null)
                interpreter.FireWindowEvent(win, "onload");

            // VBScript window_onload fires at the same parse-complete moment
            // as the JS window.onload slot (IE5 dispatched both).
            if (BrowserRuntime.VbScriptEnabled)
                _canvas.FireVbsWindowOnload(document);
            var body = document.ElementDescendants()
                .FirstOrDefault(e => e.TagName == "body");
            if (body != null && BrowserRuntime.JavaScriptEnabled)
            {
                DebugLog.Write($"BODY ONLOAD: found attrs={body.Attrs.Count} " +
                               $"handlers=[{string.Join(",", body.EventHandlers.Keys)}]");
                // Body attributes can pass through HTML recovery paths
                // that preserve Attrs but not the event-handler map.
                // Restore the canonical inline handler before dispatch.
                var bodyOnload = body.GetAttr("onload");
                DebugLog.Write($"BODY ONLOAD: source='{bodyOnload ?? "<null>"}'");
                if (!string.IsNullOrEmpty(bodyOnload))
                    body.EventHandlers["onload"] = bodyOnload;
                try
                {
                    interpreter.FireEvent(body, "onload");
                }
                catch (Exception ex)
                {
                    DebugLog.WriteException("BODY ONLOAD FireEvent", ex);
                }

                // Canonical body onload dispatch is the single execution path.
            }
            else
                DebugLog.Write("BODY ONLOAD: body element not found");
            if (BrowserRuntime.JavaScriptEnabled)
            {
                foreach (var elem in document.ElementDescendants()
                             .Where(e => !ReferenceEquals(e, body) &&
                                        e.EventHandlers.ContainsKey("onload")))
                    interpreter.FireEvent(elem, "onload");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DebugLog.WriteException($"Post-paint load gen={myGeneration}", ex);
        }
    }

    private static string DecodeBody(HttpSuccess success, string? overrideCharset = null) =>
        BodyDecoder.Decode(success.Body, success.Charset, overrideCharset);

    private static string ScanMetaCharset(string html) =>
        BodyDecoder.ScanMetaCharset(html) ?? "";

    private static (int DelayMs, string? Url) ParseMetaRefresh(string content, ParsedUrl baseUrl)
    {
        int semi = content.IndexOf(';');
        if (semi < 0)
        {
            return (int.TryParse(content.Trim(), out var d) && d > 0 && d < 600
                ? d * 1000 : -1, null);
        }

        string delayStr = content[..semi].Trim();
        string urlPart = content[(semi + 1)..].Trim();
        if (urlPart.StartsWith("url", StringComparison.OrdinalIgnoreCase))
        {
            int eq = urlPart.IndexOf('=');
            if (eq > 0) urlPart = urlPart[(eq + 1)..].Trim().Trim('"', '\'');
        }

        if (!int.TryParse(delayStr, out int delay) || delay < 0 || delay > 600)
            return (-1, null);

        try
        {
            return (delay * 1000, baseUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                ? FileUrls.Resolve(baseUrl, urlPart)
                : baseUrl.Resolve(urlPart).ToAbsolute());
        }
        catch
        {
            return (-1, null);
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Scripting context
    // ─────────────────────────────────────────────────────────────────────

    private (DomDocument doc, JsInterpreter interp, DocumentBindingsState state)
        PrepareScripting(ParsedUrl url, string html, string? responseLastModified = null)
    {
        // Only top-level documents come through here, so frame loads keep the page's logs.
        // Must run before the new page fetches anything, or CancelAll kills those fetches.
        _resourceLoader?.CancelAll();
        PageInspector.ResetConsole();

        _globalScope = new JsScope();
        JsRuntime.PopulateGlobalScope(_globalScope);

        // The certificate-error page's only button is a form whose
        // onsubmit calls window.acceptCertRisk() — with nothing bound
        // there, "Accept Risk and Continue" popped the confirm dialog and
        // then did nothing at all.
        if (_pendingCertRetryUrl != null)
        {
            string retryUrl = _pendingCertRetryUrl;
            int attempt = _certRetryCount;
            DomBindings.RegisterCertRiskHook(_globalScope, () =>
            {
                _pendingCertRetryUrl = null;
                if (attempt < 3)
                    BeginInvoke(() => NavigateTo(retryUrl));
            });
        }

        _jsInterpreter = new JsInterpreter(
            _globalScope,
            null,
            navUrl => BeginInvoke(() =>
            {
                if (ScriptMayNavigate(navUrl, _canvas.PageDocument?.BaseUrl?.ToAbsolute()))
                    NavigateTo(navUrl);
                else
                    ReportFileBlocked();
            }),
            msg => BeginInvoke(() => _statusLabel.Text = msg),
            BrowserRuntime.JavaScriptMaxExecutionMilliseconds,
            BrowserRuntime.JavaScriptMemoryLimitBytes,
            BrowserRuntime.JavaScriptMaxCallDepth);

        DomBindings.RegisterEarlyGlobals(_globalScope, _canvas, _jsInterpreter);

        _jsInterpreter.ConsoleMessage += entry =>
            PageInspector.PublishConsole(entry.Level, entry.Message, entry.Timestamp);

        _jsState = new DocumentBindingsState
        {
            Interpreter = _jsInterpreter,
            Canvas = _canvas,
            LastModified = DocumentBindingsState.ResolveLastModified(url, responseLastModified),
            Referrer = "",
            EmbeddedScriptInfoResolver = _canvas.EmbeddedScriptInfoResolver,
            EmbeddedScriptCall = _canvas.EmbeddedScriptCall,
            // Same-origin frames reach each other's DOM: resolve a frame
            // element to the document loaded inside it (the wrapper's
            // origin check decides whether to expose it).
            FrameContentResolver = ResolveFrameContent
        };
        _jsInterpreter.ElementWrapperHook =
            e => DomBindings.WrapElement(e, _jsState);

        // Runtime builtins (setTimeout/setInterval/eval/call/apply) used to
        // be installed only AFTER the parse (RegisterBindings), so a script
        // that scheduled anything while the page streamed in got
        // "'setTimeout' is not a function". Idempotent — re-registering
        // later merely overwrites the same slots.
        _jsInterpreter.RegisterRuntimeBuiltins();

        PrefetchExternalScripts(html, url);

        var document = HtmlParser.Parse(html, url, _cookieStore,
            BrowserRuntime.ScriptingEnabled
                ? (doc, src, isVbScript) => RunInlineScript(doc, src, isVbScript, _jsInterpreter!, _jsState!)
                : null,
            BrowserRuntime.ScriptingEnabled && BrowserRuntime.ExternalScriptsEnabled
                ? LoadExternalScript : null);

        return (document, _jsInterpreter, _jsState);
    }

    // Only starts downloads; the parser still executes scripts in source order.
    private void PrefetchExternalScripts(string html, ParsedUrl pageUrl)
    {
        _prefetchedScripts.Clear();
        if (_resourceLoader == null || !BrowserRuntime.ScriptingEnabled ||
            !BrowserRuntime.JavaScriptEnabled || !BrowserRuntime.ExternalScriptsEnabled)
            return;

        var baseUrl = pageUrl;
        foreach (var tag in HtmlTokenizer.Tokenize(html, scriptingEnabled: true).OfType<StartTag>())
        {
            try
            {
                if (tag.Name == "base" && tag.Attrs.TryGetValue("href", out var baseHref))
                    baseUrl = pageUrl.Resolve(baseHref);
                if (tag.Name != "script" || !tag.Attrs.TryGetValue("src", out var src) ||
                    string.IsNullOrWhiteSpace(src))
                    continue;

                // Deliberately narrower than the parser's rules: skipping a
                // script costs nothing, fetching one it won't run does.
                string language = tag.Attrs.GetValueOrDefault("language", "").Trim().ToLowerInvariant();
                string type = tag.Attrs.GetValueOrDefault("type", "").Trim().ToLowerInvariant();
                if (language is not ("" or "javascript") || type is not ("" or "text/javascript"))
                    continue;

                var target = baseUrl.Resolve(src.Trim());
                string key = target.ToAbsolute();
                if (!target.IsHttp || _prefetchedScripts.ContainsKey(key)) continue;

                var requestBase = baseUrl;
                _prefetchedScripts[key] = Task.Run(() => _resourceLoader.FetchAsync(
                    key, requestBase, _cookieStore));
            }
            catch (Exception ex)
            {
                DebugLog.WriteException("Prefetch script", ex);
            }
        }
    }

    private string? LoadExternalScript(DomDocument document, string sourceUrl)
    {
        if (_resourceLoader == null || document.BaseUrl == null) return null;
        try
        {
            // The HTML parser is intentionally synchronous because classic
            // script execution blocks tokenization at its source position.
            // Await the asynchronous, deduplicated resource loader from a
            // worker so a WinForms synchronization context cannot deadlock.
            // The resource loader is HTTP-only, so local pages read from disk.
            // Gated on where the page came from: a web page must not reach
            // local files through <base href="file:">.
            if (string.Equals(document.DocumentUrl?.Scheme, "file", StringComparison.OrdinalIgnoreCase))
            {
                var target = ParsedUrl.Parse(FileUrls.Resolve(document.BaseUrl, sourceUrl));
                if (target.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
                {
                    string? path = FileUrls.LocalPathFromFileUrl(target);
                    return path != null && File.Exists(path)
                        ? BodyDecoder.Decode(File.ReadAllBytes(path), null)
                        : null;
                }
            }

            string key = document.BaseUrl.Resolve(sourceUrl).ToAbsolute();
            if (!_prefetchedScripts.Remove(key, out var task))
                task = Task.Run(() => _resourceLoader.FetchAsync(
                    sourceUrl, document.BaseUrl, _cookieStore));
            var result = task.GetAwaiter().GetResult();
            return result is HttpSuccess ok ? DecodeBody(ok) : null;
        }
        catch { return null; }
    }

    /// <summary>Frame element -> loaded child document, for the same-origin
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

    private string RunInlineScript(DomDocument document, string scriptSource, bool isVbScript,
                                  JsInterpreter interpreter,
                                  DocumentBindingsState state)
    {
        state.Document = document;
        if (isVbScript)
            return BrowserRuntime.VbScriptEnabled
                ? _canvas.RunVbsScript(document, scriptSource, interpreter)
                : "";
        if (!BrowserRuntime.JavaScriptEnabled) return "";

        // Full DOM-0 bindings at PARSE time. The old minimal document
        // (write/writeln/title/URL only, no navigator!) meant the very
        // first line of the era's standard sniffing preamble —
        //     var ua = navigator.userAgent;
        // — threw "'navigator' is not defined", the script aborted, the
        // document.write() output never streamed, and pages like the
        // 1996 Browser Detector sat forever on "Detecting...".
        // Rebuilding the bindings before EVERY script also refreshes the
        // live collections (forms/images/links) to include everything
        // parsed so far — period-accurate: a script at the bottom of the
        // body sees the form above it. document.write still routes to
        // the shared state buffer the parser splices.
        DomBindings.RegisterAll(_globalScope!, document, _history, _canvas, state);
        interpreter.RegisterRuntimeBuiltins();

        try
        {
            interpreter.ExecuteString(scriptSource);
        }
        catch (Exception ex)
        {
            PageInspector.PublishConsole("error", $"Script error: {ex.Message}", DateTime.Now);
            BeginInvoke(() => _statusLabel.Text = $"Script error: {ex.Message}");
        }

        string written = state.WriteBuffer.ToString();
        state.WriteBuffer.Clear();
        return written;
    }

    private void RegisterBindings(DomDocument document, JsInterpreter interpreter,
                                  DocumentBindingsState state)
    {
        state.Document = document;
        DomBindings.RegisterAll(_globalScope!, document, _history, _canvas, state);
        interpreter.RegisterRuntimeBuiltins();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Stylesheets & images
    // ─────────────────────────────────────────────────────────────────────

    private async Task FetchStylesheetsAsync(DomDocument document, ParsedUrl baseUrl,
                                             CancellationToken ct)
    {
        ApplyPageStyleSelection(document);
        if (document.AuthorStylesDisabled || !BrowserRuntime.StylesheetsEnabled)
            return;

        bool selectionApplies = SamePageUrl(_currentPageUrl, _styleSelectionPageUrl);
        ParsedUrl importBase = document.BaseUrl ?? baseUrl;
        foreach (var styleElem in document.ElementDescendants()
                     .Where(e => e.TagName == "style"))
        {
            foreach (var text in styleElem.Children.OfType<DomText>())
            {
                if (string.IsNullOrWhiteSpace(text.Data)) continue;
                text.Data = await ExpandCssImportsAsync(text.Data, importBase, ct, 0,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
        }

        string? selectedTitle = selectionApplies
            ? _selectedStyleSheetTitle
            : null;
        var links = StylesheetLinkSelection.SelectForDocument(document, selectedTitle);

        // Fetch together, insert in document order so the cascade is unchanged.
        var pending = links
            .Select(link => (Link: link,
                Css: LoadStylesheetTextAsync(link.GetAttr("href")!, baseUrl, importBase, ct)))
            .ToList();
        foreach (var (link, css) in pending)
        {
            if (await css is { } cssText)
                StylesheetLinkSelection.InsertLoadedStylesheet(document, link, cssText);
        }
    }

    private async Task<string?> LoadStylesheetTextAsync(string href, ParsedUrl baseUrl,
        ParsedUrl importBase, CancellationToken ct)
    {
        try
        {
            if (IsDataUrl(href))
                return await ExpandCssImportsAsync(DecodeDataCss(href), importBase, ct, 0,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            // Local pages (file:// base) read their stylesheets from
            // disk — the HTTP fetcher knows nothing about files.
            if (baseUrl.Scheme == "file")
            {
                string abs = ImageCache.ResolveUrl(href, importBase.ToAbsolute());
                var localParsed = ParsedUrl.Parse(abs);
                var localPath = LocalPathFromFileUrl(localParsed);
                if (localPath == null || !File.Exists(localPath)) return null;
                string localText = await File.ReadAllTextAsync(localPath);
                return await ExpandCssImportsAsync(localText, localParsed, ct, 0,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }

            var res = await _resourceLoader!.FetchAsync(href, importBase, _cookieStore);
            if (res is not HttpSuccess css) return null;
            ParsedUrl stylesheetUrl = string.IsNullOrWhiteSpace(css.EffectiveUrl)
                ? importBase.Resolve(href)
                : ParsedUrl.Parse(css.EffectiveUrl);
            return await ExpandCssImportsAsync(DecodeBody(css), stylesheetUrl, ct, 0,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            DebugLog.WriteException($"Fetch stylesheet '{href}'", ex);
            return null;
        }
    }

    private void ApplyPageStyleSelection(DomDocument document) =>
        document.AuthorStylesDisabled =
            SamePageUrl(_currentPageUrl, _styleSelectionPageUrl) && _pageStylesDisabled;

    private async Task<string> ExpandCssImportsAsync(string cssText, ParsedUrl baseUrl,
        CancellationToken ct, int depth, HashSet<string> visited)
    {
        var prefix = new StringBuilder();
        if (depth < 8 && !string.IsNullOrWhiteSpace(cssText))
        {
            var (_, imports) = CssParser.Parse(cssText);
            var siblings = new List<(CssImportRule Import, Task<(string Text, ParsedUrl Url)?> Fetch)>();
            foreach (var import in imports.Take(32))
            {
                try
                {
                    string abs = IsDataUrl(import.Url) ? import.Url
                        : baseUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                        ? FileUrls.Resolve(baseUrl, import.Url)
                        : baseUrl.Resolve(import.Url).ToAbsolute();
                    if (visited.Add(abs))
                        siblings.Add((import, FetchCssImportAsync(abs, baseUrl, ct)));
                }
                catch (Exception ex)
                {
                    DebugLog.WriteException($"Resolve CSS import '{import.Url}'", ex);
                }
            }

            foreach (var (import, fetch) in siblings)
            {
                try
                {
                    if (await fetch is not { } imported) continue;
                    string expanded = await ExpandCssImportsAsync(imported.Text, imported.Url,
                        ct, depth + 1, visited);
                    if (import.Media is { Count: > 0 })
                        prefix.Append("@media ").Append(string.Join(", ", import.Media))
                            .AppendLine(" {").AppendLine(expanded).AppendLine("}");
                    else
                        prefix.AppendLine(expanded);
                }
                catch (Exception ex)
                {
                    DebugLog.WriteException($"Expand CSS import '{import.Url}'", ex);
                }
            }
        }

        prefix.Append(cssText);
        return CssParser.RewriteUrls(prefix.ToString(), rawUrl =>
            baseUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                ? FileUrls.Resolve(baseUrl, rawUrl)
                : baseUrl.Resolve(rawUrl).ToAbsolute());
    }

    private static bool IsDataUrl(string url) =>
        url.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    // Throws on malformed input; both callers already log and skip the sheet.
    private static string DecodeDataCss(string url)
    {
        int comma = url.IndexOf(',');
        if (comma < 0) throw new InvalidDataException("Malformed data URL.");
        string data = Uri.UnescapeDataString(url[(comma + 1)..]);
        return url[..comma].TrimEnd().EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(data))
            : data;
    }

    private async Task<(string Text, ParsedUrl Url)?> FetchCssImportAsync(
        string abs, ParsedUrl baseUrl, CancellationToken ct)
    {
        if (IsDataUrl(abs)) return (DecodeDataCss(abs), baseUrl);

        var parsed = ParsedUrl.Parse(abs);
        if (parsed.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            string? path = LocalPathFromFileUrl(parsed);
            if (path == null || !File.Exists(path)) return null;
            return (await File.ReadAllTextAsync(path, ct), parsed);
        }
        if (!parsed.IsHttp) return null;

        var result = await _resourceLoader!.FetchAsync(abs, baseUrl, _cookieStore);
        if (result is not HttpSuccess imported) return null;
        if (!string.IsNullOrWhiteSpace(imported.EffectiveUrl))
            parsed = ParsedUrl.Parse(imported.EffectiveUrl);
        return (DecodeBody(imported), parsed);
    }

    private async Task PrefetchImagesAsync(DomDocument doc, ParsedUrl baseUrl,
                                           CancellationToken ct, bool reflowWhenLoaded,
                                           long myGeneration, JsInterpreter? js = null,
                                           bool repaintWhenLoaded = true)
    {
        if (!BrowserRuntime.ImagesEnabled) return;
        _imageCache.HostOpenedLocalPage = _hostOpenedLocalDocument;
        var urls = new List<string>();

        foreach (var elem in doc.ElementDescendants())
        {
            string? raw = elem.TagName switch
            {
                "img" => elem.GetAttr("src") ?? elem.GetAttr("lowsrc"),
                "input" when elem.IsImage() => elem.GetAttr("src"),
                "body" => elem.GetAttr("background"),
                _ => null
            };
            if (!string.IsNullOrEmpty(raw))
            {
                try
                {
                    urls.Add(ImageCache.ResolveUrl(raw, baseUrl.ToAbsolute()));
                }
                catch { }
            }

            var bgCss = elem.Style?.BackgroundImage;
            if (!string.IsNullOrEmpty(bgCss) && bgCss != "none")
            {
                var bgUrl = Renderer.ParseCssUrl(bgCss);
                if (!string.IsNullOrEmpty(bgUrl))
                {
                    try { urls.Add(baseUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                            ? FileUrls.Resolve(baseUrl, bgUrl)
                            : baseUrl.Resolve(bgUrl).ToAbsolute()); } catch { }
                }
            }
        }

        var distinct = urls.Distinct().ToList();

        // Keep the prefetch queue bounded to the loader's concurrency. Starting
        // every image at once leaves large pages with a large backlog of
        // semaphore waiters; workers instead keep draining the full URL list.
        await Parallel.ForEachAsync(
            distinct,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(
                    BrowserRuntime.MaxConcurrentResourceFetches, 1, 32),
                CancellationToken = ct
            },
            async (absoluteUrl, token) =>
                await FetchOneImageAsync(absoluteUrl, token, myGeneration, repaintWhenLoaded));

        if (reflowWhenLoaded && distinct.Count > 0)
        {
            ApplyLoadedImageDimensions(doc, baseUrl);
            Size canvasSize = GetCanvasSize();
            var newRoot = LayoutEngineApi.BuildLayoutTree(doc, canvasSize.Width, canvasSize.Height);

            BeginInvoke(() =>
            {
                if (myGeneration != _navGeneration) return;
                _canvas.ApplyRelayout(doc, newRoot);
            });
        }
    }

    private void ApplyLoadedImageDimensions(DomDocument doc, ParsedUrl baseUrl)
    {
        foreach (var elem in doc.ElementDescendants().Where(e => e.IsImage()))
        {
            string? src = elem.GetAttr("src");
            if (string.IsNullOrEmpty(src) || elem.HasAttr("width") || elem.HasAttr("height"))
                continue;

            string abs;
            try { abs = ImageCache.ResolveUrl(src, baseUrl.ToAbsolute()); }
            catch { continue; }

            // A 16x16 stamp would outlive the retry that recovers the image.
            if (!_imageCache.IsLoaded(abs) || _imageCache.IsTransientFailure(abs))
                continue;

            if (!_imageCache.IsBroken(abs))
            {
                var frame = _imageCache.GetCurrentFrame(abs);
                if (frame != null)
                {
                    elem.SetAttr("width", frame.Width.ToString());
                    elem.SetAttr("height", frame.Height.ToString());
                }
            }
            else
            {
                // Collapse failed-image placeholders before the first layout;
                // otherwise a missing bullet image can expand every table row.
                elem.SetAttr("width", "16");
                elem.SetAttr("height", "16");
            }
        }
    }

    private void DispatchImageLoadEvents(DomDocument doc, ParsedUrl baseUrl, JsInterpreter? js)
    {
        if (js == null) return;
        foreach (var elem in doc.ElementDescendants().Where(e => e.TagName == "img"))
        {
            string? raw = elem.GetAttr("src") ?? elem.GetAttr("lowsrc");
            if (string.IsNullOrEmpty(raw)) continue;
            try
            {
                string abs = ImageCache.ResolveUrl(raw, baseUrl.ToAbsolute());
                if (_imageCache.TryGetCached(abs, out var image) && image.Frames.Count > 0)
                    js.FireEvent(elem, "onload");
                else
                    js.FireEvent(elem, "onerror");
            }
            catch
            {
                js.FireEvent(elem, "onerror");
            }
        }
    }

    private async Task FetchOneImageAsync(string absoluteUrl, CancellationToken ct,
                                          long myGeneration, bool repaintWhenLoaded = true)
    {
        if (!BrowserRuntime.ImagesEnabled) return;
        try
        {
            await _imageCache.GetAsync(absoluteUrl, _resourceLoader!, ct);
            if (repaintWhenLoaded)
                BeginInvoke(() =>
                {
                    if (myGeneration != _navGeneration) return;
                    _canvas.RequestRerender();
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DebugLog.WriteException($"FetchOneImageAsync '{absoluteUrl}'", ex);
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Frames
    // ─────────────────────────────────────────────────────────────────────

    private async Task LoadFramesAsync(DomDocument document, LayoutBox rootBox)
    {
        long gen = _navGeneration;
        await LoadFrameLevelAsync(document, rootBox, parentView: null, gen);
    }

    /// <summary>
    /// Loads every frame/iframe of one document level.  Recurses into each
    /// loaded frame's own document, so nested frames (an iframe inside a
    /// frame's page) load too — they used to show only the sunken
    /// placeholder forever because only the TOP document's frames were
    /// ever walked.
    /// </summary>
    private static BrowserCanvas.FrameScrollMode ParseFrameScrollMode(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "yes" => BrowserCanvas.FrameScrollMode.Yes,
            "no" => BrowserCanvas.FrameScrollMode.No,
            _ => BrowserCanvas.FrameScrollMode.Auto
        };

    /// <summary>FRAMEBORDER on the frame, else inherited from an enclosing
    /// frameset. Both "0" and "no" turn it off.</summary>
    private static bool HasFrameBorder(DomElement frameElem)
    {
        for (DomElement? e = frameElem; e != null; e = e.Parent as DomElement)
        {
            if (e != frameElem && e.TagName != "frameset") break;
            string? value = e.GetAttr("frameborder")?.Trim();
            if (!string.IsNullOrEmpty(value))
                return value != "0" && !value.Equals("no", StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private static bool IsLocalDocument(DomDocument? document) =>
        document?.DocumentUrl?.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>A script can reach across frames, so its caller is unknown:
    /// it may open file: URLs only when no page on screen is non-local.</summary>
    private bool ScriptMayNavigate(string url, string? baseUrl)
    {
        string abs = url.Trim();
        try { abs = ImageCache.ResolveUrl(abs, baseUrl); }
        catch { /* judge the URL as written */ }
        if (!abs.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
            BrowserRuntime.AllowPageFileAccess)
            return true;
        return IsLocalDocument(_canvas.PageDocument) && _canvas.ListFrames().All(f =>
            IsLocalDocument(f.View.Document) ||
            f.View.Document.DocumentUrl?.Scheme.Equals("about", StringComparison.OrdinalIgnoreCase) == true);
    }

    private void ReportFileBlocked() =>
        _statusLabel.Text = "Blocked by the current security mode: page-directed file access.";

    private FrameContent ApplyFramePresentation(DomElement frameElem, FrameContent content,
                                                int frameW, int frameH)
    {
        var body = content.Document.ElementDescendants().FirstOrDefault(e => e.TagName == "body");
        if (body != null)
        {
            int mw = frameElem.GetAttrInt("marginwidth", -1);
            int mh = frameElem.GetAttrInt("marginheight", -1);
            if (mw >= 0) body.SetAttr("marginwidth", mw.ToString());
            if (mh >= 0) body.SetAttr("marginheight", mh.ToString());
        }

        ResolveDocumentStyles(content.Document, Math.Max(1, frameW));
        var root = LayoutEngineApi.BuildLayoutTree(content.Document,
            Math.Max(1, frameW), Math.Max(1, frameH));
        return new FrameContent(content.Document, root, content.AbsoluteUrl);
    }

    private async Task LoadFrameLevelAsync(DomDocument document, LayoutBox rootBox,
                                           BrowserCanvas.FrameView? parentView, long gen)
    {
        var frameBoxes = rootBox.Descendants()
            .Where(b => b.BoxType == BoxType.Frame && b.Element != null)
            .ToList();
        if (frameBoxes.Count == 0) return;

        string baseUrl = document.BaseUrl?.ToAbsolute() ?? "";

        // Fetched side by side: one slow frame must not hold back the others.
        await Task.WhenAll(frameBoxes.Select(LoadOneAsync));

        async Task LoadOneAsync(LayoutBox frameBox)
        {
            var frameElem = frameBox.Element!;
            string? src = frameElem.GetAttr("src");
            if (string.IsNullOrEmpty(src)) return;

            var blankDoc = HtmlParser.Parse("<html><body></body></html>",
                ParsedUrl.Parse("about:blank"), _cookieStore);
            var view = new BrowserCanvas.FrameView
            {
                Document = blankDoc,
                RootBox = LayoutEngineApi.BuildLayoutTree(
                    blankDoc, (int)frameBox.Width, (int)frameBox.Height),
                Name = frameElem.GetAttr("name") ?? "",
                Url = "",
                ScrollMode = ParseFrameScrollMode(frameElem.GetAttrOrDefault("scrolling", "auto")),
                ScrollingEnabled = !frameElem.GetAttrOrDefault("scrolling", "auto")
                    .Equals("no", StringComparison.OrdinalIgnoreCase),
                FrameBorder = HasFrameBorder(frameElem),
                NoResize = frameElem.HasAttr("noresize"),
                MarginWidth = frameElem.GetAttrInt("marginwidth", -1),
                MarginHeight = frameElem.GetAttrInt("marginheight", -1)
            };

            // Per-frame scripting context, created BEFORE the load so
            // parse-time scripts (the document.write streaming pattern)
            // execute exactly like they do for the top-level document —
            // frames used to be parsed with NO scripting at all.
            ConfigureFrameWindowHierarchy(view, parentView);
            var (frameInterpreter, frameState) = CreateFrameContext(view);
            long seq = view.LoadSequence;

            try
            {
                // Show the sunken frame immediately — the chat-style pages
                // (IRC #theoldnet: <iframe src="https://webchat.oftc.net/…">)
                // used to paint NOTHING here: the frame only appeared after
                // the fetch returned, and a modern TLS endpoint that hangs
                // left the centred chat area blank forever ("that centre
                // thing doesn't load at all").  A frame nested inside
                // another frame's document registers against its PARENT
                // frame (its box coordinates are frame-local).
                if (parentView == null)
                    _canvas.SetFrame(frameBox, view);
                else
                    _canvas.AddChildFrame(parentView, frameBox, view);

                // A hard deadline on the whole frame fetch — the socket
                // timeouts only cover connect/read, not a stalled TLS
                // handshake against a modern CDN.
                using var frameCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var content = await FrameLoader.LoadAsync(
                    baseUrl, src,
                    (int)frameBox.Width, (int)frameBox.Height,
                    _httpClient, _cookieStore, frameCts.Token,
                    BrowserRuntime.ScriptingEnabled
                        ? (fdoc, scriptSrc, isVbScript) => RunFrameScript(fdoc, scriptSrc, isVbScript, frameInterpreter, frameState)
                        : null,
                    BrowserRuntime.ScriptingEnabled && BrowserRuntime.ExternalScriptsEnabled
                        ? LoadExternalScript : null,
                    FetchStylesheetsAsync,
                    parentIsLocal: IsLocalDocument(document));
                if (gen != _navGeneration || seq != view.LoadSequence) return;

                if (content != null)
                {
                    content = ApplyFramePresentation(frameElem, content,
                        (int)frameBox.Width, (int)frameBox.Height);
                    ApplyFrameContent(view, content, frameInterpreter, frameState);
                    if (parentView == null)
                        SetFrameOnLiveBox(frameElem, frameBox, view);
                    else
                        _canvas.RefreshChildFrame(parentView, frameBox, view);

                    // Fetch the frame's images, then reflow the frame layout
                    // at real image sizes — frame images used to stay at the
                    // 32×32 placeholder size forever because only the MAIN
                    // page reflowed after its prefetch.
                    _ = LoadFrameImagesThenReflowAsync(view, content, gen,
                        parentView, frameElem, frameBox);

                    // Frames nested inside THIS frame's document.
                    await LoadFrameLevelAsync(content.Document, content.RootBox,
                        view, gen);
                }
                else
                {
                    // about:blank — the blank view is already correct.
                    if (parentView == null)
                        SetFrameOnLiveBox(frameElem, frameBox, view);
                }
            }
            catch
            {
                // FrameLoader never throws, but a failure between SetFrame
                // calls must not kill the remaining frames of the page.
                if (gen != _navGeneration) return;
                if (parentView == null)
                    SetFrameOnLiveBox(frameElem, frameBox, view);
            }
        }
    }

    /// <summary>
    /// Creates the per-frame JS context (scope, interpreter, DOM state).
    /// JS navigation inside a frame targets the frame itself, through the
    /// existing frame-navigation path.
    /// </summary>
    private (JsInterpreter interpreter, DocumentBindingsState state)
        CreateFrameContext(BrowserCanvas.FrameView view)
    {
        var frameScope = new JsScope();
        JsRuntime.PopulateGlobalScope(frameScope);

        Action<string> navigateFrame = navUrl => BeginInvoke(() =>
        {
            _lastNavigatedFrame = view;
            _ = LoadFrameAsync(view, navUrl, fromScript: true);
        });

        var interpreter = new JsInterpreter(
            frameScope,
            null,
            navigateFrame,
            msg => BeginInvoke(() => _statusLabel.Text = msg),
            BrowserRuntime.JavaScriptMaxExecutionMilliseconds,
            BrowserRuntime.JavaScriptMemoryLimitBytes,
            BrowserRuntime.JavaScriptMaxCallDepth);

        DomBindings.RegisterEarlyGlobals(frameScope, _canvas, interpreter);

        interpreter.ConsoleMessage += entry =>
            PageInspector.PublishConsole(entry.Level, entry.Message, entry.Timestamp);

        var state = new DocumentBindingsState
        {
            Interpreter = interpreter,
            Canvas = _canvas,
            TopWindowObject = view.TopWindowObject,
            ParentWindowObject = view.ParentWindowObject,
            // Top-level page unless the frame sits inside another frame.
            ParentRealm = () =>
                _canvas.TryFindFrameHost(view, out var host, out _) && host != null
                    ? (host.Document, host.Interpreter)
                    : (_canvas.PageDocument, _jsInterpreter),
            TopRealm = () => (_canvas.PageDocument, _jsInterpreter),
            LastModified = DocumentBindingsState.ResolveLastModified(view.Document?.BaseUrl),
            Referrer = "",
            EmbeddedScriptInfoResolver = _canvas.EmbeddedScriptInfoResolver,
            EmbeddedScriptCall = _canvas.EmbeddedScriptCall
        };
        interpreter.Frame = new FrameNavigation(
            navigateFrame,
            delta => BeginInvoke(() => GoFromFrame(view, delta)),
            () => view.History.Count,
            () => view.Url,
            // Null when the parent is the top-level page.
            () => _canvas.TryFindFrameHost(view, out var host, out _)
                ? host?.Interpreter?.Frame : null,
            () => view.Document);
        interpreter.ElementWrapperHook = e => DomBindings.WrapElement(e, state);
        interpreter.RegisterRuntimeBuiltins();

        return (interpreter, state);
    }

    private void ConfigureFrameWindowHierarchy(
        BrowserCanvas.FrameView view, BrowserCanvas.FrameView? parentView)
    {
        var topWindow = _jsInterpreter?.WindowObject ??
            parentView?.TopWindowObject ??
            parentView?.Interpreter?.WindowObject;
        view.TopWindowObject = topWindow;
        view.ParentWindowObject = parentView?.Interpreter?.WindowObject ?? topWindow;
    }

    /// <summary>
    /// Parse-time script executor for frame documents — the frame twin of
    /// RunInlineScript: full DOM-0 bindings refreshed before EVERY script
    /// (period-accurate: a script at the bottom of the frame sees the form
    /// above it), document.write routed to the shared state buffer the
    /// parser splices.
    /// </summary>
    private string RunFrameScript(DomDocument document, string scriptSource, bool isVbScript,
                                  JsInterpreter interpreter,
                                  DocumentBindingsState state)
    {
        state.Document = document;
        if (isVbScript)
            return BrowserRuntime.VbScriptEnabled
                ? _canvas.RunVbsScript(document, scriptSource, interpreter)
                : "";
        if (!BrowserRuntime.JavaScriptEnabled) return "";
        DomBindings.RegisterAll((JsScope)interpreter.GlobalScope!, document,
            new NavigationHistory(), _canvas, state);
        interpreter.RegisterRuntimeBuiltins();

        try { interpreter.ExecuteString(scriptSource); }
        catch (Exception ex)
        {
            PageInspector.PublishConsole("error", $"Script error: {ex.Message}", DateTime.Now);
            BeginInvoke(() => _statusLabel.Text = $"Script error: {ex.Message}");
        }

        string written = state.WriteBuffer.ToString();
        state.WriteBuffer.Clear();
        return written;
    }

    /// <summary>
    /// Installs loaded content into a frame view: visited-link colours,
    /// the frame's interpreter hookup (timers), and the window/element
    /// onload pass — the same pass the headless rig runs for frames.
    /// </summary>
    private void ApplyFrameContent(BrowserCanvas.FrameView view, FrameContent content,
                                   JsInterpreter frameInterpreter,
                                   DocumentBindingsState frameState,
                                   string? postData = null)
    {
        content.Document.VisitedUrls.UnionWith(_visitedUrls);
        // Replacing a frame document invalidates every nested iframe/frameset
        // view that belonged to the old document. Dispose the old frame tree
        // before the new document is installed so no stale GPU composition
        // survives the navigation.
        _canvas.FireUnload(view);
        _canvas.ClearChildFrames(view);
        view.Document = content.Document;
        view.RootBox = content.RootBox;
        view.Url = content.AbsoluteUrl;
        view.History.Push(new HistoryEntry(content.AbsoluteUrl, postData));

        // Full DOM-0 bindings for the frame document.
        frameState.Document = content.Document;
        DomBindings.RegisterAll((JsScope)frameInterpreter.GlobalScope!,
            content.Document, view.History, _canvas, frameState);
        frameInterpreter.RegisterRuntimeBuiltins();

        // Timers scheduled by frame scripts are driven by the canvas's
        // JS timer tick.
        view.Interpreter = frameInterpreter;
        UpdateNavigationButtons();

        // window.onload + element onload.
        try
        {
            var fwin = frameState.WindowObject;
            if (fwin != null)
                frameInterpreter.FireWindowEvent(fwin, "onload");
            if (BrowserRuntime.JavaScriptEnabled)
            {
                foreach (var elem in content.Document.ElementDescendants()
                             .Where(e => e.EventHandlers.ContainsKey("onload")))
                    frameInterpreter.FireEvent(elem, "onload");
            }
        }
        catch (Exception ex)
        {
            BeginInvoke(() => _statusLabel.Text = $"Script error: {ex.Message}");
        }
    }

    /// <summary>
    /// Re-finds the frame's CURRENT layout box before painting content: an
    /// image-load relayout between the fetch starting and finishing can
    /// have replaced the tree the box came from, and SetFrame keyed on the
    /// dead box would paint the frame at a stale rect.
    /// </summary>
    private void SetFrameOnLiveBox(DomElement frameElem, LayoutBox originalBox,
                                   BrowserCanvas.FrameView view)
    {
        var live = _canvas.FindFrameBox(frameElem) ?? originalBox;
        _canvas.SetFrame(live, view);
    }

    /// <summary>The layout box currently displaying a frame view.</summary>
    private LayoutBox? FindBoxForView(BrowserCanvas.FrameView view) =>
        _canvas.TryFindFrameHost(view, out _, out var box) ? box : null;

    /// <summary>
    /// Fetches a frame's images, then rebuilds the frame layout with real
    /// image sizes — the per-frame twin of the main page's post-prefetch
    /// reflow (images without WIDTH/HEIGHT used to stay 32×32 in frames
    /// forever; broken ones collapsed instead to the compact 16×16 icon).
    /// Works for top-level frames (page frame map) and frames nested inside
    /// another frame's document (parent-relative composition).
    /// </summary>
    private async Task LoadFrameImagesThenReflowAsync(
        BrowserCanvas.FrameView view, FrameContent content, long gen,
        BrowserCanvas.FrameView? parentView, DomElement frameElem, LayoutBox originalBox)
    {
        var baseUrl = ParsedUrl.Parse(content.AbsoluteUrl);

        await PrefetchImagesAsync(content.Document, baseUrl,
            CancellationToken.None, reflowWhenLoaded: false, gen);
        if (gen != _navGeneration || !ReferenceEquals(view.Document, content.Document)) return;

        bool changed = false;
        foreach (var elem in content.Document.ElementDescendants()
                     .Where(e => e.IsImage()))
        {
            string? src = elem.GetAttr("src");
            if (string.IsNullOrEmpty(src)) continue;
            string abs;
            try { abs = ImageCache.ResolveUrl(src, baseUrl.ToAbsolute()); }
            catch { continue; }

            if (elem.HasAttr("width") || elem.HasAttr("height")) continue;

            try
            {
                if (_imageCache.IsLoaded(abs) && !_imageCache.IsBroken(abs))
                {
                    var frame = _imageCache.GetCurrentFrame(abs);
                    if (frame != null)
                    {
                        elem.SetAttr("width", frame.Width.ToString());
                        elem.SetAttr("height", frame.Height.ToString());
                        changed = true;
                    }
                }
                else if (_imageCache.IsLoaded(abs) && !_imageCache.IsTransientFailure(abs))
                {
                    // Broken image — collapse to the broken-icon size so
                    // layout stays compact (same rule as the main page).
                    elem.SetAttr("width", "16");
                    elem.SetAttr("height", "16");
                    changed = true;
                }
            }
            catch { }
        }

        if (!changed)
        {
            // Images with explicit WIDTH/HEIGHT do not trigger a relayout,
            // but they still arrive after the first frame bitmap was painted.
            // Refresh the frame anyway so the decoded pixels replace the
            // initial blank/broken image.
            if (parentView != null)
            {
                var liveChild = parentView.ChildFrames
                    .FirstOrDefault(f => f.Box.Element == frameElem);
                if (liveChild.Box != null)
                    _canvas.RefreshChildFrame(parentView, liveChild.Box, view);
            }
            else
            {
                var live = _canvas.FindFrameBox(frameElem) ?? originalBox;
                _canvas.SetFrame(live, view);
            }
            return;
        }

        // Rebuild the frame layout at its CURRENT box size and repaint.
        if (parentView != null)
        {
            // Nested frame: re-find its current box inside the parent's
            // (possibly re-laid-out) tree, then recompose into the parent.
            var liveChild = parentView.ChildFrames
                .FirstOrDefault(f => f.Box.Element == frameElem);
            if (liveChild.Box == null) return;
            view.RootBox = LayoutEngineApi.BuildLayoutTree(content.Document,
                (int)liveChild.Box.Width, (int)liveChild.Box.Height);
            _canvas.RefreshChildFrame(parentView, liveChild.Box, view);
        }
        else
        {
            var live = _canvas.FindFrameBox(frameElem) ?? originalBox;
            view.RootBox = LayoutEngineApi.BuildLayoutTree(content.Document,
                (int)live.Width, (int)live.Height);
            _canvas.SetFrame(live, view);
        }
    }

    private async Task LoadFrameAsync(BrowserCanvas.FrameView view, string url,
                                      string? postData = null, bool fromScript = false)
    {
        long gen = _navGeneration;
        try
        {
            if (!_canvas.TryFindFrameHost(view, out var parentView, out var frameBox) || frameBox == null)
                return;

            var parentDocument = parentView?.Document ?? _canvas.PageDocument;
            bool parentIsLocal = IsLocalDocument(parentDocument);
            string baseUrl = string.IsNullOrWhiteSpace(view.Url) ||
                             view.Url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                ? parentDocument?.BaseUrl?.ToAbsolute() ?? "about:blank"
                : view.Url;
            bool isFile = url.TrimStart().StartsWith("file:", StringComparison.OrdinalIgnoreCase);
            if ((isFile && !parentIsLocal && !BrowserRuntime.AllowPageFileAccess) ||
                (fromScript && !ScriptMayNavigate(url, baseUrl)))
            {
                ReportFileBlocked();
                return;
            }

            long seq = ++view.LoadSequence;
            ConfigureFrameWindowHierarchy(view, parentView);
            var (interpreter, state) = CreateFrameContext(view);
            int frameW = Math.Max(1, (int)frameBox.Width);
            int frameH = Math.Max(1, (int)frameBox.Height);

            FrameContent? content = null;
            if (postData == null)
            {
                using var frameCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                content = await FrameLoader.LoadAsync(
                    baseUrl, url, frameW, frameH,
                    _httpClient, _cookieStore, frameCts.Token,
                    BrowserRuntime.ScriptingEnabled
                        ? (fdoc, scriptSrc, isVbScript) => RunFrameScript(fdoc, scriptSrc, isVbScript, interpreter, state)
                        : null,
                    BrowserRuntime.ScriptingEnabled && BrowserRuntime.ExternalScriptsEnabled
                        ? LoadExternalScript : null,
                    FetchStylesheetsAsync,
                    parentIsLocal: parentIsLocal);

                // LoadAsync returns null for about:blank: clear the old page.
                if (content == null &&
                    url.TrimStart().StartsWith("about:", StringComparison.OrdinalIgnoreCase))
                {
                    var blank = HtmlParser.Parse("<html><body></body></html>",
                        ParsedUrl.Parse("about:blank"), _cookieStore);
                    content = new FrameContent(blank,
                        LayoutEngineApi.BuildLayoutTree(blank, frameW, frameH), "about:blank");
                }
            }
            else
            {
                var parsed = ParsedUrl.Parse(url);
                using var postCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                HttpResult? result = null;
                try
                {
                    result = await _httpClient.PostAsync(parsed, postData,
                        _cookieStore, postCts.Token);
                }
                catch (OperationCanceledException) { /* shown as a timeout */ }
                if (gen != _navGeneration || seq != view.LoadSequence) return;

                if (result is HttpSuccess s && s.StatusCode == 200)
                {
                    string html = DecodeBody(s);
                    if (s.EffectiveUrl.Length > 0)
                        parsed = ParsedUrl.Parse(s.EffectiveUrl);
                    var doc = HtmlParser.Parse(html, parsed, _cookieStore,
                        BrowserRuntime.ScriptingEnabled
                            ? (fdoc, scriptSrc, isVbScript) => RunFrameScript(fdoc, scriptSrc, isVbScript, interpreter, state)
                            : null,
                        BrowserRuntime.ScriptingEnabled && BrowserRuntime.ExternalScriptsEnabled
                            ? LoadExternalScript : null);
                    ApplyPageStyleSelection(doc);
                    await FetchStylesheetsAsync(doc, parsed, CancellationToken.None);
                    doc.VisitedUrls.UnionWith(_visitedUrls);
                    ResolveDocumentStyles(doc, Math.Max(1, frameW));
                    var root = LayoutEngineApi.BuildLayoutTree(doc, frameW, frameH);
                    content = new FrameContent(doc, root, s.EffectiveUrl.Length > 0 ? s.EffectiveUrl : url);
                }
                else
                {
                    content = FrameLoader.FailureContent(result, url, frameW, frameH);
                }
            }

            if (seq != view.LoadSequence) return;

            if (gen != _navGeneration || content == null)
            {
                if (gen == _navGeneration)
                    DebugLog.Write($"Frame navigation produced no content: {url}");
                return;
            }

            var frameElem = frameBox.Element;
            if (frameElem != null)
                content = ApplyFramePresentation(frameElem, content, frameW, frameH);

            view.Scroll = Retro96.Drawing.PointF.Empty;
            ApplyFrameContent(view, content, interpreter, state, postData);

            // Re-render the actual host. Nested frames cannot be found in the
            // top-level _frames dictionary; route through the parent view so
            // target="main" and links inside nested frames keep their content.
            if (parentView == null)
                _canvas.SetFrame(frameBox, view);
            else
                _canvas.RefreshChildFrame(parentView, frameBox, view);

            if (frameElem != null)
            {
                _ = LoadFrameImagesThenReflowAsync(view, content, gen,
                    parentView, frameElem, frameBox);
            }

            // A navigated frame may itself contain a frameset or iframe. The
            // initial top-level load already recursed through this path;
            // navigations must do the same or pages such as 1996-corporate
            // and frames-main#geometry appear blank inside the target frame.
            await LoadFrameLevelAsync(content.Document, content.RootBox, view, gen);
            if (seq != view.LoadSequence) return;

            // Targeted frame navigation may include a fragment, e.g.
            // frames-main.html#geometry or #help.  The frame document itself
            // must finish loading (including nested iframes) before the
            // fragment can be scrolled into view.
            try
            {
                string fragment = ParsedUrl.Parse(view.Url).Fragment;
                if (!string.IsNullOrEmpty(fragment))
                    _canvas.ScrollFrameToAnchor(view, fragment);
            }
            catch { }
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("LoadFrameAsync", ex);
            if (gen == _navGeneration)
                BeginInvoke(() => _statusLabel.Text = $"Frame navigation failed: {ex.Message}");
        }
    }

    private void OpenExternalProtocol(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Unable to open external link: {ex.Message}";
        }
    }

    private void OnFrameNavigationRequested(
        (BrowserCanvas Canvas, BrowserCanvas.FrameView Frame, string Url) nav)
    {
        _lastNavigatedFrame = nav.Frame;
        _ = LoadFrameAsync(nav.Frame, nav.Url);
    }

    private void SaveCurrentPageAs()
    {
        DomDocument? document = _canvas.PageDocument;
        if (document == null)
        {
            MessageBox.Show(this, "There is no page to save.", "Save As",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string suggestedName = string.IsNullOrWhiteSpace(document.Title)
            ? "webpage"
            : document.Title;
        foreach (char invalid in Path.GetInvalidFileNameChars())
            suggestedName = suggestedName.Replace(invalid, '_');
        suggestedName = suggestedName.Trim().TrimEnd('.', ' ');
        if (suggestedName.Length == 0) suggestedName = "webpage";
        if (suggestedName.Length > 100) suggestedName = suggestedName[..100];
        if (ReservedFileNames.Contains(Path.GetFileNameWithoutExtension(suggestedName)))
            suggestedName = "_" + suggestedName;

        using var dialog = new SaveFileDialog
        {
            Title = "Save Page As",
            FileName = suggestedName + ".html",
            DefaultExt = "html",
            AddExtension = true,
            Filter = "HTML document (*.html;*.htm)|*.html;*.htm|All files (*.*)|*.*",
            OverwritePrompt = true
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        try
        {
            string html = SerializePageForSave(document);
            string destination = Path.GetFullPath(dialog.FileName);
            string directory = Path.GetDirectoryName(destination)
                ?? throw new IOException("The selected path has no parent directory.");
            string temporary = Path.Combine(directory,
                $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");

            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(html);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }

            _statusLabel.Text = "Page saved";
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("Save current page", ex);
            MessageBox.Show(this, $"The page could not be saved:\n{ex.Message}", "Save As",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SendCurrentPage()
    {
        string? pageUrl = _currentPageUrl;
        if (string.IsNullOrWhiteSpace(pageUrl))
        {
            MessageBox.Show(this, "There is no page to send.", "Send Page",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string title = _canvas.PageDocument?.Title ?? "";
        string target = "?subject=" + Uri.EscapeDataString(title.Length == 0 ? pageUrl : title)
            + "&body=" + Uri.EscapeDataString(pageUrl);
        if (!TryBuildMailtoUri(target, out string mailUri))
        {
            MessageBox.Show(this, "The page address is too long to send by email.", "Send Page",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(mailUri) { UseShellExecute = true })?.Dispose();
            _statusLabel.Text = "Opened email composer";
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("Send current page", ex);
            MessageBox.Show(this, $"Retro96 couldn't open an email program:\n{ex.Message}", "Send Page",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static string SerializePageForSave(DomDocument document)
    {
        var html = new StringBuilder();
        var elements = document.ElementDescendants().ToList();
        bool hasBaseElement = elements.Any(element =>
            element.TagName.Equals("base", StringComparison.OrdinalIgnoreCase));
        bool hasCharsetDeclaration = elements.Any(element =>
            element.TagName.Equals("meta", StringComparison.OrdinalIgnoreCase) &&
            (element.HasAttr("charset") ||
             (element.GetAttrOrDefault("http-equiv", "").Equals(
                  "content-type", StringComparison.OrdinalIgnoreCase) &&
              element.GetAttrOrDefault("content", "").Contains(
                  "charset=", StringComparison.OrdinalIgnoreCase))));
        var stack = new Stack<(DomNode Node, bool Closing)>();
        for (int i = document.Children.Count - 1; i >= 0; i--)
            stack.Push((document.Children[i], false));

        while (stack.Count > 0)
        {
            var (node, closing) = stack.Pop();
            if (node is DomDoctype doctype)
            {
                html.Append('<').Append(doctype.RawText).Append('>');
            }
            else if (node is DomComment comment)
            {
                string value = (comment.Text ?? "").Replace("--", "- -");
                if (value.EndsWith("-", StringComparison.Ordinal)) value += " ";
                html.Append("<!--").Append(value).Append("-->");
            }
            else if (node is DomText text)
            {
                string value = text.Data ?? "";
                if ((text.Parent as DomElement)?.TagName is "script" or "style")
                    html.Append(value);
                else
                    html.Append(EscapeHtmlText(value));
            }
            else if (node is DomElement element)
            {
                if (closing)
                {
                    html.Append("</").Append(element.TagName).Append('>');
                    continue;
                }

                html.Append('<').Append(element.TagName);
                foreach (var attribute in element.Attrs)
                {
                    string value = attribute.Value ?? "";
                    if (element.TagName.Equals("meta", StringComparison.OrdinalIgnoreCase))
                    {
                        if (attribute.Key.Equals("charset", StringComparison.OrdinalIgnoreCase))
                            value = "utf-8";
                        else if (attribute.Key.Equals("content", StringComparison.OrdinalIgnoreCase) &&
                                 element.GetAttrOrDefault("http-equiv", "").Equals(
                                     "content-type", StringComparison.OrdinalIgnoreCase))
                            value = NormalizeMetaCharset(value);
                    }
                    html.Append(' ').Append(attribute.Key).Append("=\"")
                        .Append(EscapeHtmlAttribute(value)).Append('"');
                }
                html.Append('>');

                if (element.TagName.Equals("head", StringComparison.OrdinalIgnoreCase))
                {
                    if (!hasCharsetDeclaration)
                        html.Append("<meta charset=\"utf-8\">");
                    if (!hasBaseElement && document.BaseUrl is { IsHttp: true } baseUrl)
                        html.Append("<base href=\"")
                            .Append(EscapeHtmlAttribute(baseUrl.ToAbsolute()))
                            .Append("\">");
                }

                if (SavedHtmlVoidElements.Contains(element.TagName)) continue;

                stack.Push((element, true));
                for (int i = element.Children.Count - 1; i >= 0; i--)
                    stack.Push((element.Children[i], false));
            }
            else
            {
                for (int i = node.Children.Count - 1; i >= 0; i--)
                    stack.Push((node.Children[i], false));
            }
        }

        return html.ToString();
    }

    private static string NormalizeMetaCharset(string content)
    {
        var parts = content.Split(';');
        bool replaced = false;
        for (int i = 0; i < parts.Length; i++)
        {
            if (!parts[i].TrimStart().StartsWith("charset=", StringComparison.OrdinalIgnoreCase))
                continue;
            parts[i] = " charset=utf-8";
            replaced = true;
        }
        return replaced ? string.Join(";", parts) : content;
    }

    private static string EscapeHtmlAttribute(string value) =>
        value.Replace("&", "&amp;").Replace("\"", "&quot;")
             .Replace("<", "&lt;").Replace(">", "&gt;");

    // ─────────────────────────────────────────────────────────────────────
    // Page display / history
    // ─────────────────────────────────────────────────────────────────────

    private Size GetCanvasSize()
    {
        // Thread-safe from the engine thread: ClientSize is a cross-thread
        // READ (legal on WinForms), scrollbar visibility comes from the
        // canvas's own state, and no synchronous Invoke back to the UI may
        // happen here — the UI thread may be joining the engine at close.
        return _canvas.GetLayoutViewportSizeThreadSafe();
    }

    private void UpdatePage(DomDocument document, LayoutBox rootBox, string url,
                            HistoryEntry entry)
    {
        DebugLog.Write($"UpdatePage APPLIED gen={_navGeneration} url='{url}' title='{document.Title}' rootBoxChildren={rootBox.Children?.Count ?? -1}");
        _currentPageUrl = url;
        _pluginManager?.RaiseNavigation(url);

        if (_history.Current != url)
            _history.Push(entry);

        _historyStore.Record(document.Title, url);

        _canvas.SetPage(document, rootBox, _jsInterpreter!, _fontCache, _imageCache);
        _canvas.ReRenderPage(_fontCache, _imageCache, _resourceLoader!);

        // This runs on the engine thread, which has no message loop: controls
        // created or changed from here can hang the window.
        long generation = _navGeneration;
        var ct = _loadCts?.Token ?? CancellationToken.None;
        string title = document.Title;
        // Snapshot here: the DOM belongs to the engine thread.
        var midiCandidates = document.ElementDescendants()
            .Where(e => e.TagName is "bgsound" or "embed")
            .Where(e => !string.IsNullOrWhiteSpace(e.GetAttr("src")))
            .ToList();
        OnUiThread(() =>
        {
            if (generation != _navGeneration) return;
            BuildHistoryMenu();
            BuildBookmarksMenu();
            UpdateNavigationButtons();
            Text = title.Length > 0 ? title : "Untitled";
            _pluginManager?.RaiseTitleChanged(url, title);
            _txtUrl.Text = url;
            _statusLabel.Text = "Done";
            Cursor = Cursors.Default;
            _btnStop.Enabled = false;
            _isLoading = false;
            _throbberBox.Invalidate();
            _pluginManager?.RaisePageLoaded(url, PluginCurrentTitle);
            _ = StartEmbeddedMidiAsync(midiCandidates, ParsedUrl.Parse(url), ct, generation);
        });

        int hash = url.IndexOf('#');
        if (hash >= 0 && hash + 1 < url.Length)
            _canvas.ScrollToAnchor(url[(hash + 1)..]);
    }

    public void NavigateBack()
    {
        if (TryNavigateFrameHistory(forward: false))
            return;

        if (_history.NextBackwardIsPost &&
            MessageBox.Show(
                "This page was produced by a form submission.  Going back " +
                "will send the form data again.",
                "Retro96",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        var entry = _history.Peek(-1);
        if (entry != null)
            _ = NavigateAsync(entry.Url, entry.PostData);
    }

    public void NavigateForward()
    {
        if (TryNavigateFrameHistory(forward: true))
            return;

        if (_history.NextForwardIsPost &&
            MessageBox.Show(
                "This page was produced by a form submission.  Going forward " +
                "will send the form data again.",
                "Retro96",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        var entry = _history.Peek(1);
        if (entry != null)
            _ = NavigateAsync(entry.Url, entry.PostData);
    }

    public void Reload()
    {
        var entry = _history.CurrentEntry;
        if (entry != null)
            _ = NavigateAsync(entry.Url, entry.PostData);
    }

    private void UpdateNavigationButtons()
    {
        _btnBack.Enabled = _history.CanGoBack ||
                            (_lastNavigatedFrame?.History.CanGoBack ?? false);
        _btnForward.Enabled = _history.CanGoForward ||
                               (_lastNavigatedFrame?.History.CanGoForward ?? false);
    }

    private bool TryNavigateFrameHistory(bool forward)
    {
        var frame = _lastNavigatedFrame;
        if (frame == null || !_canvas.TryFindFrameHost(frame, out _, out _))
        {
            _lastNavigatedFrame = null;
            return false;
        }

        var entry = forward ? frame.History.Peek(1) : frame.History.Peek(-1);
        if (entry == null)
            return false;

        if (!ConfirmFrameResubmit(entry))
            return true;

        _ = LoadFrameAsync(frame, entry.Url, entry.PostData);
        return true;
    }

    private bool ConfirmFrameResubmit(HistoryEntry entry) =>
        !entry.CameFromPost ||
        MessageBox.Show(
            "This frame was produced by a form submission.  Loading " +
            "it again will send the form data again.",
            "Retro96",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning) == DialogResult.OK;

    private void ReloadFrame(BrowserCanvas.FrameView view)
    {
        var entry = view.History.CurrentEntry;
        if (entry == null || !ConfirmFrameResubmit(entry))
            return;
        _lastNavigatedFrame = view;
        _ = LoadFrameAsync(view, entry.Url, entry.PostData);
    }

    /// <summary>history.back/forward/go called by a script inside a frame.
    /// A single step past the frame's own history falls through to the
    /// window's Back/Forward.</summary>
    private void GoFromFrame(BrowserCanvas.FrameView view, int delta)
    {
        if (delta == 0)
        {
            ReloadFrame(view);
            return;
        }

        var entry = view.History.Peek(delta);
        if (entry == null)
        {
            if (delta == -1) NavigateBack();
            else if (delta == 1) NavigateForward();
            else _history.Go(delta);
            return;
        }

        if (!ConfirmFrameResubmit(entry))
            return;
        // Move first: a multi-step jump is not recognised by the load's Push.
        view.History.Go(delta);
        _lastNavigatedFrame = view;
        _ = LoadFrameAsync(view, entry.Url, entry.PostData);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Errors (rendered as era pages)
    // ─────────────────────────────────────────────────────────────────────

    private void ApplyPluginPageStyle(DomDocument document)
    {
        string css = _pluginManager?.BuildPageStyleCss() ?? string.Empty;
        if (css.Length == 0) return;
        var style = new DomElement("style");
        style.AppendChild(new DomText(css));
        var head = document.ElementDescendants().FirstOrDefault(x => x.TagName == "head");
        if (head != null) head.AppendChild(style);
        else document.AppendChild(style);
    }

    private async Task RenderPluginProtocolResponseAsync(string url, PluginProtocolResponse response, bool replaceHistory, long generation)
    {
        string contentType = (response.ContentType ?? "text/plain").Split(';', 2)[0].Trim().ToLowerInvariant();
        if (response.StatusCode >= 400)
        {
            await RenderErrorAsync(ErrorPage.GenericHttpError(response.StatusCode, url), generation);
            return;
        }
        if (contentType.StartsWith("image/", StringComparison.Ordinal))
        {
            string dataUrl = "data:" + contentType + ";base64," + Convert.ToBase64String(response.Body);
            string html = "<html><head><title>" + EscapeHtmlText(url) + "</title></head><body bgcolor=\"#c0c0c0\"><img src=\"" + EscapeHtmlText(dataUrl) + "\"></body></html>";
            await RenderHtmlAsync(html, url, replaceHistory, generation);
            return;
        }
        if (contentType == "text/html" || contentType.EndsWith("+html", StringComparison.Ordinal))
        {
            string html = BodyDecoder.Decode(response.Body, response.Charset);
            await RenderHtmlAsync(html, url, replaceHistory, generation);
            return;
        }
        if (contentType.StartsWith("text/", StringComparison.Ordinal) || contentType is "application/json" or "application/xml")
        {
            string text = EscapeHtmlText(BodyDecoder.Decode(response.Body, response.Charset));
            await RenderHtmlAsync("<html><head><title>" + EscapeHtmlText(url) + "</title></head><body><pre>" + text + "</pre></body></html>", url, replaceHistory, generation);
            return;
        }
        await RenderErrorAsync(ErrorPage.NetworkError(url, $"Protocol '{contentType}' returned content that Retro96 cannot render inline."), generation);
    }

    private async Task RenderErrorAsync(string html, long? generation = null)
    {
        await RenderHtmlAsync(html, _txtUrl.Text, replaceHistory: false, generation);
    }

    private async Task RenderHtmlAsync(string html, string url, bool replaceHistory,
                                       long? generation = null)
    {
        long myGeneration = generation ?? ++_navGeneration;

        DebugLog.Write($"RenderHtmlAsync ENTER gen={myGeneration} url='{url}' htmlLen={html.Length}");
        try
        {
            var baseUrl = ParsedUrl.Parse(url);

            var (document, interpreter, state) = PrepareScripting(baseUrl, html);
            // document.referrer: the page that linked here (tracked by the
            // navigation start; "" when the user opened this page directly).
            // The HTTP-success path sets this too — this covers file:// pages
            // and every other render entry.
            state.Referrer = _referrerUrl ?? "";

            // Local pages (file:// base) load their <link rel=stylesheet>
            // stylesheets here — the fetcher's own file:// branch used to
            // be unreachable from this render path (only the HTTP success
            // path called it), so a local page's CSS silently vanished.
            ApplyPageStyleSelection(document);
            await FetchStylesheetsAsync(document, baseUrl, CancellationToken.None);
            ApplyPluginPageStyle(document);

            // The visited session store must be copied onto the document
            // BEFORE CSS matching. Resolving first meant a:visited saw an
            // empty history on local/file pages, even after a link had been
            // followed and the page reloaded.
            document.VisitedUrls.UnionWith(_visitedUrls);
            ResolveDocumentStyles(document);

            Size sz = GetCanvasSize();
            var root = LayoutEngineApi.BuildLayoutTree(document, sz.Width, sz.Height);
            RegisterBindings(document, interpreter, state);

            _canvas.RunEngineWork(() =>
            {
                if (myGeneration != _navGeneration)
                {
                    DebugLog.Write($"RenderHtmlAsync gen={myGeneration} STALE (current={_navGeneration}) — dropped");
                    return;
                }
                try
                {
                    UpdatePage(document, root, url, new HistoryEntry(url));

                    // Local file/about pages use RenderHtmlAsync rather than
                    // the HTTP success path, so they need the same post-load
                    // event dispatch explicitly.
                    var win = interpreter.WindowObject;
                    if (BrowserRuntime.JavaScriptEnabled && win != null)
                        interpreter.FireWindowEvent(win, "onload");

                    if (BrowserRuntime.VbScriptEnabled)
                        _canvas.FireVbsWindowOnload(document);

                    var body = document.ElementDescendants()
                        .FirstOrDefault(e => e.TagName == "body");
                    DebugLog.Write($"BODY ONLOAD(local): found={body != null} " +
                                   $"source='{body?.GetAttr("onload") ?? "<null>"}'");
                    if (BrowserRuntime.JavaScriptEnabled && body != null)
                    {
                        var bodyOnload = body.GetAttr("onload");
                        if (!string.IsNullOrEmpty(bodyOnload))
                        {
                            body.EventHandlers["onload"] = bodyOnload;
                            interpreter.FireEvent(body, "onload");
                        }
                    }

                    // file://, about: and error pages render through this
                    // path — their frames/iframes must load too.  The
                    // HTTP-only success path used to be the ONLY caller of
                    // LoadFramesAsync, so an iframe on a locally-opened
                    // page never even attempted to load ("iframe don't
                    // work").
                    if (BrowserRuntime.FramesEnabled)
                        _ = LoadFramesAsync(document, root);
                }
                catch (Exception ex)
                {
                    // See ProcessSuccessAsync: never let a render exception
                    // leave the canvas blank and unexplained.
                    DebugLog.WriteException($"RenderHtmlAsync/UpdatePage gen={myGeneration}", ex);
                    OnUiThread(() => _ = RenderErrorAsync(ErrorPage.NetworkError(url,
                        $"Layout error: {ex.Message}"), myGeneration));
                }
            });
        }
        catch (Exception ex)
        {
            DebugLog.WriteException($"RenderHtmlAsync gen={myGeneration}", ex);
            BeginInvoke(() =>
            {
                if (myGeneration == _navGeneration)
                    _statusLabel.Text = $"Render error: {ex.Message}";
            });
        }
        await Task.CompletedTask;
    }

    private void OnCanvasNavigateRequested(string url)
    {
        if (IsWelcomeUrl(_currentPageUrl) && IsWelcomeRepositoryLink(url))
        {
            OpenExternalProtocol(url);
            return;
        }

        if (_currentPageUrl != null && url.StartsWith('#'))
        {
            string absoluteAnchorUrl = _currentPageUrl + url;
            MarkVisitedUrl(absoluteAnchorUrl);
            _history.PushAnchor(absoluteAnchorUrl);
            _canvas.ScrollToAnchor(url[1..]);
            _txtUrl.Text = absoluteAnchorUrl;
            return;
        }
        if (_currentPageUrl != null && url.StartsWith(_currentPageUrl + "#"))
        {
            MarkVisitedUrl(url);
            _history.PushAnchor(url);
            _canvas.ScrollToAnchor(url[(_currentPageUrl.Length + 1)..]);
            _txtUrl.Text = url;
            return;
        }

        NavigateTo(url);
    }

    private static bool IsWelcomeRepositoryLink(string value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
               uri.Scheme is "http" or "https" &&
               uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.TrimEnd('/').Equals(
                   "/DirazCoder/Retro96", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Same-document fragment navigation does not go through NavigateAsync,
    /// so it used to bypass the session history used by :visited entirely.
    /// Record the resolved href here and immediately expose it to the live
    /// document, then re-resolve CSS so a:visited can take effect without
    /// reloading or disturbing the anchor scroll.
    /// </summary>
    private void MarkVisitedUrl(string absoluteUrl)
    {
        if (string.IsNullOrWhiteSpace(absoluteUrl))
            return;

        _visitedUrls.Add(absoluteUrl);

        var document = _canvas.PageDocument;
        if (document == null)
            return;

        _canvas.RunEngineWork(() => _canvas.MarkVisited(absoluteUrl));
    }

    private void OnUiThread(Action action)
    {
        if (!InvokeRequired) { action(); return; }
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); }
        catch (InvalidOperationException) { /* handle torn down under us */ }
    }

    // Paints right away: a posted update would not show until the UI thread
    // was idle, so a hang during parsing still read as "Connecting…".
    private void ShowLoadStage(string stage) => OnUiThread(() =>
    {
        _statusLabel.Text = stage;
        _statusLabel.Owner?.Update();
    });

    private void OnCanvasStatusChanged(string status) =>
        BeginInvoke(() => _statusLabel.Text = status);

    private void OnFormSubmitted((string Url, string Body, string? Target,
                                  BrowserCanvas.FrameView? Frame,
                                  IReadOnlyList<Engine.Forms.MultipartField>? MultipartFields,
                                  IReadOnlyList<Engine.Forms.MultipartFile>? MultipartFiles) submit)
    {
        if (IsInternalPage(submit.Url, "save-home"))
        {
            // Only our own customise page may write the file; a web page can post here too.
            if (submit.Frame == null && IsInternalPage(_currentPageUrl, "customise"))
                SaveHomeCustomization(submit.Body);
            return;
        }

        if (!BrowserRuntime.FormSubmissionsEnabled)
        {
            _statusLabel.Text = "Form submission blocked by Preferences → Advanced.";
            return;
        }

        if (submit.Url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            string target = submit.Url["mailto:".Length..];
            if (!string.IsNullOrEmpty(submit.Body))
                target += (target.Contains('?') ? "&" : "?") +
                          "body=" + Uri.EscapeDataString(submit.Body);
            if (!TryBuildMailtoUri(target, out string mailUri))
            {
                _statusLabel.Text = "The mail form contains an invalid or oversized address.";
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(mailUri) { UseShellExecute = true })?.Dispose();
                _statusLabel.Text = "Opened email composer";
            }
            catch (Exception ex)
            {
                DebugLog.WriteException("mailto form submission", ex);
                _statusLabel.Text = "Retro96 couldn't open an email program: " + ex.Message;
            }
            return;
        }

        if (submit.MultipartFields != null && submit.MultipartFiles != null)
        {
            _ = SubmitMultipartAsync(submit);
            return;
        }

        if (submit.Frame != null &&
            (string.IsNullOrEmpty(submit.Target) || submit.Target == "_self"))
        {
            _lastNavigatedFrame = submit.Frame;
            _ = LoadFrameAsync(submit.Frame, submit.Url, submit.Body);
            return;
        }

        if (submit.Target == "_top" || submit.Target == "_parent" ||
            string.IsNullOrEmpty(submit.Target))
        {
            _ = NavigateAsync(submit.Url, submit.Body);
        }
        else if (submit.Target == "_blank")
        {
            OpenNewBrowserWindow(submit.Url);
        }
        else
        {
            var named = _canvas.FindFrameByName(submit.Target);
            if (named != null)
            {
                _lastNavigatedFrame = named;
                _ = LoadFrameAsync(named, submit.Url, submit.Body);
            }
            else
                _ = NavigateAsync(submit.Url, submit.Body);
        }
    }

    private async Task SubmitMultipartAsync((string Url, string Body, string? Target,
        BrowserCanvas.FrameView? Frame,
        IReadOnlyList<Engine.Forms.MultipartField>? MultipartFields,
        IReadOnlyList<Engine.Forms.MultipartFile>? MultipartFiles) submit)
    {
        if (submit.MultipartFields == null || submit.MultipartFiles == null) return;
        try
        {
            var url = ParsedUrl.Parse(submit.Url);
            if (!url.IsHttp)
            {
                _statusLabel.Text =
                    "Multipart form submission requires an HTTP/HTTPS server; this action resolves to a local file URL.";
                return;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await _httpClient.PostMultipartAsync(url, submit.MultipartFields, submit.MultipartFiles, _cookieStore, cts.Token);
            if (result is not HttpSuccess ok)
            {
                _statusLabel.Text = result switch
                {
                    HttpError error => "Multipart form submission failed: " + error.Message,
                    CertError certError => "Multipart form submission failed: " + certError.Message,
                    TooManyRedirects => "Multipart form submission failed: too many redirects.",
                    _ => "Multipart form submission failed."
                };
                return;
            }

            string target = submit.Target ?? "";
            if (submit.Frame != null &&
                (target.Length == 0 || target.Equals("_self", StringComparison.OrdinalIgnoreCase)))
            {
                await ApplyMultipartResponseToFrameAsync(submit.Frame, ok, url, cts.Token);
            }
            else if (submit.Frame != null && target.Equals("_parent", StringComparison.OrdinalIgnoreCase) &&
                     _canvas.TryFindParentFrame(submit.Frame, out var parent, out _ ) && parent != null)
            {
                await ApplyMultipartResponseToFrameAsync(parent, ok, url, cts.Token);
            }
            else if (!string.IsNullOrEmpty(target) && !target.Equals("_top", StringComparison.OrdinalIgnoreCase))
            {
                var named = _canvas.FindFrameByName(target);
                if (named != null)
                    await ApplyMultipartResponseToFrameAsync(named, ok, url, cts.Token);
                else if (target.Equals("_blank", StringComparison.OrdinalIgnoreCase))
                    OpenNewBrowserWindow(submit.Url);
                else
                    await ProcessSuccessAsync(ok, url, cts.Token, null, false, false, _navGeneration);
            }
            else
            {
                await ProcessSuccessAsync(ok, url, cts.Token, null, false, false, _navGeneration);
            }
        }
        catch (Exception ex)
        {
            _statusLabel.Text = "Multipart form submission failed: " + ex.Message;
        }
    }

    private Task ApplyMultipartResponseToFrameAsync(
        BrowserCanvas.FrameView view, HttpSuccess response, ParsedUrl responseUrl,
        CancellationToken ct) =>
        InstallFrameHtmlAsync(view, DecodeBody(response),
            response.EffectiveUrl.Length > 0 ? ParsedUrl.Parse(response.EffectiveUrl) : responseUrl,
            response.EffectiveUrl.Length > 0 ? response.EffectiveUrl : responseUrl.ToAbsolute(),
            response.Headers.TryGetValue("link", out string? linkHeader) ? linkHeader : null, ct);

    private async Task<string> ApplyFrameSourceAsync(BrowserCanvas.FrameView view, string markup)
    {
        try
        {
            if (view.Document.BaseUrl is not { } baseUrl)
                return "This frame has no address to resolve links against.";
            await InstallFrameHtmlAsync(view, markup, view.Document.DocumentUrl ?? baseUrl, view.Url, null, CancellationToken.None);
            return "";
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("ApplyFrameSourceAsync", ex);
            return ex.Message;
        }
    }

    private async Task InstallFrameHtmlAsync(
        BrowserCanvas.FrameView view, string html, ParsedUrl responseUrl,
        string effectiveUrl, string? linkHeader, CancellationToken ct)
    {
        long seq = ++view.LoadSequence;
        _canvas.TryFindFrameHost(view, out var parentView, out var frameBox);
        int frameW = (int)(frameBox?.Width ?? view.RootBox.Width);
        int frameH = (int)(frameBox?.Height ?? view.RootBox.Height);
        ConfigureFrameWindowHierarchy(view, parentView);
        var (interpreter, state) = CreateFrameContext(view);

        var doc = HtmlParser.Parse(html, responseUrl, _cookieStore,
            BrowserRuntime.ScriptingEnabled
                ? (fdoc, scriptSrc, isVbScript) => RunFrameScript(fdoc, scriptSrc, isVbScript, interpreter, state)
                : null,
            BrowserRuntime.ScriptingEnabled && BrowserRuntime.ExternalScriptsEnabled
                ? LoadExternalScript : null);
        ApplyPageStyleSelection(doc);
        HttpLinkHeaderParser.AddStylesheetLinks(doc, linkHeader);
        await FetchStylesheetsAsync(doc, responseUrl, ct);
        if (seq != view.LoadSequence) return;

        var content = new FrameContent(doc,
            LayoutEngineApi.BuildLayoutTree(doc, Math.Max(1, frameW), Math.Max(1, frameH)),
            effectiveUrl);
        if (frameBox?.Element != null)
            content = ApplyFramePresentation(frameBox.Element, content, frameW, frameH);

        ApplyFrameContent(view, content, interpreter, state);
        view.Scroll = Retro96.Drawing.PointF.Empty;

        if (frameBox != null)
        {
            if (parentView == null) _canvas.SetFrame(frameBox, view);
            else _canvas.RefreshChildFrame(parentView, frameBox, view);
            if (frameBox.Element != null)
                _ = LoadFrameImagesThenReflowAsync(view, content, _navGeneration,
                    parentView, frameBox.Element, frameBox);
            await LoadFrameLevelAsync(content.Document, content.RootBox, view, _navGeneration);
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Dialogs
    // ─────────────────────────────────────────────────────────────────────

    private (string User, string Pass)? PromptForCredentials(string host)
    {
        using var form = new Form
        {
            Text = $"Enter username and password for {host}",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(340, 130),
            ShowInTaskbar = false
        };

        var lblUser = new Label { Text = "Username:", AutoSize = true, Location = new Point(12, 15) };
        var txtUser = new TextBox { Location = new Point(100, 12), Width = 220 };
        var lblPass = new Label { Text = "Password:", AutoSize = true, Location = new Point(12, 45) };
        var txtPass = new TextBox { Location = new Point(100, 42), Width = 220, UseSystemPasswordChar = true };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(160, 84) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(244, 84) };

        form.Controls.AddRange(new Control[] { lblUser, txtUser, lblPass, txtPass, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog(this) == DialogResult.OK && txtUser.Text.Length > 0)
            return (txtUser.Text, txtPass.Text);
        return null;
    }

    internal IDisposable AddPluginFileMenuItem(string pluginId, string text, Action callback)
    {
        if (_pluginCommandsMenu == null)
            throw new InvalidOperationException("Plugin menu is not initialized.");

        var item = new ToolStripMenuItem(text);
        item.Click += OnPluginMenuItemClick;
        item.Tag = new PluginMenuRegistration(pluginId, callback);
        _pluginCommandsMenu.DropDownItems.Add(item);
        _pluginCommandsMenu.Visible = _pluginCommandsMenu.DropDownItems.Count > 0;
        return new DelegateDisposable(() =>
        {
            if (item.IsDisposed) return;
            item.Click -= OnPluginMenuItemClick;
            if (_pluginCommandsMenu.DropDownItems.Contains(item))
                _pluginCommandsMenu.DropDownItems.Remove(item);
            item.Dispose();
            _pluginCommandsMenu.Visible = _pluginCommandsMenu.DropDownItems.Count > 0;
        });
    }

    internal void RemovePluginFileMenuItems(string pluginId)
    {
        if (_pluginCommandsMenu == null) return;
        foreach (ToolStripItem item in _pluginCommandsMenu.DropDownItems.Cast<ToolStripItem>().ToArray())
        {
            if (item.Tag is PluginMenuRegistration registration &&
                registration.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase))
            {
                _pluginCommandsMenu.DropDownItems.Remove(item);
                item.Dispose();
            }
        }
        _pluginCommandsMenu.Visible = _pluginCommandsMenu.DropDownItems.Count > 0;
    }

    internal void SetPluginStatus(string pluginId, string text)
    {
        _statusLabel.Text = $"{text}";
    }

    internal void SetEmbeddedPluginStatus(string pluginId, string text) => _statusLabel.Text = text ?? string.Empty;

    internal async Task<Retro96.Plugins.JsValue> PluginCallPageFunctionAsync(
        DomElement embed, string name, IReadOnlyList<Retro96.Plugins.JsValue> args, CancellationToken cancellationToken = default)
    {
        if (!BrowserRuntime.JavaScriptEnabled) throw new SecurityException("Page JavaScript is disabled.");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A page function name is required.", nameof(name));
        if (_jsInterpreter == null || _globalScope == null) throw new InvalidOperationException("The page scripting context is unavailable.");
        if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);

        string[] parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Length > 8 || parts.Any(p => !p.All(c => char.IsLetterOrDigit(c) || c is '_' or '$')))
            throw new SecurityException("Page function names must be simple JavaScript member paths.");
        return await InvokeOnUiThreadAsync(() =>
        {
            Retro96.Engine.Js.JsValue target = _globalScope.Get(parts[0]);
            Retro96.Engine.Js.JsValue thisValue = Retro96.Engine.Js.JsValue.FromObject(_globalScope.Get("window").Type == JsType.Object
                ? _globalScope.Get("window").GetObject()
                : new JsObject());
            for (int i = 1; i < parts.Length; i++)
            {
                if (target.Type is not (JsType.Object or JsType.Function)) throw new MissingMemberException(parts[i]);
                thisValue = target;
                target = target.GetObjectOrFunction().Get(parts[i]);
            }
            if (target.Type != JsType.Function) throw new MissingMethodException(name);
            var engineArgs = args.Select(Retro96.Plugins.PluginJsValueCodec.ToEngine).ToArray();
            var result = _jsInterpreter.CallFunction(target.GetFunction(), thisValue, engineArgs);
            return Retro96.Plugins.PluginJsValueCodec.FromEngine(result);
        }).ConfigureAwait(true);
    }

    private async Task<T> InvokeOnUiThreadAsync<T>(Func<T> action)
    {
        if (IsDisposed) throw new ObjectDisposedException(nameof(Form1));
        if (!InvokeRequired) return action();
        return (T)Invoke(action)!;
    }

    internal void OpenPluginWindow(string url) => OpenNewBrowserWindow(url);
    internal void PluginScrollTo(int x, int y) => _canvas.ScrollTo(x, y);

    private void OnPluginMenuItemClick(object? sender, EventArgs e)
    {
        if (sender is not ToolStripMenuItem item || item.Tag is not PluginMenuRegistration registration)
            return;
        try { registration.Callback(); }
        catch (Exception ex)
        {
            DebugLog.WriteException($"Plugin menu '{registration.PluginId}'", ex);
            MessageBox.Show(this, ex.Message, "Plugin Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private sealed record PluginMenuRegistration(string PluginId, Action Callback);

    private sealed class DelegateDisposable : IDisposable
    {
        private Action? _dispose;
        public DelegateDisposable(Action dispose) => _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    private void OpenNewBrowserWindow(string url)
    {
        if (!BrowserRuntime.ScriptedWindowsAllowed && !url.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
        {
            _statusLabel.Text = "New window blocked by High trust mode.";
            return;
        }
        var window = new Form1();
        _childWindows.Add(window);
        window.FormClosed += (s, e) => _childWindows.Remove(window);
        // Set before Show, whose Load handler does the navigation. A local
        // page's new window may open local files, as the page itself can.
        window._startUrl = url;
        if (_hostOpenedLocalDocument &&
            url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            ScriptMayNavigate(url, null))
        {
            window._hostOpenedLocalDocument = true;
            window._imageCache.HostOpenedLocalPage = true;
        }
        window.Show();
    }

    private async void OpenHtmlFile()
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "HTML files (*.html;*.htm)|*.html;*.htm|All files (*.*)|*.*",
            Title = "Open HTML File"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        long myGeneration = BeginNavigation();
        _hostOpenedLocalDocument = true;
        _imageCache.HostOpenedLocalPage = true;
        DebugLog.Write($"OpenHtmlFile gen={myGeneration} file='{dialog.FileName}'");

        try
        {
            string html = BodyDecoder.Decode(
                await File.ReadAllBytesAsync(dialog.FileName), null);
            // Canonical file:/// base (three slashes, empty authority) so
            // every relative link/image on the page resolves cleanly —
            // the old two-slash form produced malformed file:////C:/…
            // resolved URLs downstream.
            string url = CanonicalFileUrl(Path.GetFullPath(dialog.FileName));
            await RenderHtmlAsync(html, url, replaceHistory: false, myGeneration);
        }
        catch (Exception ex)
        {
            DebugLog.WriteException($"OpenHtmlFile gen={myGeneration}", ex);
            await RenderErrorAsync(ErrorPage.LocalFileNotFound(dialog.FileName), myGeneration);
            if (myGeneration == _navGeneration)
                _statusLabel.Text = ex.Message;
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Printing
    // ─────────────────────────────────────────────────────────────────────

    private void PrintPage()
    {
        _statusLabel.Text = "Preparing print…";

        // Never print the live scrolled/selected screen composition.  Ask
        // the engine for a clean, top-of-document surface first.  Falling
        // back to the existing bitmap keeps printing useful if a transient
        // render failure occurs.
        var printEngineBitmap = _canvas.CreatePrintBitmap();
        var engineBitmap = printEngineBitmap;
        if (engineBitmap == null)
        {
            _statusLabel.Text = "Nothing to print";
            return;
        }

        using var printerBitmap = SkiaPrintInterop.ToPrinterBitmap(engineBitmap);
        if (printEngineBitmap != null)
            printEngineBitmap.Dispose();

        if (printerBitmap == null)
        {
            _statusLabel.Text = "Nothing to print";
            return;
        }

        using var printDoc = new System.Drawing.Printing.PrintDocument
        {
            DocumentName = string.IsNullOrWhiteSpace(Text) ? "Retro96" : Text
        };
        using var dialog = new PrintDialog { Document = printDoc, UseEXDialog = true };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            _statusLabel.Text = "Ready";
            return;
        }

        int pageIndex = 0;

        printDoc.PrintPage += (s, e) =>
        {
            try
            {
                var graphics = e.Graphics;
                if (graphics == null || printerBitmap.Width <= 0 || printerBitmap.Height <= 0)
                {
                    e.HasMorePages = false;
                    return;
                }

                // MarginBounds is already expressed in the printer's page
                // unit (1/100 inch).  Fit the entire rendered page to the
                // printable width and derive the source-pixel height from
                // the same scale, so there is no DPI double-conversion or
                // vertical drift between pages.
                float destWidth = Math.Max(1f, e.MarginBounds.Width);
                float scale = destWidth / printerBitmap.Width;
                float srcPageHeight = Math.Max(1f, e.MarginBounds.Height / scale);
                float srcY = pageIndex * srcPageHeight;

                if (srcY >= printerBitmap.Height - 0.01f)
                {
                    e.HasMorePages = false;
                    return;
                }

                float srcHeight = Math.Min(srcPageHeight, printerBitmap.Height - srcY);
                var srcRect = new RectangleF(0f, srcY, printerBitmap.Width, srcHeight);
                var destRect = new RectangleF(
                    e.MarginBounds.Left,
                    e.MarginBounds.Top,
                    destWidth,
                    srcHeight * scale);

                var graphicsState = graphics.Save();
                try
                {
                    graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
                    graphics.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;

                    graphics.DrawImage(printerBitmap, destRect, srcRect, GraphicsUnit.Pixel);
                }
                finally
                {
                    graphics.Restore(graphicsState);
                }

                pageIndex++;
                e.HasMorePages = srcY + srcHeight < printerBitmap.Height - 0.01f;
                if (!e.HasMorePages)
                    _statusLabel.Text = $"Printed ({pageIndex} page{(pageIndex == 1 ? "" : "s")}).";
            }
            catch (Exception ex)
            {
                _statusLabel.Text = $"Print error: {ex.Message}";
                e.HasMorePages = false;
            }
        };

        try
        {
            _statusLabel.Text = "Printing…";
            printDoc.Print();
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Print error: {ex.Message}";
        }
    }

    private static string Retro96HomePageHtml()
    {
        var custom = HomeCustomization.Load();
        string html = @"<!DOCTYPE HTML PUBLIC ""-//W3C//DTD HTML 3.2 Final//EN"">
<HTML>
<HEAD>
<TITLE>Retro96</TITLE>
<STYLE TYPE=""text/css"">
#gear { position: absolute; top: 8px; right: 12px; z-index: 1; }
__STYLE__
</STYLE>
</HEAD>
<BODY BGCOLOR=""__BACKGROUND__"" TEXT=""__TEXT__"" LINK=""#0000EE"" VLINK=""#551A8B"" ALINK=""#FF0000"">
<A ID=""gear"" HREF=""retro96:customise"" TITLE=""Customise this page""><IMG SRC=""data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAADAAAAAwCAYAAABXAvmHAAAFzklEQVR42tWaz6sWZRTHP/PM3OvCIEsxsS6U2KUMLDdRGFEpZVm4sMSld1FRq4r+jMhokYQLt6K5KDNM/IUUSZuri65xk1sghomVQi7U951p8z1yepp5Zubea9jA8P54zpzzPec5z/n1vtm2bdv4P1/FPPLKgAp4FLhb7zOt2fs/gNOO9rZRIHOvnwErG+jOAuORwnO6Qk/aFH0F3AUsAUpgqFf/foloqjnImZUCwYHJEzuwHFikzyG6M60tj57xV+7khPlSwJg+onso18tq+JjrlNF6pu88TYjWC/E2OU3G6qWAZ3ocOAm8BgzkBsEByB24qsHFTIHcKRi0NhDvk5LljTUrBQoxXQUclv/eAewBPgQWyEojEjQEVnTY0RWOfkQ8FojnHslYIpmrhKHoq0DuwB8Blklgpdd3gRNavyEAG4EXop2JZVWi2ahnbojHCfH0MpZJtimRdw2jQQwejsDnkXKPA98Ce4Fno9CZJYy1AvhSIfWY3GZRZOk8UuI54IwLJo0KmJUeAw4C90Tg/XOlBL8eHdysxYUq3SujQ1/UeIEpcQzYoCT4DyWKBgEZcGdq65yyw56xO3NRySJNSMgYCEsWZffaM2AMJ4EJF4VSYIqeCdHLLlp2zKLQhDDlsQuFxEO7gR0uGv3Xl52JHcJSa8yQ0DwH3pHmbTsx35cZcVIY8ib5oeWgXQe2Ahedz3cFMHB+PuhhAAvDFyX7usPTK5FZZJgGPpevtoEoJSh3Z8N8Pdda2UH5TDKnXcTrVE5n7jaLL1QI66KwrR8G9gM/6vNDwCvAeheBQkty3SDZ11zGruLdKKLE4xfN2i8CYw35IAb/C/AmcChaPwR8DDwPfArcn1DCEumYEtj+RPVbFVGhtVDJ6wE1HuPAS3XxNwKfAeeAp4DzrliroublkGi+A+5LKGH0H0iJad0/A78BV+MdWAN8Iq2XasuatG46eBMCP6qDV3eNimaiZpfq3GjcdXCodrooY70NTJoCi4EnIquWHTokc6ujqlnyBHi0lov2uKzb5poexwhwr+7FXtOBK3ErFzmKDm0kwL6OdZAPFPsSvUOcrYuodLEw/a+GpCuIeKunU7G6IcdMz6IvzyKss6phbqsrOKsMe1jR+6gdtr4uNB7xoMfuGdabClimzF2iGbhyoG0etHkWLrS5Q3SLcWQOZ+EV+F3N9HmFqq6H2MrbZ4B1ssxogn5UNOv0TNvkIcZxQxhPCvPNPDAJPJlIZA8mel2z4i7xSCWy6wqBu1omc2btn4CvuiQy28arwIzuI/ruKPBFwpWsxRsDvmkoJeyyUmKspR4yY73ft5SoK+aOKvONtdQvpWqcr1uKOVrAm1udk+zCncvGYo6GYq7QrhxU895WRdrWr3dg6/h3qWoPSnYh3+892LKGehzY5Or8trCcJRqarEPusb5hk2QPUs+Ellg9qn50ac28sw1EXUPTNduWkrlbGBpzTGoyNwQ+UqU66AFgPi4bnq0RhsaCLyQe3gq81Tab5Nb+ejQQhq1NRgwN3dAaxeo2y1cdsnVblq067MQuYRrGmFPd0JWWhrqMBltlj1KijAZbZctg4UpTVxgaQJ3SwPZCw0zGIsNlYKcGtaFHMRf0zE7xCDXDM/P7C8Jyqk7ZkEgkZ1SzeCUqlx++B9YCbwCrgZeVwZtGJ7ZDM6JdrWfXilcRyTDw64Qlr+MbWiZjU5ESVg1uB57W+ohGHweUhbOEAploDrhxyZR4bY9kGPip1GQwdJhNTimrXgL+ArYA7wmAVYhW4s50cKEZR2+V7zXx3CIZlyRzqm02W3QYsObADyp/0fvC/XTqG6KziRo/c78VD91nX+fvFWiTk7cNlouOc84ghjQwLR04/9tBFlWXnqasCce5kxO6zFNDj5gdEkwtfP6qqFK5Oqh0B/iyaJqmEf7HknK+/2pQdgiPf8p/FzXQXBJNNgc5t+S/EpVLgK+S/rNHdTv+2cO7xOketHO+/gYzjvs32LWtCAAAAABJRU5ErkJggg=="" WIDTH=""24"" HEIGHT=""24"" BORDER=""0"" ALT=""Settings""></A>
<CENTER>
<TABLE WIDTH=""600"" BORDER=""0"" CELLPADDING=""0"" CELLSPACING=""0"">
<TR><TD ALIGN=""LEFT"">
<FONT COLOR=""#000080"" SIZE=""6"" FACE=""Arial, Helvetica""><B>__HEADING__</B></FONT><BR>
<FONT COLOR=""#666666"" SIZE=""2"" FACE=""Arial, Helvetica"">A from-scratch browser for the late-1990s web.</FONT><BR>
<FONT COLOR=""#666666"" SIZE=""2"" FACE=""Arial, Helvetica"">HTML 4.01 &middot; CSS2 &middot; JavaScript &middot; VBScript &middot; Frames &middot; MIDI</FONT>
</TD></TR>
</TABLE>

<BR>

<TABLE ID=""search"" WIDTH=""600"" BORDER=""0"" STYLE=""border: 1px solid #AAB6C5"" CELLPADDING=""10"" CELLSPACING=""0"" BGCOLOR=""#F2F2F2"">
<TR><TD ALIGN=""LEFT"">
<FONT SIZE=""3"" FACE=""Arial, Helvetica""><B>Search with FrogFind</B></FONT><BR>
<FORM ACTION=""http://frogfind.com"" METHOD=""GET"">
<INPUT TYPE=""TEXT"" NAME=""q"" SIZE=""42"" MAXLENGTH=""128""><INPUT TYPE=""SUBMIT"" VALUE=""Search"">
</FORM>
</TD></TR>
</TABLE>

<BR>

<TABLE ID=""explore"" WIDTH=""600"" BORDER=""0"" CELLPADDING=""6"" CELLSPACING=""0"">
<TR><TD ALIGN=""LEFT""><FONT SIZE=""3"" FACE=""Arial, Helvetica""><B>Explore</B></FONT></TD></TR>
<TR><TD ALIGN=""LEFT""><A HREF=""https://web.archive.org/web/19961020015116/http://www3.netscape.com/""><B>Netscape</B></A><BR><FONT SIZE=""2"">Netscape's home page, preserved from October 1996.</FONT></TD></TR>
<TR><TD ALIGN=""LEFT""><A HREF=""https://web.archive.org/web/19961220034419/http://www.ncsa.uiuc.edu/SDG/Software/Mosaic/NCSAMosaicHome.html""><B>NCSA Mosaic</B></A><BR><FONT SIZE=""2"">The Mosaic home page as captured on December 20, 1996.</FONT></TD></TR>
<TR><TD ALIGN=""LEFT""><A HREF=""https://web.archive.org/web/19970414062947/http://www.hendrix.edu/""><B>Hendrix College</B></A><BR><FONT SIZE=""2"">The Hendrix College site as captured on April 14, 1997.</FONT></TD></TR>
</TABLE>

<BR>
<HR WIDTH=""600"" SIZE=""1"">
<FONT SIZE=""2"" COLOR=""#666666"">The Explore links open Wayback Machine captures from 1996 and 1997.</FONT>
__HTML__
</CENTER>
__SCRIPT__
</BODY>
</HTML>";

        return custom.Apply(html);
    }

    private static string Retro96AboutPageHtml()
    {
        using Stream? logoStream = typeof(Form1).Assembly.GetManifestResourceStream("Retro96.assets.logo.png");
        if (logoStream == null)
            throw new FileNotFoundException("The embedded Retro96 logo resource was not found.");

        using var logoData = new MemoryStream();
        logoStream.CopyTo(logoData);
        string logoUri = "data:image/png;base64," + Convert.ToBase64String(logoData.ToArray());

        return "<html><head><title>About Retro96</title></head>" +
            "<body bgcolor=\"#c0c0c0\">" +
            "<center><img src=\"" + logoUri + "\" alt=\"Retro96 logo\"><h2>Retro96 Browser</h2>" +
            "<p>A retro browser for the web as it was in 1999.</p>" +
            "<p><font size=\"-1\" color=\"#606060\">HTML 4.01 · CSS2 · DOM Level 1 · ES3 JavaScript · " +
            "VBScript 5.0</font></p>" +
            "</center></body></html>";
    }

    private static string Retro96WelcomePageHtml() => """
<!DOCTYPE HTML PUBLIC "-//W3C//DTD HTML 4.01 Transitional//EN">
<html>
<head>
<title>Welcome to Retro96</title>
<style type="text/css">
body {
    background-color: #008080;
    color: #20242A;
    font-family: Arial, Helvetica, sans-serif;
    font-size: 10pt;
    margin: 24px;
}

.page {
    width: 740px;
    margin: 0 auto;
    padding: 0;
    background-color: #FFFFFF;
    border: 2px solid #202020;
}

.masthead {
    padding: 20px 24px;
    background-color: #000080;
    color: #FFFFFF;
    border-bottom: 4px solid #FFCC33;
}

.masthead h1 {
    margin: 0;
    font-family: Arial, Helvetica, sans-serif;
    font-size: 25pt;
    color: #FFFFFF;
}

.tagline {
    margin: 5px 0 0 0;
    color: #DDE8FF;
    font-size: 10pt;
}

.content {
    padding: 20px 24px 16px 24px;
}

.intro {
    margin-top: 0;
    font-size: 12pt;
    line-height: 1.5;
}

.section-title {
    margin: 22px 0 8px 0;
    padding-bottom: 5px;
    border-bottom: 2px solid #C8D5E8;
    color: #000080;
    font-size: 15pt;
}

.steps {
    width: 100%;
    border-collapse: collapse;
    border: 1px solid #AAB6C5;
}

.steps td {
    padding: 9px;
    border-bottom: 1px solid #D5DCE5;
    vertical-align: top;
}

.steps .step-name {
    width: 115px;
    background-color: #EEF3FA;
    color: #000080;
}

.tip {
    margin: 12px 0;
    padding: 10px 12px;
    background-color: #EAF5E8;
    border: 1px solid #A8C79F;
    line-height: 1.45;
}

.shortcut {
    font-family: "Courier New", Courier, monospace;
    font-weight: bold;
    color: #000080;
    white-space: nowrap;
}

.small-note {
    color: #555555;
    font-size: 9pt;
}

.home-link {
    margin: 14px 0;
    padding: 12px;
    background-color: #E8F1FF;
    border: 1px solid #9BB6DA;
}

.home-link a {
    color: #000080;
    font-size: 12pt;
    font-weight: bold;
}

a:hover {
    color: #CC3300;
}

.notice {
    margin-top: 18px;
    padding: 10px 12px;
    background-color: #FFF6D8;
    border: 1px solid #D5B85C;
    line-height: 1.45;
}

.footer {
    margin-top: 20px;
    padding-top: 10px;
    border-top: 1px solid #D0D0D0;
    color: #666666;
    font-size: 9pt;
    text-align: center;
}
</style>
</head>
<body>
<div class="page">
<div class="masthead">
<h1>Welcome to Retro96</h1>
<p class="tagline">A browser for exploring the classic web</p>
</div>

<div class="content">
<p class="intro">You're ready to browse. Enter a web address in the bar above and press
<b>Go</b> or Enter. You can also type a few words there to search.</p>

<div class="tip"><b>Quick start:</b> Try a full address such as
<b>https://example.com</b>, or enter a topic to search with your selected search provider.
Use <b>retro96:home</b> in the address bar any time to return to Retro96's home page.</div>

<h2 class="section-title">Getting started</h2>
<table class="steps" border="0" cellpadding="0" cellspacing="0">
<tr>
<td class="step-name"><b>Visit a site</b></td>
<td>Type a site's address in the address bar, then press <b>Go</b> or Enter.
Addresses beginning with <b>www.</b> and local HTML file paths are recognized too.</td>
</tr>
<tr>
<td class="step-name"><b>Search</b></td>
<td>Type words instead of an address and press Enter. Retro96 sends the query to the
search URL configured in <b>File &gt; Preferences</b>.</td>
</tr>
<tr>
<td class="step-name"><b>Go back</b></td>
<td>Use <b>&larr;</b> and <b>&rarr;</b> to move through this window's page history.
Use the <b>History</b> menu to revisit a recent page or open the full history list.</td>
</tr>
<tr>
<td class="step-name"><b>Make it yours</b></td>
<td>Open <b>File &gt; Preferences</b> to set your home page and search provider,
choose an engine profile, and adjust appearance, compatibility, and security.</td>
</tr>
<tr>
<td class="step-name"><b>Save a favorite</b></td>
<td>Choose <b>Bookmarks &gt; Add Bookmark</b> or press
<span class="shortcut">Ctrl+D</span>. Use the Bookmarks menu to revisit or manage saved pages.</td>
</tr>
</table>

<h2 class="section-title">The toolbar and menus</h2>
<table class="steps" border="0" cellpadding="0" cellspacing="0">
<tr><td class="step-name"><b>Back / Forward</b></td><td>Move through pages visited in this window.</td></tr>
<tr><td class="step-name"><b>Reload / Stop</b></td><td>Reload the current page, or stop a page that is still loading.</td></tr>
<tr><td class="step-name"><b>Find</b></td><td>Search for text on the current page. Press <b>F3</b> for the next match or <b>Shift+F3</b> for the previous one.</td></tr>
<tr><td class="step-name"><b>Zoom</b></td><td>Use the <b>−</b>, percentage, and <b>+</b> toolbar buttons to change page zoom. Keyboard: <span class="shortcut">Ctrl+Plus</span>, <span class="shortcut">Ctrl+Minus</span>, and <span class="shortcut">Ctrl+0</span> to reset.</td></tr>
<tr><td class="step-name"><b>Print</b></td><td>Open the print dialog for the current page.</td></tr>
<tr><td class="step-name"><b>Bookmarks</b></td><td>Add or remove the current page, open a saved page, or choose <b>Manage Bookmarks</b>.</td></tr>
<tr><td class="step-name"><b>History</b></td><td>Reopen recent pages, show all history, or clear browsing history.</td></tr>
</table>

<p class="small-note">For the complete shortcut list, choose <b>Help &gt; Keyboard Shortcuts</b>.
For example, <span class="shortcut">Ctrl+F</span> opens Find and <span class="shortcut">Ctrl+J</span> opens Downloads.</p>

<h2 class="section-title">Open, save, and revisit pages</h2>
<p>Open <b>File</b> for more page actions:</p>
<ul>
<li><b>Open Local HTML</b> loads an .html or .htm file from your computer.</li>
<li><b>Open New Window</b> starts another Retro96 window.</li>
<li><b>Save As</b> saves the currently displayed document as an HTML file.</li>
<li><b>Send Page</b> opens your computer's email composer with the page address.</li>
<li><b>Text Size</b> changes text size; page zoom changes the scale of the whole page.</li>
</ul>
<p>Bookmarks are for pages you choose to keep. History records pages you've visited;
open <b>History &gt; Show All History</b> to browse the full list.</p>

<h2 class="section-title">Tune a page to your liking</h2>
<p>In <b>File &gt; Preferences</b>, the tabs offer controls for different needs:</p>
<ul>
<li><b>General:</b> choose the home page and address-bar search provider, toggle images or scripted pop-ups, and set the default zoom.</li>
<li><b>Compatibility:</b> select <b>Retro96 Engine</b>, <b>Internet Explorer 5</b>, or <b>Netscape Navigator 4.7</b>. Some older sites work better with a particular profile; reload after changing it.</li>
<li><b>Appearance:</b> set the canvas background. Page-authored background colors remain in effect when using the default option.</li>
<li><b>Security:</b> choose a trust level. High is strictest and blocks some legacy features; Medium is balanced; Low is intended for trusted pages and allows broader compatibility.</li>
<li><b>Advanced:</b> independently tune stylesheets, frames, forms, scripts, networking, and legacy effects. Settings that conflict with the selected security level may still be blocked.</li>
</ul>
<p>Choose <b>Apply</b> to keep preference changes. If a site looks different after changing its engine or loading options, reload the page.</p>

<h2 class="section-title">If a page doesn't look right</h2>
<ul>
<li>Try another engine profile in <b>Preferences &gt; Compatibility</b>, then reload.</li>
<li>If a page is slow or its images are not needed, turn on <b>File &gt; Text-Only mode</b>. This stops image loading; turn it off to restore images.</li>
<li>Choose <b>Tools &gt; Reload Without Cache</b> to request the page and images again without the current cached resources.</li>
<li>Some older pages need JavaScript, VBScript, or frames enabled in Preferences. These options are configurable, but security settings can take precedence.</li>
<li>Retro96 targets classic web technology. Modern sites may depend on features it does not implement, so they may be incomplete or unusable.</li>
</ul>

<h2 class="section-title">Take a look around</h2>
<div class="home-link">
<a href="retro96://home">Open the Retro96 home page</a><br>
Search the web or explore preserved sites from the 1990s.
</div>

<div class="notice">
<b>Privacy and site behavior:</b> Review the Security and Advanced tabs in Preferences
to control site capabilities such as scripting, cookies, and page requests. Use
<b>Tools &gt; Clear Browser Data</b> to clear browsing history, cookies, and cached page resources.
</div>

<p class="footer">Have fun exploring the web, one old page at a time.<br>
Choose <b>Help &gt; About Retro96</b> for browser information.</p>
</div>
</div>
</body>
</html>
""";

    private SKBitmap LoadEmbeddedAsset(string resourceName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using (Stream? stream = assembly.GetManifestResourceStream(resourceName))
        {
            if (stream == null)
                throw new FileNotFoundException($"Embedded asset not found: {resourceName}");
            return SKBitmap.Decode(stream) ?? throw new InvalidDataException($"Embedded asset could not be decoded: {resourceName}");
        }
    }

    private void LoadThrobberGif()
    {
        try
        {
            using var staticSkia = LoadEmbeddedAsset("Retro96.assets.static.png");
            _staticBitmap = staticSkia.Copy();

            string resourceName = "Retro96.assets.throbber.gif";
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream != null)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                byte[] data = ms.ToArray();
                _throbberDecoded = ImageDecoder.Decode(data, "image/gif");

                if (_throbberDecoded != null && _throbberDecoded.Frames.Count > 1)
                {
                    int interval = _throbberDecoded.DelaysMs.Count > 0
                        ? Math.Max(20, _throbberDecoded.DelaysMs[0])
                        : 100;

                    _throbberTimer = new System.Windows.Forms.Timer { Interval = interval };
                    _throbberTimer.Tick += (s, e) =>
                    {
                        if (!_isLoading) return;
                        _throbberFrameIndex++;
                        if (_throbberBox != null && !_throbberBox.IsDisposed)
                            _throbberBox.Invalidate();
                    };
                    _throbberTimer.Start();
                }
            }
        }
        catch (Exception ex)
        {
            _throbberDiag = "load failed: " + ex.GetType().Name;
            DebugLog.WriteException("LoadThrobberGif", ex);
        }
    }

    private void SetAppIcon()
    {
        try
        {
            using var skiaBmp = LoadEmbeddedAsset("Retro96.assets.logo.png");
            using var ms = new MemoryStream();
            skiaBmp.Encode(SKEncodedImageFormat.Png, 100).SaveTo(ms);
            ms.Position = 0;
            using var bmp = new System.Drawing.Bitmap(ms);
            IntPtr hIcon = bmp.GetHicon();
            Icon = Icon.FromHandle(hIcon);
        }
        catch { }
    }
}