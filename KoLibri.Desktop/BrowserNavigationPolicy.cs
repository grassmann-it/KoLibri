
using System.Text;
using System.Text.Json;

namespace KoLibri.Desktop;

public enum BrowserNavigationDecision
{
    /// <summary>Same origin as the relay: load it in the view.</summary>
    Allow,
    /// <summary>Another web site: cancel in the view; open the system browser only after the user confirms.</summary>
    AskExternal,
    /// <summary>Not http(s) at all (javascript:, file:, data:...): cancel, open nothing.</summary>
    Block
}

/// <summary>
/// What the in-app browser may load. The view is pinned to the relay origin; the address bar shows paths only
/// (never the secret token) and accepts only relay paths.
/// </summary>
public static class BrowserNavigationPolicy
{
    public static BrowserNavigationDecision Decide(string relayOrigin, string? url)
    {
        if (string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase)) return BrowserNavigationDecision.Allow;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return BrowserNavigationDecision.Block;
        if (IsSameOrigin(relayOrigin, url)) return BrowserNavigationDecision.Allow;
        return uri.Scheme is "http" or "https" ? BrowserNavigationDecision.AskExternal : BrowserNavigationDecision.Block;
    }

    /// <summary>Path and redacted query for the address bar. The entry URL (which carries the token) shows as its bare path.</summary>
    public static string DisplayPath(string relayOrigin, string? url)
    {
        if (!IsSameOrigin(relayOrigin, url)) return "";
        var uri = new Uri(url!);
        if (uri.AbsolutePath == EntryPath) return "/";
        if (TryExtractMainpaneTarget(uri.PathAndQuery, out var target))
            return RedactUrl(target);
        return RedactUrl(uri.PathAndQuery);
    }

    /// <summary>
    /// Turns text typed in the address bar into a relay path ("adventure.php", "/main.php", or a URL on the relay origin).
    /// Null for anything else, including the entry path and protocol-relative forms.
    /// </summary>
    public static string? ResolveTyped(string relayOrigin, string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        string path;
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!IsSameOrigin(relayOrigin, text)) return null;
            path = new Uri(text).PathAndQuery;
        }
        else path = text.StartsWith('/') ? text : "/" + text;
        if (path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith("/\\", StringComparison.Ordinal)
            || path.Contains("..", StringComparison.Ordinal) || path.Contains(' ', StringComparison.Ordinal)
            || path.StartsWith(EntryPath, StringComparison.Ordinal)) return null;
        return path;
    }

    // Copied from KoLibri.Core (0.5 step 3): the relay's entry path and its address-bar redaction.

    /// <summary>The relay path that carries the one-time token (see <see cref="RelayServer.EntryUri"/>).</summary>
    public const string EntryPath = "/__kolibri/enter";

    /// <summary>Query parameter on /game.php that selects the initial target of the mainpane frame.</summary>
    public const string MainpaneParameter = "__kolibri_mainpane";

    public static bool IsValidMainpaneTarget(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 512) return false;
        if (value[0] != '/' || value.StartsWith("//", StringComparison.Ordinal)) return false;
        foreach (var ch in value)
        {
            if (ch is < (char)0x21 or > (char)0x7E) return false;
            if (ch is '\\' or '"' or '\'' or '<' or '>' or '`') return false;
        }
        if (value.Contains("://", StringComparison.Ordinal)) return false;
        if (HasControlPercentEscape(value)) return false;

        var sep = value.IndexOfAny(['?', '#']);
        var pathPart = sep >= 0 ? value[..sep] : value;
        if (!IsAllowedMainpanePath(pathPart)) return false;
        if (pathPart.Contains('%', StringComparison.Ordinal))
        {
            var decodedPath = DecodePercentAscii(pathPart);
            if (!IsAllowedMainpanePath(decodedPath)) return false;
        }
        return true;
    }

    private static bool IsAllowedMainpanePath(string pathPart)
    {
        if (string.IsNullOrEmpty(pathPart) || pathPart[0] != '/' || pathPart.StartsWith("//", StringComparison.Ordinal))
            return false;
        if (pathPart.Contains('\\', StringComparison.Ordinal))
            return false;
        if (pathPart.Equals("/__kolibri", StringComparison.OrdinalIgnoreCase)
            || pathPart.StartsWith("/__kolibri/", StringComparison.OrdinalIgnoreCase))
            return false;
        if (pathPart.Equals("/game.php", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var segment in pathPart[1..].Split('/'))
        {
            if (segment is "." or "..") return false;
        }
        return true;
    }

    private static bool HasControlPercentEscape(string value)
    {
        for (var i = 0; i + 2 < value.Length; i++)
        {
            if (value[i] != '%') continue;
            var hi = HexDigit(value[i + 1]);
            var lo = HexDigit(value[i + 2]);
            if (hi < 0 || lo < 0) continue;
            var b = (hi << 4) | lo;
            if (b <= 0x1F || b == 0x7F) return true;
            i += 2;
        }
        return false;
    }

    private static string DecodePercentAscii(string input)
    {
        var sb = new StringBuilder(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == '%' && i + 2 < input.Length)
            {
                var hi = HexDigit(input[i + 1]);
                var lo = HexDigit(input[i + 2]);
                if (hi >= 0 && lo >= 0)
                {
                    sb.Append((char)((hi << 4) | lo));
                    i += 2;
                    continue;
                }
            }
            sb.Append(input[i]);
        }
        return sb.ToString();
    }

    private static int HexDigit(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };

    public static bool TryExtractMainpaneTarget(string? rawPathAndQuery, out string? target)
    {
        target = null;
        if (string.IsNullOrEmpty(rawPathAndQuery)) return false;
        var q = rawPathAndQuery.IndexOf('?');
        if (q < 0) return false;
        var pathPart = rawPathAndQuery[..q];
        if (!pathPart.Equals("/game.php", StringComparison.OrdinalIgnoreCase)) return false;

        var hash = rawPathAndQuery.IndexOf('#', q);
        var query = hash >= 0 ? rawPathAndQuery[(q + 1)..hash] : rawPathAndQuery[(q + 1)..];
        string? found = null;
        var count = 0;
        foreach (var part in query.Split('&'))
        {
            if (part.Length == 0) continue;
            var eq = part.IndexOf('=');
            var rawKey = eq >= 0 ? part[..eq] : part;
            string key;
            try { key = Uri.UnescapeDataString(rawKey); }
            catch (UriFormatException) { continue; }
            if (!key.Equals(MainpaneParameter, StringComparison.OrdinalIgnoreCase)) continue;
            count++;
            if (eq < 0) { found = string.Empty; continue; }
            var rawVal = part[(eq + 1)..];
            foreach (var ch in rawVal)
                if (ch is < (char)0x21 or > (char)0x7E) return false;
            try { found = Uri.UnescapeDataString(rawVal); }
            catch (UriFormatException) { return false; }
        }
        if (count != 1 || !IsValidMainpaneTarget(found)) return false;
        target = found;
        return true;
    }

    public static string FramesetPath(string targetPath)
    {
        if (string.Equals(targetPath, "/game.php", StringComparison.OrdinalIgnoreCase))
            return "/game.php";
        if (!IsValidMainpaneTarget(targetPath))
            throw new ArgumentException($"Invalid mainpane target '{targetPath}'.", nameof(targetPath));
        return "/game.php?" + MainpaneParameter + "=" + Uri.EscapeDataString(targetPath);
    }

    public static string MainpaneScript(string path)
    {
        if (!IsValidMainpaneTarget(path))
            throw new ArgumentException($"Invalid mainpane target '{path}'.", nameof(path));
        var p = JsonSerializer.Serialize(path);
        return "(function(p){try{if(location.pathname==='/game.php'){var f=window.frames['mainpane'];"
             + "if(f){f.location.href=p;return 'frame';}}}catch(e){}"
             + "location.href='/game.php?" + MainpaneParameter + "='+encodeURIComponent(p);return 'top';})(" + p + ");";
    }

    public static bool IsGameFramesetUrl(string relayOrigin, string? url)
        => IsSameOrigin(relayOrigin, url)
           && Uri.TryCreate(url, UriKind.Absolute, out var u)
           && u.AbsolutePath.Equals("/game.php", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> SafeLoggedValues = new(StringComparer.OrdinalIgnoreCase)
        { "snarfblat", "action", "whichchoice", "option", "which", "whichitem", "ajax" };

    public static bool IsSameOrigin(string origin, string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && Uri.TryCreate(origin, UriKind.Absolute, out var o)
           && u.Scheme == o.Scheme && u.Host == o.Host && u.Port == o.Port;

    /// <summary>Path plus query where only the safe keys keep their values: "/a.php?pwd=…&amp;action=x".</summary>
    public static string RedactUrl(string? rawUrl)
    {
        if (string.IsNullOrEmpty(rawUrl)) return "";
        var q = rawUrl.IndexOf('?');
        if (q < 0) return rawUrl;
        var parts = rawUrl[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            var kv = p.Split('=', 2);
            if (kv.Length == 1) return kv[0];
            return SafeLoggedValues.Contains(Unescape(kv[0])) ? p : kv[0] + "=…";
        });
        return rawUrl[..q] + "?" + string.Join("&", parts);
    }

    private static string Unescape(string s) { try { return Uri.UnescapeDataString(s.Replace('+', ' ')); } catch { return s; } }
}

/// <summary>
/// Tracks the current mainpane target, redacted address-bar display, and system-browser target across both
/// in-frame JavaScript navigation and full-frameset fallback reloads.
/// </summary>
internal sealed class BrowserAddressState
{
    public string? CurrentMainpanePath { get; private set; }
    public string? LastCompletedUrl { get; private set; }
    public string AddressText { get; private set; } = string.Empty;

    public string RecordMainpaneNavigation(string targetPath)
    {
        if (string.Equals(targetPath, "/game.php", StringComparison.OrdinalIgnoreCase))
        {
            CurrentMainpanePath = null;
            AddressText = "/game.php";
            return "/game.php";
        }
        CurrentMainpanePath = targetPath;
        var redacted = BrowserNavigationPolicy.RedactUrl(targetPath);
        AddressText = redacted;
        return redacted;
    }

    public string? OnNavigationCompleted(string relayOrigin, string? url)
    {
        LastCompletedUrl = url;
        if (!BrowserNavigationPolicy.IsSameOrigin(relayOrigin, url)) return null;
        var uri = new Uri(url!);
        if (uri.AbsolutePath == BrowserNavigationPolicy.EntryPath)
        {
            AddressText = CurrentMainpanePath is { } pending
                ? BrowserNavigationPolicy.RedactUrl(pending)
                : "/";
            return AddressText;
        }
        if (BrowserNavigationPolicy.TryExtractMainpaneTarget(uri.PathAndQuery, out var mpTarget))
        {
            CurrentMainpanePath = mpTarget;
            AddressText = BrowserNavigationPolicy.RedactUrl(mpTarget);
            return AddressText;
        }
        if (uri.AbsolutePath.Equals("/game.php", StringComparison.OrdinalIgnoreCase))
        {
            CurrentMainpanePath = null;
            AddressText = BrowserNavigationPolicy.RedactUrl(uri.PathAndQuery);
            return AddressText;
        }
        CurrentMainpanePath = BrowserNavigationPolicy.IsValidMainpaneTarget(uri.PathAndQuery)
            ? uri.PathAndQuery
            : null;
        var shown = BrowserNavigationPolicy.DisplayPath(relayOrigin, url);
        if (shown.Length > 0) AddressText = shown;
        return shown.Length > 0 ? shown : null;
    }

    public string ResolveSystemBrowserTarget(string relayOrigin, string? addressBoxText)
    {
        var typed = BrowserNavigationPolicy.ResolveTyped(relayOrigin, addressBoxText);
        if (typed is not null && typed != "/")
        {
            if (string.Equals(typed, "/game.php", StringComparison.OrdinalIgnoreCase))
                return "/game.php";
            if (BrowserNavigationPolicy.IsValidMainpaneTarget(typed))
            {
                if (CurrentMainpanePath is { } mp
                    && string.Equals(typed, BrowserNavigationPolicy.RedactUrl(mp), StringComparison.Ordinal)
                    && BrowserNavigationPolicy.IsValidMainpaneTarget(mp))
                    return BrowserNavigationPolicy.FramesetPath(mp);
                return BrowserNavigationPolicy.FramesetPath(typed);
            }
        }
        if (CurrentMainpanePath is { } current && BrowserNavigationPolicy.IsValidMainpaneTarget(current))
            return BrowserNavigationPolicy.FramesetPath(current);
        return "/game.php";
    }

    public void ClearCompletedUrl() => LastCompletedUrl = null;

    public void Reset()
    {
        CurrentMainpanePath = null;
        LastCompletedUrl = null;
        AddressText = string.Empty;
    }
}
