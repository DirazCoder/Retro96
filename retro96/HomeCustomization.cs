namespace Retro96;

using System.Text.RegularExpressions;

/// <summary>
/// The user's changes to retro96:home, stored as the form body the customise page posts.
/// Custom CSS, HTML and script go into the page unescaped on purpose.
/// </summary>
internal sealed class HomeCustomization
{
    private static string FilePath => Path.Combine(BrowserDataPaths.Root, "home.dat");

    private readonly Dictionary<string, string> _fields;

    private HomeCustomization(Dictionary<string, string> fields) => _fields = fields;

    public static HomeCustomization Load()
    {
        try
        {
            return Parse(File.Exists(FilePath) ? File.ReadAllText(FilePath) : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.WriteException("Load home customisation", ex);
            return Parse("");
        }
    }

    public static void Save(string formBody)
    {
        if (Parse(formBody)._fields.ContainsKey("reset"))
        {
            File.Delete(FilePath);
            return;
        }
        Directory.CreateDirectory(BrowserDataPaths.Root);
        File.WriteAllText(FilePath, formBody);
    }

    private static HomeCustomization Parse(string body)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = pair.Split('=', 2);
            fields[Decode(parts[0])] = parts.Length > 1 ? Decode(parts[1]) : "";
        }
        return new HomeCustomization(fields);
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    private string Text(string name, string fallback = "") =>
        _fields.TryGetValue(name, out var value) && value.Length > 0 ? value : fallback;

    // An unchecked box is left out of the post, so absence only means "off" once something is saved.
    private bool Shows(string name) => _fields.Count == 0 || _fields.ContainsKey(name);

    private string Color(string name, string fallback)
    {
        string value = Text(name, fallback).Trim();
        return Regex.IsMatch(value, "^(#[0-9a-fA-F]{6}|[a-zA-Z]+)$") ? value : fallback;
    }

    private static string Escape(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    public string Apply(string template)
    {
        string style = "";
        if (!Shows("search")) style += "#search { display: none; }\n";
        if (!Shows("explore")) style += "#explore { display: none; }\n";
        style += Text("css");

        string script = Text("script");
        if (script.Length > 0)
        {
            string language = Text("language") == "VBScript" ? "VBScript" : "JavaScript";
            script = "<SCRIPT LANGUAGE=\"" + language + "\">\n" + script + "\n</SCRIPT>";
        }

        // One pass, so a placeholder typed into a custom box is left as text.
        return Regex.Replace(template, "__(STYLE|BACKGROUND|TEXT|HEADING|HTML|SCRIPT)__", match =>
            match.Groups[1].Value switch
            {
                "STYLE" => style,
                "BACKGROUND" => Color("background", "#FFFFFF"),
                "TEXT" => Color("text", "#000000"),
                "HEADING" => Escape(Text("heading", "Retro96")),
                "HTML" => Text("html"),
                _ => script
            });
    }

    public string SettingsPage()
    {
        string Box(string name, string label) =>
            "<input type=\"checkbox\" name=\"" + name + "\" value=\"on\"" +
            (Shows(name) ? " checked" : "") + "> " + label;
        string Field(string name, string value) =>
            "<input type=\"text\" name=\"" + name + "\" size=\"24\" value=\"" + Escape(value) + "\">";
        string Area(string name) =>
            "<textarea name=\"" + name + "\" rows=\"6\" cols=\"60\">" + Escape(Text(name)) + "</textarea>";
        string vbs = Text("language") == "VBScript" ? " selected" : "";

        return "<!DOCTYPE HTML PUBLIC \"-//W3C//DTD HTML 4.01 Transitional//EN\">" +
            "<html><head><title>Customise home page</title>" +
            "<style type=\"text/css\">body { font-family: Arial, Helvetica, sans-serif; font-size: 10pt; }</style>" +
            "</head><body bgcolor=\"#FFFFFF\"><h2>Customise your home page</h2>" +
            "<form action=\"retro96:save-home\" method=\"post\">" +
            "<p>Heading<br>" + Field("heading", Text("heading", "Retro96")) + "</p>" +
            "<p>Background colour (name or #RRGGBB)<br>" + Field("background", Color("background", "#FFFFFF")) + "</p>" +
            "<p>Text colour<br>" + Field("text", Color("text", "#000000")) + "</p>" +
            "<p>" + Box("search", "Show search") + "<br>" + Box("explore", "Show Explore links") + "</p>" +
            "<p>Your CSS<br>" + Area("css") + "</p>" +
            "<p>Your HTML (added at the bottom)<br>" + Area("html") + "</p>" +
            "<p>Your script <select name=\"language\"><option value=\"JavaScript\">JavaScript</option>" +
            "<option value=\"VBScript\"" + vbs + ">VBScript</option></select><br>" + Area("script") + "</p>" +
            "<p><input type=\"submit\" value=\"Save\"></p></form>" +
            "<form action=\"retro96:save-home\" method=\"post\">" +
            "<input type=\"hidden\" name=\"reset\" value=\"1\">" +
            "<input type=\"submit\" value=\"Reset to default\"></form>" +
            "<p><a href=\"retro96:home\">Cancel</a></p></body></html>";
    }
}
