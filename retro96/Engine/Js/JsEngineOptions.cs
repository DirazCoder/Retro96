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
/// Engine-wide execution options. The engine default remains the reference
/// interpreter (differential-test determinism); the shell, tests and
/// benchmarks select tiers programmatically or through environment
/// variables:
///
///   RETRO96_JS_TIER        interpreter | bytecode | jit
///   RETRO96_JIT_THRESHOLD  hot-function threshold (calls + loop back-edges);
///                          1 compiles on the first call (test mode)
/// </summary>
public static class JsEngineOptions
{
    private static JsExecutionTier? _tier;
    private static int? _jitThreshold;
    private static bool _shellDefaultsApplied;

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

    /// <summary>
    /// The browser shell's tier policy, applied once at startup: the
    /// unboxed JIT everywhere, falling back to the bytecode VM only when
    /// the runtime refuses dynamic code (AOT/reflection-free contexts),
    /// and honouring an explicit RETRO96_JS_TIER override. The engine's
    /// own default stays Interpreter so the differential test suites
    /// (Es3Conformance, RetroTests, JsPageTests) keep their reference
    /// baseline unless they opt in — only the shipped host opts into the
    /// faster tiers by default.
    /// </summary>
    public static void ApplyShellDefaults()
    {
        if (_shellDefaultsApplied) return;
        _shellDefaultsApplied = true;
        if (!string.IsNullOrEmpty(Getenv("RETRO96_JS_TIER")))
            return;   // explicit override wins, whatever it says
        if (_tier.HasValue)
            return;   // the host set a tier programmatically before startup
        _tier = System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
            ? JsExecutionTier.Jit
            : JsExecutionTier.Bytecode;
    }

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
