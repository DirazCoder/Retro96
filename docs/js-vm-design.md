# JS engine tiering: bytecode VM and JIT — design

Status: implemented in phases on top of the tree-walking reference.
Owner file map: `Engine/Js/JsEngineOptions.cs` (tier switch), `Engine/Js/JsValue.cs`
(tagged value), `Engine/Js/JsBytecode.cs` (format + disassembler),
`Engine/Js/JsCompiler.cs` (AST → bytecode), `Engine/Js/JsVm.cs` (the VM),
`Engine/Js/JsJit.cs` (IL tier), `tests/JsBench` (measurements).

## 1. Ground rules

1. **ES3 behaviour is frozen.** Values, error message text, legacy browser
   modes (IE3/IE5/NS4 personas), execution limits (time, heap, call depth),
   DOM bindings, `location = "url"` navigation hooks — all observable
   behaviour of the tree-walking interpreter is the contract.
2. **The tree-walker stays.** It remains selectable
   (`JsEngineOptions.ExecutionTier = Interpreter`, or
   `RETRO96_JS_TIER=interpreter`) forever and is the reference for
   differential testing.
3. **No test is ever weakened.** Gates are: RetroTests (xunit), JsPageTests,
   VbsTests, and the Mozilla legacy suite sweep in `tests/Es3Conformance`
   (baseline on this machine: PASS 1499 / FAIL 3 / CRASH 1-flaky / SKIP 353;
   the 3 FAILs are pre-existing message-text mismatches, recorded in
   `tests/Es3Conformance/results/`).
4. **Speedups are claimed only from Release-build JsBench numbers.**

## 2. Phase 0 — measurements (tree-walker, Release, .NET 11)

| bench (work) | median | alloc/run |
|---|---|---|
| arithmetic (200k loop iters) | 121 ms | 122 MB |
| calls (200k calls) | 491 ms | 479 MB |
| recursion (8 x fib(19)) | 176 ms | 190 MB |
| closures (150k iters, 2 live closures) | 593 ms | 571 MB |
| properties (150k iters, 3 props) | 135 ms | 73 MB |
| globals (200k read+write) | 89 ms | 99 MB |
| arrays (5.1M element ops) | 4346 ms | 1587 MB |
| strings (60k bounded appends) | 49 ms | 59 MB |
| dom (1.5k x 20 img get/set + 12 link reads) | 74 ms | 15 MB |

Top costs, by attribution from the engine code and the allocation meter
(`dotnet-trace` cannot attach in this sandbox; the in-process meter is the
profiler):

1. **Per-call setup** — every script-function call builds a `JsScope`
   (name+value arrays, later a dictionary), an `Arguments` object with a
   property `Dictionary`, an `ArgumentsBinding` registered in two
   `ConditionalWeakTable`s, and index strings for the arguments object:
   ~2.4 KB and ~2.4 µs per call (`calls`, `closures`).
2. **Array element storage** — elements live in the string-keyed property
   `Dictionary`; every indexed get/set parses the key, reformats it
   (`IsArrayIndex` → `index.ToString()`), and probes length: ~850 ns and
   ~310 B per element op (`arrays`).
3. **`JsValue` heap allocation** — numbers outside the −64…1039 instance
   cache each allocate a ~40-byte class instance; arithmetic result chains
   allocate several per expression (~640 B per loop iteration in
   `arithmetic`).
4. **Identifier resolution** — scope-chain walk plus the root window
   fallback on every access (~440 ns/op in `globals`).
5. **AST dispatch** — a pattern-match switch plus a timeout countdown per
   node visited.

## 3. Phase 1 — `JsValue` becomes a tagged struct

**Representation** (file `JsValue.cs`):

```
public readonly struct JsValue
{
    readonly JsType _type;     // Undefined | Null | Boolean | Number | String | Object | Function
    readonly double _number;   // Number payload; Boolean 1.0/0.0
    readonly object? _payload;  // String → string, Object → JsObject, Function → JsFunction
}
```

24 bytes, zero heap allocation per value; −0 keeps its bits (the
`NegativeZero` singleton and the `SmallInts` instance cache are deleted —
they existed to dodge the allocator, which no longer applies).

**Semantics preserved:** `JsType` values, `Type` property, `From(...)`
factories (including `null` string → `""`), all conversions
(`ToNumber`/`ToJsString`/`ToBoolean`/`ToPrimitive`), abstract and strict
equality, number formatting/parsing, `JsObject`/`JsFunction` unchanged.

**Deliberately NOT defined:** `operator ==` / `!=`. With the old class,
`==` was reference equality (and only *worked* because Undefined/True/…
were singletons — nobody may rely on it because identity was never
observable). A struct without `==` makes every existing equality use a
**compile error**, which is how the full caller inventory is produced: the
compiler is the audit. Fixes are mechanical and reviewed by category:
`== JsValue.Undefined` → `.Type == JsType.Undefined` (or `IsUndefined()`
helper), `is null` / `== null` → `Type` checks, `ReferenceEquals` → strict
equality or type checks. `default(JsValue)` / `JsValue?` become
type-Undefined values, which is what `null` meant in practice.

**Affected callers:** every file that mentions `JsValue` — the 11 engine
files, `DomBindings.cs`, `PluginJsValueCodec.cs`, `PluginSandboxProtocol.cs`,
the Java applet bridge, `FormSubmitter.cs`, `FrameLoader.cs`, shell files,
and the test projects that compile engine sources (`JsEngineTests`,
`JsPageTests`, `Es3Conformance`, `RetroTests`, `VisualDiff`). The build
error list after flipping the struct is the authoritative inventory; it is
recorded in the Phase 1 commit.

**Gate:** all suites + conformance sweep green vs baseline; JsBench
re-run (expected: allocation drop everywhere, time drop where numbers
dominate).

## 4. Phase 2 — bytecode VM

**Compiler** (`JsCompiler.cs`): AST → `JsFunctionCode` (per function or
program): flat `byte[]` instructions, `object?[]` constant pool (doubles,
strings, interned identifier descriptors, function prototypes), jump
targets resolved, per-instruction source-position table (kept for the
disassembler and engine diagnostics — the reference interpreter carries no
positions in *runtime error messages*, so none are added: message text is
behaviour), and an exception-handler table.

**Name resolution stays on the `JsScope` chain** — the single most
important design decision. Slot-resolved local environments would be faster
but would diverge on: direct `eval` injecting/deleting bindings, `with`
object environments, `arguments`↔parameter aliasing, `delete` of var vs
implicit global, and the window/global dual-write. Instead each identifier
*access site* carries a cache cell `(scopeDepth, slot, name)` exactly like
the tree-walker's `Identifier.Slot`, revalidated by name on every use and
re-searched on miss. This makes `eval`/`with`/`arguments` correct **in the
VM**, not by fallback.

Frames: the VM builds the *same* per-call environment the tree-walker's
`CallFunction` builds (arguments object + mapped-argument bindings, param
defines, `this` conversion, hoist-plan application, function self-name
binding) — extracted into shared code so the two engines cannot drift.
Control flow (`break`/`continue`/`return`, labels, `switch` fallthrough,
`try/catch/finally` with the reference's flow save/restore semantics) is
bytecode: explicit jumps, handler-table regions, `FINALLY` re-dispatch
ops. With-statements push `JsWithScope` and unwind through the frame's
scope stack on any exit, mirroring the interpreter's `try/finally`.

Property access and calls route through the same helpers as the
tree-walker (`GetProperty`/`SetProperty` with primitive-prototype
handling, `arguments` sync, `location`-assignment navigation hooks,
`UseFunctionObjectAsThis`, direct-vs-indirect `eval` detection) so the
DOM bindings' virtual `Get`/`Set` are honoured bit-for-bit.

**Assignment-before-RHS ordering** (§11.13.1) is preserved by resolving the
target reference into a frame slot before the RHS executes — the same
`sink` trick `ResolveAssignmentSink` performs, without allocating a
closure.

**Per-function fallback:** the compiler refuses nothing in the current
AST grammar; if a construct ever needs different semantics than bytecode
can give, the function is marked interpreter-only and the fallback is
logged (`RETRO96_VM_FALLBACK_LOG=1` → DebugLog) — the mechanism exists
even though the fallback set is currently empty.

**Disassembler:** `JsVm.Disassemble(JsFunctionCode)`; `RETRO96_JS_DISASM=1`
dumps every unit at compile time.

**Differential testing:** every gate suite runs under
`RETRO96_JS_TIER=interpreter` and `RETRO96_JS_TIER=bytecode`; the two
`results.txt` sweeps must have identical categories per test. JsBench
checksums are the third differential (C# twins).

## 5. Phase 3 — bytecode optimisations

Each lands as its own commit, each benchmarked before/after; anything
that does not pay for itself is reverted. Planned in this order:
constant folding at compile time; superinstructions for hot pairs
(load-local + arithmetic, compare + jump, call-common-shapes); inline
caches for property get/set (shape = prototype + property-map identity,
guarded, falling back to the virtual path on miss — DOM wrappers
invalidate by construction); object *shapes* with a fast array-index path
(fixes cost #2: numeric-key dictionary round-trip); double fast paths
for arithmetic (`JsValue` type-tag test instead of `ToNumber`); cheaper
call frames (pooled scope arrays, lazily built arguments object with
`HasArgumentsBinding` still honoured).

## 6. Phase 4 — JIT tier

Status: implemented (owner `Engine/Js/JsJit.cs`, wiring in `JsVm.cs`).

Hotness: per-`JsFunctionCode` counters — function entries and loop
back-edges (`LoopBackedge`; the count is a heuristic — no interlocked, a
torn increment only shifts when compilation fires). Threshold from
`JsEngineOptions.JitHotThreshold` (default 64; `RETRO96_JIT_THRESHOLD=1`
compiles on first call). Steady state is two field reads.

Compilation: `System.Reflection.Emit.DynamicMethod` + `ILGenerator` — a
TEMPLATE JIT emitting IL per bytecode instruction of the same
`JsFunctionCode` the VM runs; no hand-written native code. The emitted
code operates on the VM's own `JsVm.Frame` (same stack array, cells,
scope-push log and timeout countdown), so:

* an exception at any point unwinds to `JsVm.RunJitLoop`, dispatches
  through the compile-time handler table exactly like `RunLoop`, and
  re-enters the compiled code at the handler pc through the entry
  switch — no state lives in IL locals that the VM cannot resume;
* timeout checkpoints and back-edges keep decrementing the same frame
  countdown and call the same `CheckTimeout`, so `JsTimeoutException`
  fires inside compiled code exactly as in the VM;
* on-stack replacement is free: a running VM frame whose back-edge
  crosses the threshold sets `f.Pc` to the loop head and transfers into
  the compiled entry (the entry switch lands mid-function with the
  frame's live stack).

Guarded fast paths (numeric `Binary`/`Compound`, `AddI32`, type tags on
peeked operands) fall back to their helper in place — a guard miss is a
slow path, never a bailout — so there is no wrong-code window around
side effects. Everything else is a call into the JsJit helpers, which
are line-for-line copies of the VM's case bodies over the same
`JsScope`/`JsObject`/interpreter machinery (DOM bindings' virtual
Get/Set included). The full Mozilla sweep under
`interpreter`/`bytecode`/`jit` with identical per-test categories is
the sync gate for those copies.

Tiering policy: small loop-free leaf units refuse compilation (the VM's
optimised switch wins on leaf code — measured on the JsBench `calls`
shape) and run on the VM forever; loops and substantial bodies compile.
Any emitter error refuses the unit (logged like VM fallbacks) — the
function keeps running on the VM.

Debug facilities: `RETRO96_JS_DISASM=1` (bytecode dump, existing),
`RETRO96_JIT_DUMP=dir` (writes the emitted IL for every compiled unit
into a small persisted assembly for ilspy/diff tooling).

Switches: `RETRO96_JS_TIER=jit` enables, `=bytecode` or `=interpreter`
disables (JIT off = pure VM), `RETRO96_JIT_THRESHOLD` tunes. Gates run
all three configurations (jit on default threshold, jit threshold 1,
and the off-tiers from Phase 2/3 gates).

JsBench (Release, .NET 11, median of 7, warmup 2) — the tier chain
end-to-end:

| bench | interpreter | bytecode (Ph.3) | jit (t=64) |
|---|---|---|---|
| arithmetic | 126 ms | 100 ms | 94 ms |
| calls | 190 ms | 169 ms | 172 ms |
| recursion | 56 ms | 62 ms | 59 ms |
| closures | 210 ms | 226 ms | 231 ms |
| properties | 148 ms | 103 ms | 107 ms |
| globals | 93 ms | 79 ms | 77 ms |
| arrays | 4437 ms | 2353 ms | 2359 ms |
| strings | 52 ms | 44 ms | 42 ms |
| dom | 86 ms | 69 ms | 65 ms |

The JIT's wins over the VM are loop-carried work (arithmetic −6%,
strings −5%, dom −5%, recursion −6%); leaf-call and property shapes are
already VM-dominated (shared `CallFunction`/`GetProperty` helpers), and
the leaf policy keeps them from regressing. The big interpreter→tiered
gap is where the story is: `arithmetic` 126→94 ms, `arrays`
4437→2359 ms, `strings` 52→42 ms on this 2-core sandbox.

## 7. Reporting

After every phase: what changed, JsBench before/after table, suite +
conformance results vs baseline, the list of what is unverified, and the
next step. Commits stay small, one step each; build + tests after each.

## 8. The unboxed tier (loop-region specialization)

The Phase 4 JIT was a template JIT: every opcode marshalled tagged
JsValues into the same helpers the VM's switch calls, with the loop
carried through the frame's JsValue[] stack — bytecode-VM speed plus a
per-op f.Pc store. Measured honestly (steady-state mode, §below) it was
worth −5..−33% on loop shapes and nothing elsewhere.

The unboxed tier specializes loop regions whose body is purely local
numeric work:

  region     [head .. back-edge], one back-edge, no nested loop, no
              handler overlap, entry sp 0 (checked at the guard)
  ownership  all name ops in the region (LdName/StName/StNameNoSync/
              StorePrepared/PrepAssign/UpdateName) keyed by NAME — the
              compiler emits a distinct JsNameSite per occurrence, but
              one variable must own exactly one unboxed local
  guard      at the head: sp == 0, per-name probe (exact LdName read
              semantics; must resolve to a Number; must not be an
              arguments-mapped parameter — aliasing refusal), seeds the
              float64 locals; any miss runs the template blocks
  body       abstract-interpreted (sp + per-depth kind lattice
              Tagged/Num/Bool); Num/Bool values live in unboxed IL
              locals, Tagged values stay in the frame stack array;
              bitwise ops go through the shared §9.5 ToInt32 math;
              comparisons and arithmetic are raw IL
  deopt      an op whose operands are not the numeric shape
              materializes the stack, spills the owned variables through
              the shipped store path (StName semantics: scope walk +
              window sync + arguments sync + debug write), and continues
              in the template code — which re-enters the guard on its
              next back-edge
  exit       the loop condition failing (or a branch out) spills the
              owned variables and jumps to the template block
  timeout    Checkpoint/LoopBackedge countdowns sit in their own EH
              block whose catch spills and rethrows — a finally reading
              the loop variables mid-unwind sees current values

Calls, property access, with, for-in, closures, break/continue,
try/catch inside the loop body refuse the specialization at compile
time — those shapes stay on the template emission (which itself is the
VM-shaped fallback for everything).

The transparency rules that made this safe:
  • PrepareDelegate self-verification: every emitted entry is full-JIT'd
    at compile time; IL defects are logged refusals, never mid-page
    InvalidProgramException (the tier-0 JIT is lenient — defects surface
    minutes later when the runtime tiers up).
  • The bench prints tier activity (compiled / refused / spec-regions /
    compiled-runs / osr) — a tier that refuses everything cannot
    masquerade as a slow tier again.

Steady Release numbers, median ms (interpreter / bytecode / template
JIT / unboxed JIT):
  arithmetic 122.4 / 78.3 / 60.7 / 6.3    (unboxed: 9.6x template, 12x VM)
  globals     83.7 / 64.6 / 43.5 / 2.8   (unboxed: 15.7x template, 23x VM)
Non-numeric shapes are unchanged (calls 159.7, properties 80.4,
strings 31.4, dom 63.5 — template-level, as their loops contain ops the
region gate refuses by design). Specialized loops allocate 0.00 MB per
call: the whole iteration runs in float64 locals, no tagging, no
dictionary traffic.

## 9. Steady-state measurement

Cold mode (fresh interpreter per run, timing ExecuteString) charges
parse + tier bookkeeping + JIT emission to every sample — 30-45% of the
reported number on loop benches (arithmetic 94.6ms cold vs 60.7ms
steady, globals 77.1 vs 43.5 for the template tier). --mode steady
defines __benchFn once per bench, warms it, then times N calls of the
same function value through the engine's own call path: measured
throughput is pure execution. Bench bodies are generated from one
(body, result) definition into program form (cold) and fn form (steady)
so both modes verify the same checksums.

## 10. Recursion stack safety (regress-96128-n)

The VM tiers burn several times more .NET stack per JS call than the
tree-walker (fat ExecuteLoop frames; the `new`-constructor shape doubles
the chain again), so runaway recursion could exhaust the real thread
stack before the depth counter fired — a process-killing
StackOverflowException instead of the era's catchable error. The
InternalError limit is now halved on the VM tiers (same error object,
same message) with RuntimeHelpers.EnsureSufficientExecutionStack as a
backstop; js1_5 regress-96128-n passes on all three tiers.
