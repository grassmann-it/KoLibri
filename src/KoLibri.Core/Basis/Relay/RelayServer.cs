using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KoLibri.Core.Basis;

public sealed class RelayOptions
{
    public int Port { get; init; }
    public string KolCookie { get; init; } = "";
    public string SessionUserAgent { get; init; } = "";
    public bool BrowserUserAgent { get; init; }
    public Action<string> Log { get; init; } = _ => { };
    public Action<string> Console { get; init; } = _ => { };
    /// <summary>
    /// Optional per-request check that the login this relay was started with is still the stored one.
    /// Returns null when fine, else a short message; the request is then refused (409) and nothing is sent upstream.
    /// </summary>
    public Func<Task<string?>>? SessionCheck { get; init; }
    public TimeSpan UpstreamTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public int MaxConcurrency { get; init; } = 8;
    public TimeSpan ConcurrencyWait { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Text responses larger than this are passed through unmodified (streamed).</summary>
    public int MaxRewriteBytes { get; init; } = 2 * 1024 * 1024;
    /// <summary>Form bodies up to this size are buffered to log field names; larger ones are streamed.</summary>
    public int MaxFormLogBytes { get; init; } = 256 * 1024;
    public long MaxRequestBodyBytes { get; init; } = 16L * 1024 * 1024;
    public string KolOrigin { get; init; } = "https://www.kingdomofloathing.com";
}

/// <summary>
/// Local reverse proxy for the user's own browser. Security model: it binds 127.0.0.1 only, accepts only the exact
/// Host "127.0.0.1:PORT" (DNS rebinding), and requires a per-run session cookie (SameSite=Strict, HttpOnly) that is only
/// handed out for the secret token in the first URL. Cross-site Origin/Referer/Sec-Fetch-Site are rejected.
/// Known limit: browsers share cookies between ports of the same host, so another local server on a different
/// 127.0.0.1 port would receive the (random-named, HttpOnly) cookie if you browsed to it. A per-run
/// "&lt;random&gt;.localhost" origin was evaluated and rejected: HttpListener answers 404 for Host values outside its
/// prefixes and resolves a named prefix through DNS (it came back as ::1 first), so the relay would not reliably
/// listen on IPv4 loopback only. Do not browse other local servers with the relay tab's browser profile open.
/// </summary>
public sealed class RelayServer : IDisposable
{
    public const string EntryPath = "/__kolibri/enter";
    public const string MainpaneParameter = "__kolibri_mainpane";

    private readonly record struct FrameAttribute(string Name, string Value, int Start, int End);

    private static readonly HashSet<string> SafeLoggedValues = new(StringComparer.OrdinalIgnoreCase)
        { "snarfblat", "action", "whichchoice", "option", "which", "whichitem", "ajax" };

    // Only these request headers are forwarded to KoL (plus Content-Type for bodies, Cookie and User-Agent set by us).
    private static readonly string[] ForwardedRequestHeaders =
        ["Accept", "Accept-Language", "Referer", "Origin", "X-Requested-With", "If-None-Match", "If-Modified-Since"];

    // Header values that may appear in the log; every other forwarded header is logged by name only.
    private static readonly HashSet<string> SafeLoggedHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "Accept", "Accept-Language", "X-Requested-With" };

    private static readonly HashSet<string> DroppedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "set-cookie", "content-length", "content-encoding", "transfer-encoding", "connection", "keep-alive", "proxy-authenticate" };

    private static readonly HashSet<string> RewritableTypes = new(StringComparer.OrdinalIgnoreCase)
        { "text/html", "text/javascript", "application/javascript", "text/css" };

    private readonly HttpClient _upstream;
    private readonly RelayOptions _o;
    private readonly HttpListener _listener = new();
    private readonly SemaphoreSlim _slots;
    private readonly string _cookieName;
    private readonly byte[] _tokenBytes;
    private readonly byte[] _sessionBytes;
    private readonly Uri _kol;
    private bool _started;

    public RelayServer(HttpClient upstream, RelayOptions options)
    {
        _upstream = upstream; _o = options;
        _slots = new SemaphoreSlim(Math.Max(1, options.MaxConcurrency));
        // Random per run: a fixed or port-derived name would be predictable, and browsers send
        // 127.0.0.1 cookies to every port of that host, so the name alone isolates nothing.
        // Exact Host-port matching, HttpOnly and SameSite=Strict are the real boundary.
        _cookieName = "kolibri_relay_" + RandomSecret()[..12];
        _kol = new Uri(options.KolOrigin);
        Token = RandomSecret();
        var session = RandomSecret();
        _tokenBytes = Encoding.ASCII.GetBytes(Token);
        _sessionBytes = Encoding.ASCII.GetBytes(session);
        SessionCookieValue = session;
    }

    public string Token { get; }
    /// <summary>Value of the cookie the relay issues after a valid token (exposed for tests).</summary>
    public string SessionCookieValue { get; }
    public string CookieName => _cookieName;
    public string Origin => $"http://127.0.0.1:{_o.Port}";
    public string EntryUrl(string next) => $"{Origin}{EntryPath}?t={Token}&next={Uri.EscapeDataString(next)}";

    public void Start()
    {
        _listener.Prefixes.Add(Origin + "/");
        try { _listener.Start(); _started = true; }
        catch (HttpListenerException ex)
        {
            throw new InvalidOperationException(
                $"Cannot listen on {Origin}/ ({(ex.Message.Contains("use", StringComparison.OrdinalIgnoreCase) ? "port in use" : "listen failed")}). " +
                "Pick another port with --port (the default 8766 avoids the MCP server's 8765).", ex);
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var reg = ct.Register(() => { try { _listener.Stop(); } catch { } });
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(ctx, ct));
        }
    }

    public void Dispose()
    {
        if (_started) { try { _listener.Stop(); } catch { } }
        _listener.Close();
        _slots.Dispose();
    }

    // ---------------------------------------------------------------- redaction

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

    private static string RedactLocation(string? location)
    {
        if (location is null) return "";
        // keep only host/path/safe query; fragments can carry anything
        var hash = location.IndexOf('#');
        return RedactUrl(hash >= 0 ? location[..hash] : location);
    }

    // ---------------------------------------------------------------- authorization

    private enum Denial { None, Host, Method, NoSession, CrossSite }

    private bool IsExactAuthority(HttpListenerRequest req)
        => string.Equals(req.Headers["Host"], $"127.0.0.1:{_o.Port}", StringComparison.OrdinalIgnoreCase);

    private bool HasSession(HttpListenerRequest req)
    {
        var header = req.Headers["Cookie"];
        if (string.IsNullOrEmpty(header)) return false;
        foreach (var part in header.Split(';'))
        {
            var kv = part.Trim().Split('=', 2);
            if (kv.Length == 2 && kv[0] == _cookieName && FixedEquals(Encoding.ASCII.GetBytes(kv[1]), _sessionBytes))
                return true;
        }
        return false;
    }

    private static bool FixedEquals(byte[] a, byte[] b) => a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);

    private bool IsSameOrigin(string? value)
        => value is not null && Uri.TryCreate(value, UriKind.Absolute, out var u)
           && u.Scheme == "http" && u.Host == "127.0.0.1" && u.Port == _o.Port;

    private Denial CheckRequest(HttpListenerRequest req)
    {
        if (!IsExactAuthority(req)) return Denial.Host;
        var method = req.HttpMethod.ToUpperInvariant();
        if (method is not ("GET" or "HEAD" or "POST")) return Denial.Method;
        if (!HasSession(req)) return Denial.NoSession;
        var site = req.Headers["Sec-Fetch-Site"];
        if (site is not null && site is not ("same-origin" or "none")) return Denial.CrossSite;
        var origin = req.Headers["Origin"];
        if (origin is not null && !IsSameOrigin(origin)) return Denial.CrossSite;
        var referer = req.Headers["Referer"];
        if (referer is not null && !IsSameOrigin(referer)) return Denial.CrossSite;
        // Unsafe methods must prove their origin (browsers always send Origin or Sec-Fetch-Site on POST).
        if (method == "POST" && origin is null && site is null) return Denial.CrossSite;
        return Denial.None;
    }

    // ---------------------------------------------------------------- handling

    private sealed class ClientAbortException(Exception inner) : Exception("client aborted", inner);

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken stop)
    {
        var req = ctx.Request; var res = ctx.Response;
        var started = DateTimeOffset.Now;
        var method = req.HttpMethod;
        var path = RedactUrl(req.RawUrl);
        string outcome = "ok"; int status = 0; long bytes = 0; string? location = null;
        Dictionary<string, string>? fields = null; Dictionary<string, string>? sentHeaders = null;
        var acquired = false;
        try
        {
            var path0 = req.Url?.AbsolutePath ?? "";
            if (path0 == EntryPath && IsExactAuthority(req) && req.HttpMethod is "GET")
            {
                path = EntryPath;
                status = HandleEntry(req, res, out outcome);
                return;
            }
            var denial = CheckRequest(req);
            if (denial != Denial.None)
            {
                outcome = "denied:" + denial;
                status = denial switch { Denial.Method => 405, Denial.NoSession => 403, _ => 403 };
                await WriteTextAsync(res, status, denial == Denial.NoSession
                    ? "Forbidden. Open the URL printed by 'kolibri relay' in this browser first."
                    : "Forbidden.");
                return;
            }
            if (req.RawUrl is null || !req.RawUrl.StartsWith('/') || req.RawUrl.StartsWith("//") || req.RawUrl.StartsWith("/\\"))
            {
                outcome = "denied:path"; status = 400; await WriteTextAsync(res, 400, "Bad request."); return;
            }
            TryParseMainpane(req.RawUrl, out var upstreamRawUrl, out var mainpaneTarget, out var mainpaneInvalid);
            if (mainpaneInvalid)
            {
                outcome = "denied:mainpane"; status = 400; await WriteTextAsync(res, 400, "Bad request."); return;
            }
            if (req.ContentLength64 > _o.MaxRequestBodyBytes)
            {
                outcome = "denied:too-large"; status = 413; await WriteTextAsync(res, 413, "Request too large."); return;
            }
            if (_o.SessionCheck is { } check)
            {
                string? stale;
                try { stale = await check().ConfigureAwait(false); }
                catch { stale = "The stored login could not be read. Close this tab and open the browser again."; }
                if (stale is not null)
                {
                    outcome = "denied:session-changed"; status = 409;
                    await WriteTextAsync(res, 409, stale); return;
                }
            }
            acquired = await _slots.WaitAsync(_o.ConcurrencyWait, stop).ConfigureAwait(false);
            if (!acquired)
            {
                outcome = "busy"; status = 503; res.AddHeader("Retry-After", "5");
                await WriteTextAsync(res, 503, "Relay busy."); return;
            }

            var target = new Uri(_kol, upstreamRawUrl);
            if (!string.Equals(target.Host, _kol.Host, StringComparison.OrdinalIgnoreCase))
            {
                outcome = "denied:path"; status = 400; await WriteTextAsync(res, 400, "Bad request."); return;
            }
            using var outgoing = new HttpRequestMessage(new HttpMethod(req.HttpMethod), target);
            sentHeaders = new Dictionary<string, string>();
            foreach (var name in ForwardedRequestHeaders)
            {
                var v = req.Headers[name];
                if (v is null) continue;
                v = RewriteForwardedHeader(name, v);
                if (outgoing.Headers.TryAddWithoutValidation(name, v))
                    sentHeaders[name] = SafeLoggedHeaders.Contains(name) ? v : "…";
            }
            var ua = _o.BrowserUserAgent ? req.Headers["User-Agent"] : _o.SessionUserAgent;
            if (!string.IsNullOrEmpty(ua)) { outgoing.Headers.TryAddWithoutValidation("User-Agent", ua); sentHeaders["User-Agent"] = "…"; }
            outgoing.Headers.TryAddWithoutValidation("Cookie", _o.KolCookie);

            if (req.HasEntityBody)
            {
                var contentType = req.ContentType;
                var isForm = (contentType ?? "").StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
                if (isForm && req.ContentLength64 >= 0 && req.ContentLength64 <= _o.MaxFormLogBytes)
                {
                    using var ms = new MemoryStream();
                    await req.InputStream.CopyToAsync(ms, stop).ConfigureAwait(false);
                    var body = ms.ToArray();
                    outgoing.Content = new ByteArrayContent(body);
                    fields = ParseFormFields(Encoding.UTF8.GetString(body));
                }
                else outgoing.Content = req.ContentLength64 >= 0
                    ? new StreamContent(new BoundedReadStream(req.InputStream, req.ContentLength64))
                    : new StreamContent(new BoundedReadStream(req.InputStream, _o.MaxRequestBodyBytes));
                if (contentType is not null) outgoing.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                if (req.ContentLength64 >= 0) outgoing.Content.Headers.ContentLength = req.ContentLength64;
                sentHeaders["Content-Type"] = "…";
            }

            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            headerCts.CancelAfter(_o.UpstreamTimeout);
            HttpResponseMessage response;
            try { response = await _upstream.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                outcome = "timeout"; status = 504;
                await WriteTextAsync(res, 504, "Relay error: upstream timeout."); return;
            }
            // The 60 s guard must also bound the body: a stalled body would hold a slot forever.
            using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            bodyCts.CancelAfter(_o.UpstreamTimeout);
            var bodyStop = bodyCts.Token;
            using (response)
            {
                status = (int)response.StatusCode;
                res.StatusCode = status;
                foreach (var h in response.Headers.Concat(response.Content.Headers))
                {
                    if (DroppedResponseHeaders.Contains(h.Key)) continue;
                    var value = string.Join(", ", h.Value);
                    if (h.Key.Equals("Location", StringComparison.OrdinalIgnoreCase))
                    {
                        location = value;
                        value = RewriteOrigins(value);
                    }
                    try { res.Headers[h.Key] = value; } catch { }
                }
                var ctype = response.Content.Headers.ContentType;
                var type = ctype?.MediaType ?? "";
                var isHead = method == "HEAD";
                await using var src = await response.Content.ReadAsStreamAsync(bodyStop).ConfigureAwait(false);
                if (isHead) { res.ContentLength64 = 0; }
                else if (RewritableTypes.Contains(type))
                    bytes = await RewriteAndWriteAsync(res, src, ctype, status, mainpaneTarget, bodyStop).ConfigureAwait(false);
                else
                {
                    var len = response.Content.Headers.ContentLength;
                    if (len is { } l) res.ContentLength64 = l; else res.SendChunked = true;
                    bytes = await CopyAsync(src, res.OutputStream, bodyStop).ConfigureAwait(false);
                }
            }
        }
        catch (ClientAbortException) { outcome = "client-abort"; }
        catch (OperationCanceledException) { outcome = stop.IsCancellationRequested ? "cancelled" : "timeout"; }
        catch (Exception ex)
        {
            // Never echo ex.Message: it can contain URLs. Type name only.
            outcome = "error:" + ex.GetType().Name; status = 502;
            try { await WriteTextAsync(res, 502, "Relay error: upstream request failed."); } catch { }
        }
        finally
        {
            if (acquired) _slots.Release();
            try { res.Close(); } catch { }
            Emit(started, method, path, status, location, fields, sentHeaders, bytes, outcome);
        }
    }

    private int HandleEntry(HttpListenerRequest req, HttpListenerResponse res, out string outcome)
    {
        var t = System.Web.HttpUtility.ParseQueryString(req.Url!.Query);
        var given = Encoding.ASCII.GetBytes(t["t"] ?? "");
        if (!FixedEquals(given, _tokenBytes))
        {
            outcome = "denied:token";
            res.StatusCode = 403; res.ContentType = "text/plain"; res.ContentLength64 = 0;
            return 403;
        }
        var next = t["next"];
        if (string.IsNullOrEmpty(next) || !next.StartsWith('/') || next.StartsWith("//") || next.StartsWith("/\\")
            || next.StartsWith(EntryPath, StringComparison.Ordinal)) next = "/main.php";
        res.AddHeader("Set-Cookie", $"{_cookieName}={SessionCookieValue}; Path=/; HttpOnly; SameSite=Strict");
        res.AddHeader("Cache-Control", "no-store");
        res.StatusCode = 302; res.RedirectLocation = next; res.ContentLength64 = 0;
        outcome = "entered";
        return 302;
    }

    // ---------------------------------------------------------------- mainpane frameset

    private string RewriteForwardedHeader(string name, string value)
    {
        if (name.Equals("Referer", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(value, UriKind.Absolute, out var refUri)
            && refUri.Scheme == "http" && refUri.Host == "127.0.0.1" && refUri.Port == _o.Port)
        {
            var cleaned = StripMainpaneParameter(refUri.PathAndQuery);
            return _o.KolOrigin.TrimEnd('/') + cleaned + refUri.Fragment;
        }
        return value.Replace(Origin, _o.KolOrigin, StringComparison.OrdinalIgnoreCase);
    }

    internal static string StripMainpaneParameter(string rawUrl)
    {
        if (string.IsNullOrEmpty(rawUrl)) return rawUrl;
        var q = rawUrl.IndexOf('?');
        if (q < 0) return rawUrl;
        var hash = rawUrl.IndexOf('#', q);
        var query = hash >= 0 ? rawUrl[(q + 1)..hash] : rawUrl[(q + 1)..];
        var fragment = hash >= 0 ? rawUrl[hash..] : string.Empty;
        var remaining = new List<string>();
        var removed = false;
        foreach (var part in query.Split('&'))
        {
            if (part.Length == 0) continue;
            var eq = part.IndexOf('=');
            var rawKey = eq >= 0 ? part[..eq] : part;
            string key;
            try { key = Uri.UnescapeDataString(rawKey.Replace('+', ' ')); }
            catch (UriFormatException) { remaining.Add(part); continue; }
            if (key.Equals(MainpaneParameter, StringComparison.OrdinalIgnoreCase))
            {
                removed = true;
                continue;
            }
            remaining.Add(part);
        }
        if (!removed) return rawUrl;
        var rebuilt = remaining.Count == 0 ? rawUrl[..q] : rawUrl[..q] + "?" + string.Join("&", remaining);
        return rebuilt + fragment;
    }

    internal static bool IsValidMainpaneTarget(string? value)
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

    internal static bool TryParseMainpane(string rawUrl, out string upstreamRawUrl, out string? target, out bool invalid)
    {
        upstreamRawUrl = rawUrl;
        target = null;
        invalid = false;
        if (string.IsNullOrEmpty(rawUrl)) return false;
        var q = rawUrl.IndexOf('?');
        var pathPart = q >= 0 ? rawUrl[..q] : rawUrl;
        if (!pathPart.Equals("/game.php", StringComparison.OrdinalIgnoreCase) || q < 0)
            return false;

        var query = rawUrl[(q + 1)..];
        var remaining = new List<string>();
        string? found = null;
        var count = 0;
        foreach (var part in query.Split('&'))
        {
            if (part.Length == 0) continue;
            var eq = part.IndexOf('=');
            var rawKey = eq >= 0 ? part[..eq] : part;
            string key;
            try { key = Uri.UnescapeDataString(rawKey); }
            catch (UriFormatException) { remaining.Add(part); continue; }
            if (key.Equals(MainpaneParameter, StringComparison.OrdinalIgnoreCase))
            {
                count++;
                if (eq < 0) { found = string.Empty; continue; }
                var rawVal = part[(eq + 1)..];
                foreach (var ch in rawVal)
                    if (ch is < (char)0x21 or > (char)0x7E) { invalid = true; return false; }
                try { found = Uri.UnescapeDataString(rawVal); }
                catch (UriFormatException) { invalid = true; return false; }
            }
            else
            {
                remaining.Add(part);
            }
        }
        if (count == 0) return false;
        if (count > 1 || !IsValidMainpaneTarget(found))
        {
            invalid = true;
            return false;
        }
        target = found;
        upstreamRawUrl = remaining.Count == 0 ? pathPart : pathPart + "?" + string.Join("&", remaining);
        return true;
    }

    internal static string RewriteMainpaneFrame(string html, string target)
    {
        if (string.IsNullOrEmpty(html)) return html;
        var encoded = WebUtility.HtmlEncode(target);
        var replacement = $"src=\"{encoded}\"";
        StringBuilder? sb = null;
        var lastCopied = 0;
        var idx = 0;
        while (idx < html.Length)
        {
            var tagStart = html.IndexOf("<frame", idx, StringComparison.OrdinalIgnoreCase);
            if (tagStart < 0) break;
            var afterTag = tagStart + 6;
            if (afterTag >= html.Length || !(IsHtmlSpace(html[afterTag]) || html[afterTag] == '/' || html[afterTag] == '>'))
            {
                idx = afterTag;
                continue;
            }
            if (!TryScanFrameTag(html, afterTag, out var tagEnd, out var selfClosing, out var attrs))
            {
                idx = afterTag;
                continue;
            }
            var hasName = false;
            var isMainpane = false;
            foreach (var attr in attrs)
            {
                if (!attr.Name.Equals("name", StringComparison.OrdinalIgnoreCase)) continue;
                hasName = true;
                isMainpane = WebUtility.HtmlDecode(attr.Value).Equals("mainpane", StringComparison.OrdinalIgnoreCase);
                break;
            }
            if (hasName && isMainpane)
            {
                sb ??= new StringBuilder(html.Length + 64);
                sb.Append(html, lastCopied, tagStart - lastCopied);
                sb.Append(RewriteSingleFrameTag(html, tagStart, tagEnd, selfClosing, attrs, replacement));
                lastCopied = tagEnd;
            }
            idx = tagEnd;
        }
        if (sb is null) return html;
        sb.Append(html, lastCopied, html.Length - lastCopied);
        return sb.ToString();
    }

    private static bool IsHtmlSpace(char c) => c is ' ' or '\t' or '\r' or '\n' or '\f';

    private static bool TryScanFrameTag(string html, int pos, out int tagEnd, out bool selfClosing, out List<FrameAttribute> attrs)
    {
        tagEnd = pos;
        selfClosing = false;
        attrs = new List<FrameAttribute>(4);
        while (pos < html.Length)
        {
            while (pos < html.Length && IsHtmlSpace(html[pos])) pos++;
            if (pos >= html.Length) return false;
            if (html[pos] == '>') { tagEnd = pos + 1; return true; }
            if (html[pos] == '/')
            {
                if (pos + 1 < html.Length && html[pos + 1] == '>') { selfClosing = true; tagEnd = pos + 2; return true; }
                pos++;
                continue;
            }
            var attrStart = pos;
            while (pos < html.Length && !IsHtmlSpace(html[pos]) && html[pos] is not ('=' or '/' or '>')) pos++;
            if (pos == attrStart) { pos++; continue; }
            var attrName = html[attrStart..pos];
            var nameEnd = pos;
            while (pos < html.Length && IsHtmlSpace(html[pos])) pos++;
            if (pos < html.Length && html[pos] == '=')
            {
                pos++;
                while (pos < html.Length && IsHtmlSpace(html[pos])) pos++;
                if (pos >= html.Length) return false;
                if (html[pos] is '"' or '\'')
                {
                    var quote = html[pos++];
                    var valStart = pos;
                    while (pos < html.Length && html[pos] != quote) pos++;
                    if (pos >= html.Length) return false;
                    var attrVal = html[valStart..pos];
                    pos++;
                    attrs.Add(new FrameAttribute(attrName, attrVal, attrStart, pos));
                }
                else if (html[pos] == '>')
                {
                    attrs.Add(new FrameAttribute(attrName, string.Empty, attrStart, pos));
                }
                else
                {
                    var valStart = pos;
                    while (pos < html.Length && !IsHtmlSpace(html[pos]) && html[pos] != '>') pos++;
                    attrs.Add(new FrameAttribute(attrName, html[valStart..pos], attrStart, pos));
                }
            }
            else
            {
                attrs.Add(new FrameAttribute(attrName, string.Empty, attrStart, nameEnd));
            }
        }
        return false;
    }

    private static string RewriteSingleFrameTag(string html, int tagStart, int tagEnd, bool selfClosing,
        List<FrameAttribute> attrs, string replacement)
    {
        var srcIndices = new List<int>();
        for (var i = 0; i < attrs.Count; i++)
        {
            if (attrs[i].Name.Equals("src", StringComparison.OrdinalIgnoreCase))
                srcIndices.Add(i);
        }
        if (srcIndices.Count == 0)
        {
            var closeLen = selfClosing ? 2 : 1;
            var beforeClose = html[tagStart..(tagEnd - closeLen)];
            var sep = beforeClose.Length > 0 && IsHtmlSpace(beforeClose[^1]) ? "" : " ";
            return beforeClose + sep + replacement + html[(tagEnd - closeLen)..tagEnd];
        }
        var outTag = new StringBuilder(tagEnd - tagStart + replacement.Length);
        var cursor = tagStart;
        for (var s = 0; s < srcIndices.Count; s++)
        {
            var attr = attrs[srcIndices[s]];
            if (s == 0)
            {
                outTag.Append(html, cursor, attr.Start - cursor);
                outTag.Append(replacement);
                cursor = attr.End;
            }
            else
            {
                var trimStart = attr.Start;
                while (trimStart > cursor && IsHtmlSpace(html[trimStart - 1])) trimStart--;
                outTag.Append(html, cursor, trimStart - cursor);
                cursor = attr.End;
            }
        }
        outTag.Append(html, cursor, tagEnd - cursor);
        return outTag.ToString();
    }

    private string RewriteOrigins(string text)
    {
        // Authority = host plus a non-default port, so a KolOrigin with a port (tests, a local fake) rewrites cleanly.
        var host = _kol.Authority;
        return text
            .Replace("https://" + host, Origin, StringComparison.OrdinalIgnoreCase)
            .Replace("http://" + host, Origin, StringComparison.OrdinalIgnoreCase)
            .Replace("//" + host, "//127.0.0.1:" + _o.Port, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<long> RewriteAndWriteAsync(HttpListenerResponse res, Stream src,
        System.Net.Http.Headers.MediaTypeHeaderValue? ctype, int statusCode, string? mainpaneTarget, CancellationToken ct)
    {
        // Bounded: read at most MaxRewriteBytes+1; anything bigger is streamed unmodified.
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        var limit = _o.MaxRewriteBytes;
        var overflow = false;
        int n;
        while ((n = await src.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, n);
            if (buffer.Length > limit) { overflow = true; break; }
        }
        var enc = ResolveEncoding(ctype);
        if (!overflow && enc is not null)
        {
            var text = RewriteOrigins(enc.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
            if (mainpaneTarget is not null && statusCode == 200
                && string.Equals(ctype?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase)
                && IsMainpaneEncoding(enc))
            {
                text = RewriteMainpaneFrame(text, mainpaneTarget);
                res.Headers["Cache-Control"] = "no-store";
            }
            var data = enc.GetBytes(text);
            res.ContentLength64 = data.Length;
            await WriteAsync(res.OutputStream, data, ct).ConfigureAwait(false);
            return data.Length;
        }
        res.SendChunked = true;
        long total = buffer.Length;
        await WriteAsync(res.OutputStream, buffer.ToArray(), ct).ConfigureAwait(false);
        if (overflow) total += await CopyAsync(src, res.OutputStream, ct).ConfigureAwait(false);
        return total;
    }

    /// <summary>The declared charset (HTTP default for text/html is ISO-8859-1); unknown charsets mean no rewriting.</summary>
    private static Encoding? ResolveEncoding(System.Net.Http.Headers.MediaTypeHeaderValue? ctype)
    {
        var cs = ctype?.CharSet;
        if (string.IsNullOrWhiteSpace(cs))
            return string.Equals(ctype?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase) ? Encoding.Latin1 : new UTF8Encoding(false);
        var trimmed = cs.Trim('"', '\'');
        if (trimmed.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("utf8", StringComparison.OrdinalIgnoreCase))
            return new UTF8Encoding(false);
        try { return Encoding.GetEncoding(trimmed); } catch { return null; }
    }

    private static bool IsMainpaneEncoding(Encoding enc)
        => enc.CodePage == Encoding.UTF8.CodePage || enc.CodePage == Encoding.Latin1.CodePage;

    private static async Task WriteAsync(Stream output, byte[] data, CancellationToken ct)
    {
        try { await output.WriteAsync(data, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException)
        { throw new ClientAbortException(ex); }
    }

    private static async Task<long> CopyAsync(Stream src, Stream dst, CancellationToken ct)
    {
        var buf = new byte[81920]; long total = 0; int n;
        while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            try { await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException)
            { throw new ClientAbortException(ex); }
            total += n;
        }
        return total;
    }

    private static async Task WriteTextAsync(HttpListenerResponse res, int status, string text)
    {
        var b = Encoding.UTF8.GetBytes(text);
        res.StatusCode = status; res.ContentType = "text/plain; charset=utf-8"; res.ContentLength64 = b.Length;
        try { await res.OutputStream.WriteAsync(b).ConfigureAwait(false); } catch { }
    }

    private static Dictionary<string, string>? ParseFormFields(string body)
    {
        var fields = new Dictionary<string, string>();
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            var key = Unescape(kv[0]);
            fields[key] = SafeLoggedValues.Contains(key) && kv.Length > 1 ? Unescape(kv[1]) : "…";
        }
        return fields.Count == 0 ? null : fields;
    }

    private void Emit(DateTimeOffset started, string method, string path, int status, string? location,
        Dictionary<string, string>? fields, Dictionary<string, string>? headers, long bytes, string outcome)
    {
        var loc = location is null ? null : RedactLocation(location);
        try
        {
            _o.Log(JsonSerializer.Serialize(new
            {
                time = started, method, path, status, location = loc, fields, requestHeaders = headers, bytes, outcome
            }));
        }
        catch { }
        _o.Console($"{method,-4} {path} -> {status}{(loc is null ? "" : " => " + loc)}{(outcome == "ok" ? "" : " [" + outcome + "]")}");
    }

    private static string RandomSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>Stops reading after a byte limit so a client cannot stream unbounded data upstream.</summary>
    private sealed class BoundedReadStream(Stream inner, long limit) : Stream
    {
        private long _remaining = limit;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var n = inner.Read(buffer, offset, (int)Math.Min(count, _remaining)); _remaining -= n; return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_remaining <= 0) return 0;
            var n = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], ct).ConfigureAwait(false);
            _remaining -= n; return n;
        }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
