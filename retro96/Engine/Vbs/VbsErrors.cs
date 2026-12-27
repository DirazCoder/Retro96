using System;
using System.Collections.Generic;

namespace Retro96.Engine.Vbs;

/// <summary>
/// VBScript 5.0 error numbers and standard descriptions.
/// </summary>
public static class VbsErrorNumbers
{
    // Runtime errors
    public const int InvalidProcedureCall = 5;
    public const int Overflow = 6;
    public const int OutOfMemory = 7;
    public const int SubscriptOutOfRange = 9;
    public const int ArrayIsFixedOrLocked = 10;
    public const int DivisionByZero = 11;
    public const int TypeMismatch = 13;
    public const int OutOfStringSpace = 14;
    public const int OutOfStackSpace = 28;
    public const int ObjectVariableNotSet = 91;
    public const int ForLoopNotInitialized = 92;
    public const int InvalidUseOfNull = 94;
    public const int ObjectRequired = 424;
    public const int ActiveXCantCreateObject = 429;
    public const int ObjectDoesntSupport = 438;
    public const int ObjectDoesntSupportAction = 445;
    public const int ArgumentNotOptional = 449;
    public const int WrongNumberOfArguments = 450;
    public const int ObjectNotACollection = 451;
    public const int KeyAlreadyExists = 457;

    // Scripting.Dictionary runtime errors
    public const int ElementNotFound = 32811;
    public const int UnsupportedAutomationType = 458;

    // VBScript.RegExp errors (5017-5021)
    public const int RegExpSyntax = 5017;
    public const int RegExpQuantifier = 5018;
    public const int RegExpClosingParen = 5019;
    public const int RegExpClosingBracket = 5020;
    public const int RegExpRange = 5021;

    // Compile (syntax) errors
    public const int SyntaxError = 1002;
    public const int ExpectedLeftParen = 1005;
    public const int ExpectedRightParen = 1006;
    public const int ExpectedStatement = 1024;
    public const int ExpectedEndOfStatement = 1025;
    public const int ExpectedIdentifier = 1026;
    public const int IdentifierTooLong = 1030;
    public const int InvalidCharacter = 1032;
    public const int NameRedefined = 1041;
    public const int CannotUseParens = 1044;
    public const int VariableNotDefined = 500;

    private static readonly Dictionary<int, string> _descriptions = new()
    {
        [5] = "Invalid procedure call or argument",
        [6] = "Overflow",
        [7] = "Out of memory",
        [9] = "Subscript out of range",
        [10] = "This array is fixed or temporarily locked",
        [11] = "Division by zero",
        [13] = "Type mismatch",
        [14] = "Out of string space",
        [28] = "Out of stack space",
        [91] = "Object variable not set",
        [92] = "For loop not initialized",
        [94] = "Invalid use of Null",
        [424] = "Object required",
        [429] = "ActiveX component can't create object",
        [438] = "Object doesn't support this property or method",
        [445] = "Object doesn't support this action",
        [449] = "Argument not optional",
        [450] = "Wrong number of arguments",
        [451] = "Object not a collection",
        [457] = "This key is already associated with an element of this collection",
        [458] = "Variable uses an Automation type not supported in VBScript",
        [500] = "Variable is not defined",
        [1002] = "Syntax error",
        [1005] = "Expected '('",
        [1006] = "Expected ')'",
        [1024] = "Expected statement",
        [1025] = "Expected end of statement",
        [1026] = "Expected identifier",
        [1030] = "Identifier too long",
        [1032] = "Invalid character",
        [1041] = "Name redefined",
        [1044] = "Cannot use parentheses when calling a Sub",
        [5017] = "Syntax error in regular expression",
        [5018] = "Unexpected quantifier",
        [32811] = "Element not found",
        [5019] = "Expected ']' in regular expression",
        [5020] = "Expected ')' in regular expression",
        [5021] = "Invalid range in character set",
    };

    public static string Describe(int number) =>
        _descriptions.TryGetValue(number, out var d) ? d : $"Runtime error '{number}'";
}

/// <summary>Syntax (compile-time) error with line/column.</summary>
public sealed class VbsSyntaxException : Exception
{
    public int Number { get; }
    public int Line { get; }
    public int Column { get; }

    public VbsSyntaxException(int number, string message, int line, int column)
        : base(message ?? throw new ArgumentNullException(nameof(message)))
    {
        Number = number;
        Line = line;
        Column = column;
    }
}

/// <summary>VBScript runtime error — carries the Err-object state.</summary>
public class VbsRuntimeException : Exception
{
    public int Number { get; }
    public string Description { get; }
    public string ErrSource { get; }
    public int Line { get; }

    public VbsRuntimeException(int number, string description,
                               int line = 0,
                               string? errSource = null)
        : base(description ?? throw new ArgumentNullException(nameof(description)))
    {
        Number = number;
        Description = description;
        Line = line;
        ErrSource = string.IsNullOrWhiteSpace(errSource)
            ? "Microsoft VBScript runtime error"
            : errSource;
    }
}

/// <summary>Engine execution limit — thrown when a script exceeds its time
/// budget (infinite-loop protection). Deliberately NOT a
/// VbsRuntimeException so `On Error Resume Next` cannot swallow it.</summary>
public sealed class VbsTimeoutException : Exception
{
    public VbsTimeoutException()
        : base("Script execution timed out.") { }
}
