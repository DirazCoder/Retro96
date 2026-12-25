using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Retro96.Engine.Js;

// ─────────────────────────────────────────────────────────────────────────────
// Tokens. Every token carries AfterNewline — true when at least one line
// terminator separated it from the previous token — which is what the
// parser's automatic-semicolon-insertion and restricted productions use.
// ─────────────────────────────────────────────────────────────────────────────

public abstract record JsToken(int Position, int Line, int Column, bool AfterNewline);
public record JsNumberToken(double Value, int Position, int Line, int Column, bool AfterNewline) : JsToken(Position, Line, Column, AfterNewline);
public record JsStringToken(string Value, int Position, int Line, int Column, bool AfterNewline) : JsToken(Position, Line, Column, AfterNewline);
public record JsIdentifierToken(string Name, int Position, int Line, int Column, bool AfterNewline) : JsToken(Position, Line, Column, AfterNewline);
public record JsKeywordToken(string Keyword, int Position, int Line, int Column, bool AfterNewline) : JsToken(Position, Line, Column, AfterNewline);
public record JsPunctuatorToken(string Punctuator, int Position, int Line, int Column, bool AfterNewline) : JsToken(Position, Line, Column, AfterNewline);
public record JsRegexLiteralToken(string Pattern, string Flags, int Position, int Line, int Column, bool AfterNewline) : JsToken(Position, Line, Column, AfterNewline);
public record JsEofToken(int Position, int Line, int Column, bool AfterNewline) : JsToken(Position, Line, Column, AfterNewline);

public class JsLexerException : Exception
{
    public JsLexerException(string message) : base(message) { }
}

/// <summary>
/// Strict ECMAScript 3 (ECMA-262 3rd Edition, Dec 1999) lexer with
/// period-accurate HTML comment tolerance (&lt;!-- and --&gt;).
///
/// Line terminators (\n, \r, \u2028, \u2029) are recorded and surfaced on
/// the following token via AfterNewline so the parser performs ASI and
/// restricted production handling accurately.
/// </summary>
public class JsLexer
{
    private readonly string _source;
    private int _pos;
    private int _line = 1;
    private int _column = 1;
    private JsToken? _previousToken;
    private bool _pendingNewline;

    /// <summary>ES3 §7.5.2 Keywords + §7.8.1/§7.8.2 Literal tokens.</summary>
    private static readonly HashSet<string> _keywords = new(StringComparer.Ordinal)
    {
        "break", "case", "catch", "continue", "default", "delete", "do", "else",
        "false", "finally", "for", "function", "if", "in", "instanceof", "new", "null",
        "return", "switch", "this", "throw", "true", "try", "typeof", "var", "void",
        "while", "with"
    };

    /// <summary>
    /// ES3 §7.5.3 FutureReservedWords — reserved in every identifier
    /// position, though legal as IdentifierName after '.' and in object
    /// literal property names.
    /// Note: "debugger" is a FutureReservedWord in ES3 (became a keyword in ES5).
    /// </summary>
    private static readonly HashSet<string> _futureReserved = new(StringComparer.Ordinal)
    {
        "abstract", "boolean", "byte", "char", "class", "const", "debugger", "double",
        "enum", "export", "extends", "final", "float", "goto", "implements", "import",
        "int", "interface", "long", "native", "package", "private", "protected", "public",
        "short", "static", "super", "synchronized", "throws", "transient", "volatile"
    };

    public JsLexer(string source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    public IReadOnlyList<JsToken> Tokenize()
    {
        var tokens = new List<JsToken>();
        foreach (var t in TokenizeLazy())
            tokens.Add(t);
        return tokens;
    }

    private IEnumerable<JsToken> TokenizeLazy()
    {
        while (true)
        {
            SkipWhitespaceAndComments();

            if (_pos >= _source.Length)
            {
                yield return new JsEofToken(_pos, _line, _column, _pendingNewline);
                yield break;
            }

            bool afterNewline = _pendingNewline;
            _pendingNewline = false;

            int startPos = _pos, startLine = _line, startCol = _column;
            char current = _source[_pos];

            var token = LexOne(startPos, startLine, startCol, afterNewline, current);
            _previousToken = token;
            yield return token;
        }
    }

    private JsToken LexOne(int startPos, int startLine, int startCol, bool afterNewline, char current)
    {
        if (current is '"' or '\'')
            return Reset(LexStringLiteral());

        if (IsDigit(current) || (current == '.' && _pos + 1 < _source.Length && IsDigit(_source[_pos + 1])))
            return Reset(LexNumberLiteral());

        if (IsIdentifierStart(current))
            return Reset(LexIdentifierOrKeyword());

        // ES3 §7.6: UnicodeEscapeSequence starting an IdentifierName
        if (current == '\\' && LooksLikeUnicodeEscapeStart(_pos))
            return Reset(LexIdentifierOrKeyword());

        // ES3 §7.8.5: RegularExpressionLiteral must be checked before '/' punctuator
        if (current == '/' && _pos + 1 < _source.Length &&
            _source[_pos + 1] != '/' && _source[_pos + 1] != '*' &&
            IsRegexContext())
            return Reset(LexRegexLiteral());

        var punct = LexPunctuator();
        if (punct != null)
            return Reset(punct);

        throw new JsLexerException($"Unexpected character '{current}' at line {startLine}, column {startCol}");

        JsToken Reset(JsToken t) => t with
        {
            Position = startPos,
            Line = startLine,
            Column = startCol,
            AfterNewline = afterNewline
        };
    }

    // ── Whitespace and comments (ES3 §7.2, §7.3, §7.4) ────────────────────

    private static bool IsLineTerminator(char c) =>
        c is '\n' or '\r' or '\u2028' or '\u2029';

    private static bool IsWhitespace(char c)
    {
        // ES3 §7.2: <TAB>, <VT>, <FF>, <SP>, <NBSP>, plus Unicode category Zs.
        // Unicode BOM characters are whitespace too: U+FEFF (ZERO WIDTH
        // NO-BREAK SPACE, category Cf) and U+FFFE (noncharacter) are accepted
        // as source whitespace by SpiderMonkey (regress-368516) and a leading
        // U+FEFF byte-order mark must not be a syntax error.
        if (c is '\t' or '\v' or '\f' or ' ' or '\u00A0' or '\uFEFF' or '\uFFFE')
            return true;
        if (c > 0x7F && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator)
            return true;
        return false;
    }

    private void AdvanceLineTerminator()
    {
        _pendingNewline = true;
        if (_source[_pos] == '\r' && _pos + 1 < _source.Length && _source[_pos + 1] == '\n')
            _pos += 2;
        else
            _pos++;
        _line++;
        _column = 1;
    }

    private void SkipWhitespaceAndComments()
    {
        while (_pos < _source.Length)
        {
            char c = _source[_pos];

            if (IsLineTerminator(c))
            {
                AdvanceLineTerminator();
                continue;
            }

            if (IsWhitespace(c))
            {
                _pos++;
                _column++;
                continue;
            }

            // Standard JS comments (// and /* ... */)
            if (c == '/' && _pos + 1 < _source.Length)
            {
                char next = _source[_pos + 1];

                if (next == '/')
                {
                    while (_pos < _source.Length && !IsLineTerminator(_source[_pos]))
                    {
                        _pos++;
                        _column++;
                    }
                    continue;
                }

                if (next == '*')
                {
                    _pos += 2;
                    _column += 2;
                    bool terminated = false;
                    while (_pos < _source.Length)
                    {
                        char cc = _source[_pos];
                        if (cc == '*' && _pos + 1 < _source.Length && _source[_pos + 1] == '/')
                        {
                            _pos += 2;
                            _column += 2;
                            terminated = true;
                            break;
                        }
                        if (IsLineTerminator(cc))
                        {
                            AdvanceLineTerminator();
                        }
                        else
                        {
                            _pos++;
                            _column++;
                        }
                    }
                    if (!terminated)
                        throw new JsLexerException("Unterminated multi-line comment");
                    continue;
                }
            }

            // 1999 era HTML comment wrappers inside <script> blocks:
            // "<!--" acts as a single-line comment anywhere;
            // "-->" acts as a single-line comment at the start of source or after a line terminator.
            if (c == '<' && _pos + 3 < _source.Length &&
                _source[_pos + 1] == '!' && _source[_pos + 2] == '-' && _source[_pos + 3] == '-')
            {
                while (_pos < _source.Length && !IsLineTerminator(_source[_pos]))
                {
                    _pos++;
                    _column++;
                }
                continue;
            }

            if (c == '-' && _pos + 2 < _source.Length &&
                _source[_pos + 1] == '-' && _source[_pos + 2] == '>' &&
                (_pendingNewline || _previousToken == null))
            {
                while (_pos < _source.Length && !IsLineTerminator(_source[_pos]))
                {
                    _pos++;
                    _column++;
                }
                continue;
            }

            break;
        }
    }

    // ── Literals (ES3 §7.8) ───────────────────────────────────────────────

    private JsStringToken LexStringLiteral()
    {
        char quote = _source[_pos];
        _pos++;
        _column++;

        var sb = new StringBuilder();
        while (_pos < _source.Length)
        {
            char c = _source[_pos];

            if (c == quote)
            {
                _pos++;
                _column++;
                return new JsStringToken(sb.ToString(), 0, 0, 0, false);
            }

            if (IsLineTerminator(c))
                throw new JsLexerException("Unterminated string literal (line terminator before closing quote)");

            if (c == '\\')
            {
                _pos++;
                _column++;
                if (_pos >= _source.Length)
                    throw new JsLexerException("Unterminated string escape sequence");

                char esc = _source[_pos];
                switch (esc)
                {
                    case 'n': sb.Append('\n'); _pos++; _column++; break;
                    case 'r': sb.Append('\r'); _pos++; _column++; break;
                    case 't': sb.Append('\t'); _pos++; _column++; break;
                    case 'b': sb.Append('\b'); _pos++; _column++; break;
                    case 'f': sb.Append('\f'); _pos++; _column++; break;
                    case 'v': sb.Append('\v'); _pos++; _column++; break;
                    case '\\': sb.Append('\\'); _pos++; _column++; break;
                    case '\'': sb.Append('\''); _pos++; _column++; break;
                    case '"': sb.Append('"'); _pos++; _column++; break;

                    // LineContinuation (de facto 1999 era / ES3 Annex B)
                    case '\n':
                    case '\r':
                    case '\u2028':
                    case '\u2029':
                        if (esc == '\r' && _pos + 1 < _source.Length && _source[_pos + 1] == '\n')
                            _pos += 2;
                        else
                            _pos++;
                        _line++;
                        _column = 1;
                        break;

                    case 'u':
                        {
                            if (_pos + 4 >= _source.Length)
                                throw new JsLexerException("Invalid unicode escape sequence");
                            string hex = _source.Substring(_pos + 1, 4);
                            if (!IsAllHex(hex))
                                throw new JsLexerException($"Invalid unicode escape \\u{hex}");
                            int code = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                            sb.Append((char)code);
                            _pos += 5;
                            _column += 5;
                            break;
                        }

                    case 'x':
                        {
                            if (_pos + 2 >= _source.Length)
                                throw new JsLexerException("Invalid hex escape sequence");
                            string hex2 = _source.Substring(_pos + 1, 2);
                            if (!IsAllHex(hex2))
                                throw new JsLexerException($"Invalid hex escape \\x{hex2}");
                            int code2 = int.Parse(hex2, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                            sb.Append((char)code2);
                            _pos += 3;
                            _column += 3;
                            break;
                        }

                    case '0':
                        {
                            // ES3 §7.8.4: \0 followed by [0-9] is prohibited in strict ES3,
                            // while Annex B.1.2 (1999 browsers) allows legacy octal escapes (\0..\0377).
                            if (_pos + 1 < _source.Length && _source[_pos + 1] is >= '0' and <= '7')
                            {
                                int val = 0;
                                int digits = 0;
                                while (digits < 3 && _pos + 1 < _source.Length &&
                                       _source[_pos + 1] is >= '0' and <= '7' &&
                                       val * 8 + (_source[_pos + 1] - '0') <= 255)
                                {
                                    _pos++;
                                    _column++;
                                    val = val * 8 + (_source[_pos] - '0');
                                    digits++;
                                }
                                sb.Append((char)val);
                                _pos++;
                                _column++;
                            }
                            else
                            {
                                sb.Append('\0');
                                _pos++;
                                _column++;
                            }
                            break;
                        }

                    case >= '1' and <= '7':
                        {
                            // ES3 Annex B.1.2: OctalEscapeSequence (\1..\377)
                            int val = esc - '0';
                            int digits = 1;
                            while (digits < 3 && _pos + 1 < _source.Length &&
                                   _source[_pos + 1] is >= '0' and <= '7' &&
                                   val * 8 + (_source[_pos + 1] - '0') <= 255)
                            {
                                _pos++;
                                _column++;
                                val = val * 8 + (_source[_pos] - '0');
                                digits++;
                            }
                            sb.Append((char)val);
                            _pos++;
                            _column++;
                            break;
                        }

                    default:
                        // ES3 §7.8.4 NonEscapeCharacter: \q -> q
                        sb.Append(esc);
                        _pos++;
                        _column++;
                        break;
                }
                continue;
            }

            sb.Append(c);
            _pos++;
            _column++;
        }

        throw new JsLexerException("Unterminated string literal");
    }

    private JsNumberToken LexNumberLiteral()
    {
        int start = _pos;

        // HexIntegerLiteral (ES3 §7.8.3)
        if (_source[_pos] == '0' && _pos + 1 < _source.Length &&
            (_source[_pos + 1] is 'x' or 'X'))
        {
            _pos += 2;
            _column += 2;
            int startDigits = _pos;
            while (_pos < _source.Length && IsHexDigit(_source[_pos]))
            {
                _pos++;
                _column++;
            }
            int digits = _pos - startDigits;
            if (digits == 0)
                throw new JsLexerException("Invalid hex number");

            string hexRun = _source.Substring(startDigits, digits);
            double val;
            if (digits <= 15)
            {
                val = (double)Convert.ToUInt64(hexRun, 16);
            }
            else
            {
                var bi = BigInteger.Zero;
                foreach (char c in hexRun)
                    bi = bi * 16 + HexValue(c);
                val = (double)bi;
            }

            if (_pos < _source.Length && (IsIdentifierStart(_source[_pos]) || IsDigit(_source[_pos])))
                throw new JsLexerException("Identifier or digit starts immediately after numeric literal");

            return new JsNumberToken(val, 0, 0, 0, false);
        }

        bool sawDot = false, sawExp = false;
        bool startsWithZero = _source[_pos] == '0';
        bool validOctalDigits = startsWithZero;

        // Integer part
        while (_pos < _source.Length && IsDigit(_source[_pos]))
        {
            if (_source[_pos] is '8' or '9') validOctalDigits = false;
            _pos++;
            _column++;
        }

        // Fraction part
        if (_pos < _source.Length && _source[_pos] == '.')
        {
            sawDot = true;
            _pos++;
            _column++;
            while (_pos < _source.Length && IsDigit(_source[_pos]))
            {
                _pos++;
                _column++;
            }
        }

        // Exponent part
        if (_pos < _source.Length && _source[_pos] is 'e' or 'E')
        {
            int save = _pos, saveCol = _column;
            _pos++;
            _column++;
            if (_pos < _source.Length && _source[_pos] is '+' or '-')
            {
                _pos++;
                _column++;
            }
            if (_pos < _source.Length && IsDigit(_source[_pos]))
            {
                sawExp = true;
                while (_pos < _source.Length && IsDigit(_source[_pos]))
                {
                    _pos++;
                    _column++;
                }
            }
            else
            {
                _pos = save;
                _column = saveCol;
            }
        }

        string text = _source[start.._pos];

        // ES3 §7.8.3: SourceCharacter immediately following a NumericLiteral
        // must not be an IdentifierStart or DecimalDigit.
        if (_pos < _source.Length && (IsIdentifierStart(_source[_pos]) || IsDigit(_source[_pos])))
            throw new JsLexerException("identifier starts immediately after numeric literal");

        // ES3 Annex B.1.1: OctalIntegerLiteral (0[0-7]+)
        if (startsWithZero && !sawDot && !sawExp && text.Length > 1)
        {
            if (validOctalDigits)
            {
                double val = 0;
                foreach (char c in text[1..])
                    val = val * 8 + (c - '0');
                return new JsNumberToken(val, 0, 0, 0, false);
            }
            // Note: In 1999 browsers (NN4/IE5), 08 / 09 fell back to decimal.
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double numVal))
            throw new JsLexerException($"Invalid number {text}");

        return new JsNumberToken(numVal, 0, 0, 0, false);
    }

    private bool LooksLikeUnicodeEscapeStart(int at) =>
        at + 5 < _source.Length &&
        _source[at] == '\\' && _source[at + 1] == 'u' &&
        DecodedEscapeAt(at) is char c && IsIdentifierStart(c);

    private char? DecodedEscapeAt(int at)
    {
        if (at + 5 >= _source.Length || _source[at] != '\\' || _source[at + 1] != 'u')
            return null;

        int value = 0;
        for (int i = 2; i <= 5; i++)
        {
            char h = _source[at + i];
            int d = h switch
            {
                >= '0' and <= '9' => h - '0',
                >= 'a' and <= 'f' => h - 'a' + 10,
                >= 'A' and <= 'F' => h - 'A' + 10,
                _ => -1
            };
            if (d < 0) return null;
            value = value * 16 + d;
        }
        return (char)value;
    }

    private JsToken LexIdentifierOrKeyword()
    {
        var sb = new StringBuilder();
        bool hasEscape = false;

        while (_pos < _source.Length)
        {
            char c = _source[_pos];
            if (sb.Length == 0 ? IsIdentifierStart(c) : IsIdentifierPart(c))
            {
                sb.Append(c);
                _pos++;
                _column++;
            }
            else if (c == '\\' && DecodedEscapeAt(_pos) is char decoded &&
                     (sb.Length == 0 ? IsIdentifierStart(decoded) : IsIdentifierPart(decoded)))
            {
                // ES3 §7.6: UnicodeEscapeSequence in IdentifierName
                sb.Append(decoded);
                hasEscape = true;
                _pos += 6;
                _column += 6;
            }
            else
            {
                break;
            }
        }

        string name = sb.ToString();

        // Note: In ES3 §7.6, escaped reserved words like \u0069f are still
        // treated as identifiers (or SyntaxError in strict contexts) rather
        // than keyword tokens, so only unescaped words match keywords.
        if (!hasEscape && (_keywords.Contains(name) || _futureReserved.Contains(name)))
            return new JsKeywordToken(name, 0, 0, 0, false);

        return new JsIdentifierToken(name, 0, 0, 0, false);
    }

    private JsPunctuatorToken? LexPunctuator()
    {
        char c = _source[_pos];
        char c1 = _pos + 1 < _source.Length ? _source[_pos + 1] : '\0';
        char c2 = _pos + 2 < _source.Length ? _source[_pos + 2] : '\0';

        // Strict ES3 §7.7 Punctuators & DivPunctuators ONLY
        string? p = c switch
        {
            '=' when c1 == '=' && c2 == '=' => "===",
            '=' when c1 == '=' => "==",
            '!' when c1 == '=' && c2 == '=' => "!==",
            '!' when c1 == '=' => "!=",
            '<' when c1 == '<' && c2 == '=' => "<<=",
            '<' when c1 == '<' => "<<",
            '<' when c1 == '=' => "<=",
            '>' when c1 == '>' && c2 == '>' && _pos + 3 < _source.Length && _source[_pos + 3] == '=' => ">>>=",
            '>' when c1 == '>' && c2 == '>' => ">>>",
            '>' when c1 == '>' && c2 == '=' => ">>=",
            '>' when c1 == '>' => ">>",
            '>' when c1 == '=' => ">=",
            '+' when c1 == '+' => "++",
            '+' when c1 == '=' => "+=",
            '-' when c1 == '-' => "--",
            '-' when c1 == '=' => "-=",
            '*' when c1 == '=' => "*=",
            '/' when c1 == '=' => "/=",
            '%' when c1 == '=' => "%=",
            '&' when c1 == '&' => "&&",
            '&' when c1 == '=' => "&=",
            '|' when c1 == '|' => "||",
            '|' when c1 == '=' => "|=",
            '^' when c1 == '=' => "^=",
            '+' or '-' or '*' or '/' or '%' or '=' or '!' or '~' or '&' or '|' or '^'
                 or '<' or '>' or '?' or ':' or '.' or '(' or ')' or '[' or ']'
                 or '{' or '}' or ',' or ';' => c.ToString(),
            _ => null
        };

        if (p == null) return null;

        _pos += p.Length;
        _column += p.Length;
        return new JsPunctuatorToken(p, 0, 0, 0, false);
    }

    private JsRegexLiteralToken LexRegexLiteral()
    {
        _pos++;
        _column++;

        var patternSb = new StringBuilder();
        bool inClass = false;
        bool closed = false;
        while (_pos < _source.Length)
        {
            char c = _source[_pos];
            if (IsLineTerminator(c))
                throw new JsLexerException("Unterminated regex literal");

            if (c == '/' && !inClass)
            {
                _pos++;
                _column++;
                closed = true;
                break;
            }

            if (c == '[') inClass = true;
            else if (c == ']') inClass = false;

            if (c == '\\')
            {
                patternSb.Append(c);
                _pos++;
                _column++;
                if (_pos >= _source.Length)
                    throw new JsLexerException("Unterminated regex literal");
                char next = _source[_pos];
                if (IsLineTerminator(next))
                    throw new JsLexerException("Unterminated regex literal");
                patternSb.Append(next);
                _pos++;
                _column++;
                continue;
            }

            patternSb.Append(c);
            _pos++;
            _column++;
        }

        if (!closed)
            throw new JsLexerException(inClass
                ? "Unterminated character class in regular expression literal"
                : "Unterminated regex literal");

        // ES3 §7.8.5: RegularExpressionFlags :: [empty] | RegularExpressionFlags IdentifierPart
        var flagsSb = new StringBuilder();
        while (_pos < _source.Length && IsIdentifierPart(_source[_pos]))
        {
            char f = _source[_pos];
            if (f is 'g' or 'i' or 'm')
            {
                for (int j = 0; j < flagsSb.Length; j++)
                    if (flagsSb[j] == f)
                        throw new JsLexerException($"invalid regular expression flag {f}");
                flagsSb.Append(f);
                _pos++;
                _column++;
            }
            else
            {
                throw new JsLexerException($"invalid regular expression flag {f}");
            }
        }

        return new JsRegexLiteralToken(patternSb.ToString(), flagsSb.ToString(), 0, 0, 0, false);
    }

    /// <summary>
    /// Determines whether '/' begins a RegularExpressionLiteral vs division/div-assign.
    /// </summary>
    private bool IsRegexContext()
    {
        if (_previousToken == null)
            return true;

        return _previousToken switch
        {
            // Value-producing keywords are followed by division, not regex
            JsKeywordToken { Keyword: "this" or "true" or "false" or "null" } => false,
            JsKeywordToken => true, // return /rx/, typeof /rx/, throw /rx/, in /rx/, etc.
            JsIdentifierToken or JsNumberToken or JsStringToken or JsRegexLiteralToken => false,
            JsPunctuatorToken pt => pt.Punctuator is
                "(" or "[" or "{" or "," or ";" or "!" or "~" or
                "+" or "-" or "*" or "/" or "%" or "=" or "==" or "!=" or
                "===" or "!==" or "<" or ">" or "<=" or ">=" or
                "&&" or "||" or "&" or "|" or "^" or "?" or ":" or
                "<<" or ">>" or ">>>" or "+=" or "-=" or "*=" or "/=" or "%=" or
                "<<=" or ">>=" or ">>>=" or "&=" or "|=" or "^=",
            _ => false
        };
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static bool IsHexDigit(char c) =>
        c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    private static bool IsAllHex(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (!IsHexDigit(s[i])) return false;
        return true;
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => 0
    };

    /// <summary>
    /// ES3 §7.6 IdentifierStart: UnicodeLetter | '$' | '_'
    /// </summary>
    private static bool IsIdentifierStart(char c)
    {
        if (c is '$' or '_') return true;
        if (c <= 0x7F)
            return c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

        return CharUnicodeInfo.GetUnicodeCategory(c) is
            UnicodeCategory.UppercaseLetter or
            UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or
            UnicodeCategory.OtherLetter or
            UnicodeCategory.LetterNumber;
    }

    /// <summary>
    /// ES3 §7.6 IdentifierPart: IdentifierStart | UnicodeCombiningMark |
    /// UnicodeDigit | UnicodeConnectorPunctuation
    /// </summary>
    private static bool IsIdentifierPart(char c)
    {
        if (IsIdentifierStart(c) || IsDigit(c)) return true;
        if (c <= 0x7F) return false;

        return CharUnicodeInfo.GetUnicodeCategory(c) is
            UnicodeCategory.NonSpacingMark or
            UnicodeCategory.SpacingCombiningMark or
            UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.ConnectorPunctuation;
    }
}