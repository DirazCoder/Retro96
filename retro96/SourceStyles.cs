using System.Drawing;
using ScintillaNET;

namespace Retro96;

/// <summary>Fonts, colours and lexer setup shared by the page editor and the file viewer.</summary>
internal static class SourceStyles
{
    private static readonly Color Text = Color.FromArgb(30, 35, 42);
    private static readonly Color Keyword = Color.FromArgb(0, 92, 175);
    private static readonly Color Name = Color.FromArgb(121, 82, 16);
    private static readonly Color Literal = Color.FromArgb(163, 21, 21);
    private static readonly Color Comment = Color.FromArgb(0, 128, 0);

    public static void Apply(Scintilla editor, Font font, string lexer)
    {
        editor.LexerName = lexer;
        editor.StyleResetDefault();
        editor.Styles[Style.Default].Font = font.Name;
        editor.Styles[Style.Default].Size = (int)font.Size;
        editor.Styles[Style.Default].ForeColor = Text;
        editor.Styles[Style.Default].BackColor = Color.White;
        editor.StyleClearAll();
        editor.Styles[Style.LineNumber].ForeColor = Color.FromArgb(120, 128, 140);
        editor.Styles[Style.LineNumber].BackColor = Color.FromArgb(245, 247, 250);

        switch (lexer)
        {
            case "hypertext":
                Paint(editor, Keyword, Style.Html.Tag, Style.Html.TagEnd);
                Paint(editor, Name, Style.Html.Attribute, Style.Html.AttributeUnknown);
                Paint(editor, Literal, Style.Html.Value, Style.Html.DoubleString, Style.Html.SingleString);
                Paint(editor, Comment, Style.Html.Comment);
                Paint(editor, Color.FromArgb(176, 75, 120), Style.Html.Entity);
                break;
            case "css":
                Paint(editor, Keyword, Style.Css.Tag, Style.Css.Class, Style.Css.Id, Style.Css.PseudoClass, Style.Css.Directive);
                Paint(editor, Name, Style.Css.Identifier);
                Paint(editor, Literal, Style.Css.Value, Style.Css.DoubleString, Style.Css.SingleString);
                Paint(editor, Comment, Style.Css.Comment);
                break;
            case "cpp":
                editor.SetKeywords(0, "break case catch continue default delete do else false finally for function if in " +
                                      "instanceof new null return switch this throw true try typeof var void while with");
                Paint(editor, Keyword, Style.Cpp.Word);
                Paint(editor, Literal, Style.Cpp.String, Style.Cpp.Character, Style.Cpp.Regex, Style.Cpp.Number);
                Paint(editor, Comment, Style.Cpp.Comment, Style.Cpp.CommentLine, Style.Cpp.CommentDoc);
                break;
            case "vbscript":
                editor.SetKeywords(0, "and as byref byval call case class const dim do each else elseif empty end exit false " +
                                      "for function if in is loop mod new next not nothing null on option or private public " +
                                      "redim resume select set sub then to true until wend while with xor");
                Paint(editor, Keyword, Style.Vb.Keyword);
                Paint(editor, Literal, Style.Vb.String, Style.Vb.Number);
                Paint(editor, Comment, Style.Vb.Comment);
                break;
        }
    }

    private static void Paint(Scintilla editor, Color color, params int[] styles)
    {
        foreach (int style in styles) editor.Styles[style].ForeColor = color;
    }
}
