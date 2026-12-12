using System.Net;
using System.Text.RegularExpressions;

/// <summary>Plain text of a KoL page for CLI output (riddles, door pictures, results): no markup, no scripts, no session hash.</summary>
internal static partial class PageText
{
    /// <summary>Default length limit of the <c>text</c> field in choice/decision output.</summary>
    internal const int DefaultLimit = 1500;

    [GeneratedRegex(@"<(script|style|head|noscript)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Blocks();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Comments();

    [GeneratedRegex(@"<br\s*/?>|</(p|div|tr|li|h[1-6]|table|center)\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Breaks();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Space();

    // The hash forms the session resolver accepts: pwd/pwdhash with 8+ hex digits in either case (see KolibriSession.GetPasswordHashAsync).
    [GeneratedRegex(@"\b(?:pwd|pwdhash|password|passwordhash)\b\s*[=:]\s*[""']?[0-9a-f]{8,64}\b[""']?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PwdAssignment();

    // Session cookies by name; the value runs to the next separator.
    [GeneratedRegex(@"\b(?:PHPSESSID|appserver|cookie)\b\s*[=:]\s*[""']?[^\s;,""'<&]{6,}[""']?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CookieAssignment();

    [GeneratedRegex(@"\b[0-9a-f]{32}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HashLike();

    [GeneratedRegex(@"<title[^>]*>(?<t>.*?)</title\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TitleTag();

    /// <summary>The page's &lt;title&gt;, plain; null when it has none.</summary>
    internal static string? Title(string? html)
    {
        var match = html is null ? null : TitleTag().Match(html);
        return match is { Success: true } && Plain(match.Groups["t"].Value, 200) is { Length: > 0 } title ? title : null;
    }

    /// <summary>Plain text (already entity-decoded) without session hash assignments (pwd, pwdhash), cookie values or bare 32-digit hashes; for titles and details too.</summary>
    internal static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = PwdAssignment().Replace(text, " ");
        text = CookieAssignment().Replace(text, " ");
        return HashLike().Replace(text, " ");
    }

    /// <summary>Scripts/styles/tags removed, entities decoded, whitespace normalised, session hash removed, cut to <paramref name="limit"/> characters.</summary>
    internal static string Plain(string? html, int limit = DefaultLimit)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var text = Blocks().Replace(html, " ");
        text = Comments().Replace(text, " ");
        text = Breaks().Replace(text, " ");
        text = Tags().Replace(text, " ");
        text = Redact(WebUtility.HtmlDecode(text));
        text = Space().Replace(text, " ").Trim();
        return limit > 0 && text.Length > limit ? text[..Math.Max(0, limit - 1)].TrimEnd() + "…" : text;
    }
}
