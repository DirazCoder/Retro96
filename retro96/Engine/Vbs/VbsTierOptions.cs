namespace Retro96.Engine.Vbs;

/// <summary>
/// Execution tier selection for the Retro96 VBScript engine.
///
/// The tree-walking interpreter is the REFERENCE implementation: its
/// observable behaviour (values, Err state, error numbers/descriptions/
/// sources/lines, terminate order) is the contract the bytecode VM and the
/// JIT must reproduce exactly. Differential testing runs the same scripts
/// under every tier and compares results; a tier only becomes the default
/// once it matches.
///
/// Tiers:
///   Interpreter — the original AST walker (reference, default).
///   Bytecode    — procedures compiled to compact bytecode, run on the VM.
///                 Anything the compiler refuses stays on the interpreter,
///                 each refusal logged and counted.
///   Jit         — the VM plus a DynamicMethod IL tier for hot procedures
///                 (call + loop back-edge counting, on-stack replacement,
///                 guarded fast paths, VM fallback on a failed guard).
/// </summary>
public enum VbsExecutionTier
{
    /// <summary>Tree-walking reference interpreter (the original engine).</summary>
    Interpreter,

    /// <summary>Bytecode compiler + VM, per-procedure fallback to the
    /// interpreter with logged refusals.</summary>
    Bytecode,

    /// <summary>Bytecode VM with the JIT tier enabled for hot procedures.</summary>
    Jit,
}

/// <summary>
/// Engine-wide tier selection. The default remains the reference
/// interpreter; the shell, tests and benchmarks select tiers
/// programmatically or through environment variables:
///
///   RETRO96_VBS_TIER          interpreter | bytecode | jit
///   RETRO96_VBS_JIT_THRESHOLD hot-procedure threshold (calls + loop
///                             back-edges); 1 compiles on first call
/// </summary>
public static class VbsTierOptions
{
    private static VbsExecutionTier? _tier;
    private static int? _jitThreshold;

    /// <summary>The active execution tier. Defaults to the reference
    /// interpreter unless the environment selects another.</summary>
    public static VbsExecutionTier ExecutionTier
    {
        get => _tier ??= ParseTier(Getenv("RETRO96_VBS_TIER"));
        set => _tier = value;
    }

    /// <summary>How hot a procedure must get (call count + loop back-edge
    /// count) before the JIT compiles it. 1 = compile on first call.</summary>
    public static int JitHotThreshold
    {
        get => _jitThreshold ??= ParseThreshold(Getenv("RETRO96_VBS_JIT_THRESHOLD"));
        set => _jitThreshold = value;
    }

    /// <summary>True when the JIT tier participates.</summary>
    public static bool JitEnabled => ExecutionTier == VbsExecutionTier.Jit;

    /// <summary>True when procedures may run on the bytecode VM.</summary>
    public static bool BytecodeEnabled =>
        ExecutionTier is VbsExecutionTier.Bytecode or VbsExecutionTier.Jit;

    /// <summary>The browser shell's tier policy, applied once at startup:
    /// JIT when the runtime supports dynamic code, else the bytecode VM,
    /// honouring an explicit RETRO96_VBS_TIER override. The engine default
    /// stays Interpreter so the differential suites keep their reference
    /// baseline unless they opt in.</summary>
    public static void ApplyShellDefaults()
    {
        if (_shellDefaultsApplied) return;
        _shellDefaultsApplied = true;
        if (!string.IsNullOrEmpty(Getenv("RETRO96_VBS_TIER")))
            return;   // explicit override wins, whatever it says
        if (_tier.HasValue)
            return;   // the host set a tier programmatically before startup
        _tier = System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
            ? VbsExecutionTier.Jit
            : VbsExecutionTier.Bytecode;
    }

    private static bool _shellDefaultsApplied;

    private static VbsExecutionTier ParseTier(string? value)
    {
        switch ((value ?? "").Trim().ToLowerInvariant())
        {
            case "bytecode": return VbsExecutionTier.Bytecode;
            case "jit": return VbsExecutionTier.Jit;
            case "interpreter":
            case "": return VbsExecutionTier.Interpreter;
            default: return VbsExecutionTier.Interpreter;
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
