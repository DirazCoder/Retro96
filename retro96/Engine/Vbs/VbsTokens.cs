using System;
using System.Collections.Generic;

namespace Retro96.Engine.Vbs;

public enum VbsTokenKind { Eof, EndOfLine, Identifier, Keyword, Literal, Punctuator }

public abstract record VbsToken(VbsTokenKind Kind, int Line, int Column);

public sealed record VbsEofToken(int Line, int Column)
    : VbsToken(VbsTokenKind.Eof, Line, Column);

public sealed record VbsEndOfLineToken(int Line, int Column)
    : VbsToken(VbsTokenKind.EndOfLine, Line, Column);

public sealed record VbsIdentifierToken(string Name, int Line, int Column)
    : VbsToken(VbsTokenKind.Identifier, Line, Column)
{
    public string Name { get; } = Name ?? throw new ArgumentNullException(nameof(Name));
}

/// <summary>Keyword is stored UPPERCASE — everything in VBScript is case-insensitive.</summary>
public sealed record VbsKeywordToken(string Keyword, int Line, int Column)
    : VbsToken(VbsTokenKind.Keyword, Line, Column)
{
    public string Keyword { get; } = Keyword ?? throw new ArgumentNullException(nameof(Keyword));
}

public sealed record VbsLiteralToken(VbsVariant Value, int Line, int Column)
    : VbsToken(VbsTokenKind.Literal, Line, Column);

public sealed record VbsPunctToken(string Text, int Line, int Column)
    : VbsToken(VbsTokenKind.Punctuator, Line, Column)
{
    public string Text { get; } = Text ?? throw new ArgumentNullException(nameof(Text));
    public bool SpaceBefore { get; init; }
}

public static class VbsKeywords
{
    public static readonly HashSet<string> All = new(StringComparer.Ordinal)
    {
        "AND", "BYVAL", "BYREF", "CALL", "CASE", "CLASS", "CONST", "DEFAULT",
        "DIM", "DO", "EACH", "ELSE", "ELSEIF", "EMPTY", "END", "EQV", "ERASE",
        "ERROR", "EXIT", "EXPLICIT", "FALSE", "FOR", "FUNCTION", "GET", "GOTO",
        "IF", "IMP", "IN", "IS", "LET", "LOOP", "ME", "MOD", "NEW", "NEXT",
        "NOT", "NOTHING", "NULL", "ON", "OPTION", "OR", "PRESERVE", "PROPERTY",
        "PUBLIC", "PRIVATE", "REDIM", "REM", "RESUME", "SELECT",
        "SET", "STEP", "STOP", "SUB", "THEN", "TO", "TRUE", "UNTIL", "WEND",
        "WHILE", "WITH", "XOR"
    };
}
