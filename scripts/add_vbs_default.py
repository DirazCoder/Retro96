#!/usr/bin/env python3
"""VBScript 5.0 'Public Default' members (checklist §12c).

Era semantics: a class may mark ONE Function or Property Get as the default
member. Then:
  - obj(args)        -> invokes the default member (call-on-object)
  - x = obj          -> reads the default member with no args (implicit Let)
  - obj = value      -> assigns through a Default Property Let when present
This shell's dispatch path: TryInvokeDefault for calls, TryGetDefault /
TrySetDefault for implicit reads/writes (TryDefault in the interpreter).

Changes:
1) Parser: after visibility, accept the DEFAULT keyword on Sub/Function and
   Property Get; carry IsDefault on VbsClassMethodDecl / VbsClassPropertyDecl.
2) VbsClassObject: track the default member; implement TryGetDefault (no-arg
   default Function/Get), TrySetDefault (default Property Let), TryInvokeDefault
   (default member invoked with args).
"""
import re

# ── AST ────────────────────────────────────────────────────────────────
P = 'retro96/Engine/Vbs/VbsAst.cs'
s = open(P).read()
old = '''public sealed record VbsClassMethodDecl(int Line, string Name, IReadOnlyList<VbsParam> Params,
    IReadOnlyList<VbsStmt> Body, bool IsFunction, bool IsPublic) : VbsClassMemberDecl(Line);'''
new = '''public sealed record VbsClassMethodDecl(int Line, string Name, IReadOnlyList<VbsParam> Params,
    IReadOnlyList<VbsStmt> Body, bool IsFunction, bool IsPublic, bool IsDefault = false)
    : VbsClassMemberDecl(Line);'''
assert old in s
s = s.replace(old, new)

old2 = '''public sealed record VbsClassPropertyDecl(int Line, string Name, VbsPropertyKind Kind,
    IReadOnlyList<VbsParam> Params, IReadOnlyList<VbsStmt> Body, bool IsPublic) : VbsClassMemberDecl(Line);'''
new2 = '''public sealed record VbsClassPropertyDecl(int Line, string Name, VbsPropertyKind Kind,
    IReadOnlyList<VbsParam> Params, IReadOnlyList<VbsStmt> Body, bool IsPublic,
    bool IsDefault = false) : VbsClassMemberDecl(Line);'''
assert old2 in s
s = s.replace(old2, new2)
open(P, 'w').write(s)

# ── Parser ─────────────────────────────────────────────────────────────
P2 = 'retro96/Engine/Vbs/VbsParser.cs'
t = open(P2).read()
old3 = '''        if (CheckKw("SUB") || CheckKw("FUNCTION"))
        {
            bool isFunction = CheckKw("FUNCTION");
            // Methods/properties default to Public when the keyword is omitted
            // (fields default to Private — see below).
            var sub = (VbsSubStatement)ParseProcedure(Peek().Line, isFunction);
            return new VbsClassMethodDecl(sub.Line, sub.Name, sub.Params, sub.Body,
                sub.IsFunction, sawVisibility ? isPublic : true);
        }

        if (CheckKw("PROPERTY"))
            return ParsePropertyDecl(line, sawVisibility ? isPublic : true);'''
new3 = '''        // VBScript 5.0: 'Public Default' marks the class's default member
        // (one Function, or Property Get with no args).
        bool isDefault = false;
        if (CheckKw("DEFAULT"))
        {
            if (!isPublic)
                throw Syntax(VbsErrorNumbers.SyntaxError,
                    "'Default' members must be Public", line, col);
            isDefault = true;
            Advance();
        }

        if (CheckKw("SUB") || CheckKw("FUNCTION"))
        {
            bool isFunction = CheckKw("FUNCTION");
            // Methods/properties default to Public when the keyword is omitted
            // (fields default to Private — see below).
            var sub = (VbsSubStatement)ParseProcedure(Peek().Line, isFunction);
            if (isDefault && !isFunction)
                throw Syntax(VbsErrorNumbers.SyntaxError,
                    "'Default' must mark a Function or Property Get", sub.Line, 1);
            return new VbsClassMethodDecl(sub.Line, sub.Name, sub.Params, sub.Body,
                sub.IsFunction, sawVisibility ? isPublic : true, isDefault);
        }

        if (CheckKw("PROPERTY"))
            return ParsePropertyDecl(line, sawVisibility ? isPublic : true, isDefault);'''
assert old3 in t, "member parse anchor"
t = t.replace(old3, new3)

old4 = '''    private VbsClassPropertyDecl ParsePropertyDecl(int line, bool isPublic)
    {
        Advance();   // Property'''
new4 = '''    private VbsClassPropertyDecl ParsePropertyDecl(int line, bool isPublic, bool isDefault = false)
    {
        Advance();   // Property'''
assert old4 in t, "property decl sig"
t = t.replace(old4, new4)

# Find where the property decl is CONSTRUCTED to pass isDefault; look at the
# end of ParsePropertyDecl.
m = re.search(r'new VbsClassPropertyDecl\(([^;]+)\);', t)
assert m, "property construction"
args = m.group(1)
if 'isDefault' not in args:
    t = t.replace('new VbsClassPropertyDecl(' + args + ');',
                  'new VbsClassPropertyDecl(' + args + ', isDefault);')
open(P2, 'w').write(t)
print("parser accepts Public Default")
