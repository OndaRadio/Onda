using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace RadioMixer;

// One self-contained document for the Windows launcher and the personal account callback.
// The only HTML fragments supplied by the caller are the launcher's own controls and script.
internal static class AccessPage
{
    private static readonly string Template = ReadTemplate();

    private static string ReadTemplate()
    {
        using var stream = typeof(AccessPage).Assembly.GetManifestResourceStream("ONDA.AccessPage.html")
            ?? throw new InvalidOperationException("Missing ONDA.AccessPage.html");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static string Render(string lang, string title, string state, string heading, string message,
        string nonce = "", string actions = "", string script = "") =>
        Regex.Replace(Template, @"\{\{([a-z]+)\}\}", match => match.Groups[1].Value switch
        {
            "lang" => WebUtility.HtmlEncode(lang),
            "dir" => lang.Equals("he", StringComparison.OrdinalIgnoreCase) ||
                     lang.StartsWith("he-", StringComparison.OrdinalIgnoreCase) ? "rtl" : "ltr",
            "title" => WebUtility.HtmlEncode(title),
            "nonce" => WebUtility.HtmlEncode(nonce),
            "state" => WebUtility.HtmlEncode(state),
            "heading" => WebUtility.HtmlEncode(heading),
            "message" => WebUtility.HtmlEncode(message),
            "actions" => actions,
            "script" => script,
            _ => throw new InvalidOperationException(match.Value)
        });
}
