using System.Collections.Generic;

namespace Retro96.Engine.Vbs;

public abstract record VbsNode(int Line);
public abstract record VbsStmt(int Line) : VbsNode(Line);
public abstract record VbsExpr(int Line) : VbsNode(Line);

public sealed record VbsScript(IReadOnlyList<VbsStmt> Body);

// ── Statements ──────────────────────────────────────────────────────────────

public sealed record VbsDimStatement(int Line, IReadOnlyList<VbsDimDecl> Decls) : VbsStmt(Line);
public sealed record VbsDimDecl(string Name, IReadOnlyList<VbsExpr> Bounds, bool IsArray);

/// <summary>Module-level `Public` / `Private` variable declarations outside a Class.</summary>
public sealed record VbsModuleVarStatement(int Line, IReadOnlyList<VbsDimDecl> Decls, bool IsPublic) : VbsStmt(Line);

public sealed record VbsConstStatement(int Line, IReadOnlyList<VbsConstDecl> Decls) : VbsStmt(Line);
public sealed record VbsConstDecl(string Name, VbsExpr Value);

public sealed record VbsReDimStatement(int Line, bool Preserve, IReadOnlyList<VbsReDimDecl> Decls) : VbsStmt(Line);
public sealed record VbsReDimDecl(string Name, IReadOnlyList<VbsExpr> Bounds);

public sealed record VbsEraseStatement(int Line, IReadOnlyList<string> Names) : VbsStmt(Line);

/// <summary>IsSet distinguishes `Set x = obj` (object reference) from the
/// implicit Let assignment.</summary>
public sealed record VbsAssignmentStatement(int Line, bool IsSet, VbsExpr Target, VbsExpr Value) : VbsStmt(Line);

/// <summary>Procedure/method call statement (`SubName arg1, arg2` or `Call Obj.Method(arg1)`).
/// ForceByVal is set when the statement form forces by-value evaluation of a single argument.</summary>
public sealed record VbsCallStatement(int Line, VbsExpr Call, bool ForceByVal) : VbsStmt(Line);

public sealed record VbsIfStatement(int Line, IReadOnlyList<VbsIfBranch> Branches, IReadOnlyList<VbsStmt>? ElseBody) : VbsStmt(Line);
public sealed record VbsIfBranch(VbsExpr Condition, IReadOnlyList<VbsStmt> Body);

public sealed record VbsSelectStatement(int Line, VbsExpr Subject,
    IReadOnlyList<VbsSelectCase> Cases, IReadOnlyList<VbsStmt>? ElseBody) : VbsStmt(Line);
public sealed record VbsSelectCase(IReadOnlyList<VbsSelectCaseItem> Items, IReadOnlyList<VbsStmt> Body);

/// <summary>Plain item: Value + nulls. `Case Is &lt;op&gt; x`: IsOperator set.
/// `Case lo To hi`: Value=lo, ToHigh=hi.</summary>
public sealed record VbsSelectCaseItem(VbsExpr Value, string? IsOperator, VbsExpr? ToHigh);

public sealed record VbsForStatement(int Line, string Variable, VbsExpr From, VbsExpr To,
    VbsExpr? Step, IReadOnlyList<VbsStmt> Body) : VbsStmt(Line)
{
    public int NextLine { get; init; }
}
public sealed record VbsForEachStatement(int Line, string Variable, VbsExpr Collection,
    IReadOnlyList<VbsStmt> Body) : VbsStmt(Line);
public sealed record VbsDoLoopStatement(int Line, VbsLoopTest? Top, VbsLoopTest? Bottom,
    IReadOnlyList<VbsStmt> Body) : VbsStmt(Line);
public sealed record VbsLoopTest(VbsExpr Condition, bool Until);
public sealed record VbsWhileStatement(int Line, VbsExpr Condition, IReadOnlyList<VbsStmt> Body) : VbsStmt(Line);

public sealed record VbsSubStatement(int Line, string Name, IReadOnlyList<VbsParam> Params,
    IReadOnlyList<VbsStmt> Body, bool IsFunction) : VbsStmt(Line);
public sealed record VbsParam(string Name, bool ByVal);   // ByRef is the default

// ── VBScript 5.0: With / Class ──────────────────────────────────────────────

public sealed record VbsWithStatement(int Line, VbsExpr Object, IReadOnlyList<VbsStmt> Body) : VbsStmt(Line);

/// <summary>`.Member` shorthand inside a With block — resolved strictly against the
/// innermost active With object (VBScript 5.0 does not fall back to outer With blocks).</summary>
public sealed record VbsWithMemberExpr(int Line, string Member) : VbsExpr(Line);

/// <summary>`Me` — the current class instance inside class code.</summary>
public sealed record VbsMeExpr(int Line) : VbsExpr(Line);

/// <summary>`New ClassName` — construction expression (e.g. `Set x = New Foo`).</summary>
public sealed record VbsNewExpr(int Line, string ClassName) : VbsExpr(Line);

public sealed record VbsClassStatement(int Line, string Name, IReadOnlyList<VbsClassMemberDecl> Members) : VbsStmt(Line);

public abstract record VbsClassMemberDecl(int Line) : VbsNode(Line);

/// <summary>Public/Private field declarations (`Public X, Y` / `Private A()`).
/// Dim without a visibility keyword is accepted as Private (VB6/VBS-style).</summary>
public sealed record VbsClassFieldDecl(int Line, IReadOnlyList<VbsDimDecl> Fields, bool IsPublic) : VbsClassMemberDecl(Line);

public sealed record VbsClassMethodDecl(int Line, string Name, IReadOnlyList<VbsParam> Params,
    IReadOnlyList<VbsStmt> Body, bool IsFunction, bool IsPublic, bool IsDefault = false)
    : VbsClassMemberDecl(Line);

public enum VbsPropertyKind { Get, Let, Set }

/// <summary>Property Get/Let/Set accessor. A Get is function-like: the property
/// name is its implicit return variable. For Let/Set the value being assigned is
/// the LAST parameter. `Exit Property` leaves the accessor.</summary>
public sealed record VbsClassPropertyDecl(int Line, string Name, VbsPropertyKind Kind,
    IReadOnlyList<VbsParam> Params, IReadOnlyList<VbsStmt> Body, bool IsPublic,
    bool IsDefault = false) : VbsClassMemberDecl(Line);

public enum VbsExitKind { Sub, Function, Property, Do, For }
public sealed record VbsExitStatement(int Line, VbsExitKind Kind) : VbsStmt(Line);

/// <summary>ResumeNext = true for `On Error Resume Next`; false for `On Error Goto 0`.</summary>
public sealed record VbsOnErrorStatement(int Line, bool ResumeNext) : VbsStmt(Line);
public sealed record VbsOptionExplicitStatement(int Line) : VbsStmt(Line);
public sealed record VbsNopStatement(int Line) : VbsStmt(Line);   // Stop

// ── Expressions ─────────────────────────────────────────────────────────────

public sealed record VbsLiteralExpr(int Line, VbsVariant Value) : VbsExpr(Line);
public sealed record VbsNameExpr(int Line, string Name) : VbsExpr(Line)
{
    /// <summary>Slot pre-resolution (name→slot tier): index into the
    /// executing frame's slot array when this name is a declared local of
    /// the procedure whose layout id matches. -1 = unresolved; a resolved
    /// slot still falls back to the runtime chain while the slot cell is
    /// null (its Dim has not executed). Written once by VbsSlotResolver;
    /// idempotent because layouts are cached per declaration AST.</summary>
    public int ResolvedSlot = -1;
    public int ResolvedLayoutId;
}

/// <summary>Explicit parentheses — an argument that is ENTIRELY a paren group
/// is passed ByVal even to a ByRef parameter.</summary>
public sealed record VbsParenExpr(int Line, VbsExpr Inner) : VbsExpr(Line);

public sealed record VbsMemberExpr(int Line, VbsExpr Object, string Member) : VbsExpr(Line);

/// <summary>f(args), a(index), obj.Method(args) — resolved at runtime
/// (procedure vs array index vs default property).</summary>
public sealed record VbsInvokeExpr(int Line, VbsExpr Target, IReadOnlyList<VbsExpr> Args) : VbsExpr(Line);

public sealed record VbsUnaryExpr(int Line, string Operator, VbsExpr Operand) : VbsExpr(Line);
public sealed record VbsBinaryExpr(int Line, string Operator, VbsExpr Left, VbsExpr Right) : VbsExpr(Line);

internal static class VbsAst
{
    // parentheses don't stop a literal being one; unary minus does
    public static bool IsLiteral(VbsExpr? e) =>
        e is VbsLiteralExpr || e is VbsParenExpr p && IsLiteral(p.Inner);

    public static int LiteralFlags(bool leftLiteral, VbsExpr? right) =>
        (leftLiteral ? 1 : 0) | (IsLiteral(right) ? 2 : 0);
}
