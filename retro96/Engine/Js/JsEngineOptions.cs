namespace Retro96.Engine.Js;

/// <summary>
/// Execution tier selection for the Retro96 JavaScript engine.
///
/// The tree-walking interpreter is the REFERENCE implementation: its
/// observable behaviour (values, error messages, execution limits, DOM
/// bindings) is the contract the bytecode VM and the JIT must reproduce
/// exactly. Differential testing runs the same scripts under every tier and
/// compares results; a tier only becomes the default once it matches.
///
/// Tiers:
///   Interpreter — the original AST walker (reference).
///   Bytecode    — AST compiled to compact bytecode, run on the stack VM.
///   Jit         — bytecode VM plus a DynamicMethod IL tier for hot
///                 functions (call/back-edge counting, guarded
///                 specialisation, VM fallback on a failed guard).
/// </summary>
public enum JsExecutionTier
{
    /// <summary>Tree-walking reference interpreter (the original engine).</summary>
    Interpreter,

    /// <summary>Bytecode compiler + stack VM. Falls back to the interpreter
    /// per-function for constructs the compiler defers, logging each
    /// fallback.</summary>
    Bytecode,

    /// <summary>Bytecode VM with the JIT tier enabled for hot functions.</summary>
    Jit,
}

/// <summary>
/// Engine-wide execution options. Defaults keep the historical
/// tree-walking interpreter; the shell, tests and benchmarks can opt into
/// the newer tiers programmatically or through environment variables:
///
///   RETRO96_JS_TIER        interpreter | bytecode | jit
///   RETRO96_JIT_THRESHOLD  hot-function threshold (calls + loop back-edges);
///                          1 compiles on the first call (test mode)
/// </summary>
public static class JsEngineOptions
{
    private static JsExecutionTier? _tier;
    private static int? _jitThreshold;

    /// <summary>The active execution tier. Defaults to the reference
    /// interpreter unless the environment selects another.</summary>
    public static JsExecutionTier ExecutionTier
    {
        get => _tier ??= ParseTier(Getenv("RETRO96_JS_TIER"));
        set => _tier = value;
    }

    /// <summary>How hot a function must get (call count + loop back-edge
    /// count) before the JIT compiles it. 1 = compile on first call.</summary>
    public static int JitHotThreshold
    {
        get => _jitThreshold ??= ParseThreshold(Getenv("RETRO96_JIT_THRESHOLD"));
        set => _jitThreshold = value;
    }

    /// <summary>True when the JIT tier participates (Bytecode tier + hot
    /// function compilation).</summary>
    public static bool JitEnabled => ExecutionTier == JsExecutionTier.Jit;

    /// <summary>When ExecutionTier is Bytecode/Jit this is false and the
    /// engine runs everything through the tree-walking reference.</summary>
    public static bool InterpreterOnly => ExecutionTier == JsExecutionTier.Interpreter;

    private static JsExecutionTier ParseTier(string? value)
    {
        switch ((value ?? "").Trim().ToLowerInvariant())
        {
            case "bytecode": return JsExecutionTier.Bytecode;
            case "jit": return JsExecutionTier.Jit;
            case "interpreter":
            case "": return JsExecutionTier.Interpreter;
            default:
                return JsExecutionTier.Interpreter;
        }
    }

    private static int ParseThreshold(string? value)
    {
        if (int.TryParse((value ?? "").Trim(), out int t) && t >= 1)
            return t;
        return 64;
    }

    private static string? Getenv(string name) =>
        System.Environment.GetEnvironmentVariable(name);
}
