// DebugLog lives in Form1.cs (excluded here) — same API, same namespace.
namespace Retro96;

public static class DebugLog
{
    public static void Write(string message) { }
    public static void WritePerformanceOnce(string key, string message) { }
    public static void Note(string note) { }
    public static IDisposable? Time(string label) => null;
    public static void WriteException(string context, Exception ex) { }
    public static readonly bool Enabled = false;
    public static readonly bool JsEnabled = false;
    public static readonly bool JsTraceEnabled = false;
    public static void JsWrite(string message) { }
}
