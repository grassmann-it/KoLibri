using System.Net;
using System.Net.Sockets;
using System.Text;
using KoLibri.Core.Basis;
using Xunit;

namespace KoLibri.Core.Tests;

public sealed class RelayCommandTests : IDisposable
{
    private const string Kol = "https://www.kingdomofloathing.com";
    private readonly List<string> _log = new();
    private readonly List<HttpRequestMessage> _seen = new();
    private readonly List<RelayServer> _servers = new();
    private readonly CancellationTokenSource _cts = new();

    public void Dispose() { _cts.Cancel(); foreach (var s in _servers) s.Dispose(); }

    private sealed class FakeUpstream(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> f) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => f(r, ct);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }

    private RelayServer Start(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> upstream,
        Action<RelayOptionsBuilder>? tweak = null, int? port = null)
    {
        // FreePort() releases the port before the relay binds it, so a test running in parallel can take it in
        // between. Only a port picked here is retried; a port the test chose itself must fail as it is.
        for (var attempt = 1; ; attempt++)
        {
            var b = new RelayOptionsBuilder { Port = port ?? FreePort() };
            tweak?.Invoke(b);
            var http = new HttpClient(new FakeUpstream((r, ct) => { lock (_seen) _seen.Add(r); return upstream(r, ct); }));
            var server = new RelayServer(http, new RelayOptions
            {
                Port = b.Port, KolCookie = "PHPSESSID=SECRETKOL; appserver=x", SessionUserAgent = "LibKolibri/test",
                Log = l => { lock (_log) _log.Add(l); },
                UpstreamTimeout = b.Timeout, MaxRewriteBytes = b.MaxRewrite,
            });
            try { server.Start(); }
            catch (InvalidOperationException) when (port is null && attempt < 5) { server.Dispose(); continue; }
            catch { server.Dispose(); throw; }
            _servers.Add(server);
            _ = server.RunAsync(_cts.Token);
            return server;
        }
    }

    /// <summary>
    /// A request the relay must refuse. Normally the relay answers 403 (or the listener 400/404). The managed
    /// HttpListener used on Linux and macOS sometimes (about 1 in 100 requests, also without parallel tests) answers a
    /// request whose Host is <c>[::1]:port</c> or names another port with an empty <c>200</c> and
    /// <c>Connection: close</c>, while the relay has already denied it (its log says <c>denied:Host</c>) and sent
    /// nothing upstream. That answer carries no content, so it is accepted as a refusal; any body is not.
    /// Every caller also asserts that upstream saw no request.
    /// </summary>
    private static async Task AssertRefused(HttpResponseMessage response, params HttpStatusCode[] refusals)
    {
        if (refusals.Contains(response.StatusCode)) return;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK && body.Length == 0,
            $"expected one of [{string.Join(", ", refusals)}] or an empty listener answer, got {(int)response.StatusCode} with {body.Length} bytes");
    }

    private sealed class RelayOptionsBuilder
    {
        public int Port; public TimeSpan Timeout = TimeSpan.FromSeconds(30); public int MaxRewrite = 2 * 1024 * 1024;
    }

    private static HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

    private static HttpRequestMessage Get(RelayServer s, string path, bool session = true)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, s.Origin + path);
        if (session) r.Headers.TryAddWithoutValidation("Cookie", $"{s.CookieName}={s.SessionCookieValue}");
        return r;
    }

    private static HttpResponseMessage Ok(string body, string type = "text/html; charset=utf-8")
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type.Split(';')[0]) { Headers = { ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(type) } } };

    private async Task WaitLog(Func<string, bool> pred)
    {
        for (var i = 0; i < 100; i++)
        {
            lock (_log) if (_log.Any(pred)) return;
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException("log entry did not appear");
    }

    private int UpstreamCalls() { lock (_seen) return _seen.Count; }

    [Fact]
    public async Task Entry_with_token_sets_strict_cookie_and_redirects_only_locally()
    {
        using var s = Start((_, _) => Task.FromResult(Ok("x")));
        using var c = Client();
        var ok = await c.GetAsync(new Uri(s.EntryUrl("//evil.example/x")));
        Assert.Equal(HttpStatusCode.Found, ok.StatusCode);
        Assert.Equal("/main.php", ok.Headers.Location!.OriginalString);
        var cookie = ok.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("SameSite=Strict", cookie); Assert.Contains("HttpOnly", cookie);
        Assert.Contains(s.CookieName + "=" + s.SessionCookieValue, cookie);

        var bad = await c.GetAsync($"{s.Origin}{RelayServer.EntryPath}?t=wrong");
        Assert.Equal(HttpStatusCode.Forbidden, bad.StatusCode);
        Assert.False(bad.Headers.Contains("Set-Cookie"));
        Assert.Equal(0, UpstreamCalls());
    }

    [Fact]
    public async Task Requests_without_session_cookie_or_with_foreign_host_never_reach_upstream()
    {
        using var s = Start((_, _) => Task.FromResult(Ok("x")));
        using var c = Client();
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Get(s, "/main.php", session: false))).StatusCode);

        var wrongHost = Get(s, "/main.php"); wrongHost.Headers.Host = "evil.example:" + new Uri(s.Origin).Port;
        await AssertRefused(await c.SendAsync(wrongHost), HttpStatusCode.Forbidden, HttpStatusCode.NotFound); // listener may reject first
        var wrongPort = Get(s, "/main.php"); wrongPort.Headers.Host = "127.0.0.1:1";
        await AssertRefused(await c.SendAsync(wrongPort), HttpStatusCode.Forbidden, HttpStatusCode.NotFound); // listener may reject first
        var prefixHost = Get(s, "/main.php"); prefixHost.Headers.Host = $"127.0.0.1.evil.example:{new Uri(s.Origin).Port}";
        await AssertRefused(await c.SendAsync(prefixHost), HttpStatusCode.Forbidden, HttpStatusCode.NotFound); // listener may reject first
        Assert.Equal(0, UpstreamCalls());
    }

    [Fact]
    public async Task Other_loopback_port_or_localhost_host_is_refused_even_with_the_cookie()
    {
        using var s = Start((_, _) => Task.FromResult(Ok("x")));
        using var c = Client();
        var port = new Uri(s.Origin).Port;
        foreach (var host in new[] { $"127.0.0.1:{FreePort()}", $"localhost:{port}", $"abc.localhost:{port}", $"[::1]:{port}" })
        {
            var r = Get(s, "/main.php"); r.Headers.Host = host;
            await AssertRefused(await c.SendAsync(r), HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.BadRequest);
        }
        Assert.Equal(0, UpstreamCalls());
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    [InlineData("Origin", "https://evil.example")]
    [InlineData("Origin", "null")]
    [InlineData("Referer", "https://evil.example/page")]
    public async Task Cross_site_signals_are_rejected_even_with_cookie(string header, string value)
    {
        using var s = Start((_, _) => Task.FromResult(Ok("x")));
        using var c = Client();
        var r = Get(s, "/adventure.php?snarfblat=1"); r.Headers.TryAddWithoutValidation(header, value);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(r)).StatusCode);
        Assert.Equal(0, UpstreamCalls());
    }

    [Fact]
    public async Task Post_without_origin_is_rejected_and_same_origin_post_is_forwarded()
    {
        using var s = Start((_, _) => Task.FromResult(Ok("done")));
        using var c = Client();
        HttpRequestMessage Post() => new(HttpMethod.Post, s.Origin + "/choice.php")
        {
            Content = new StringContent("whichchoice=1&option=2&pwd=HASH123", Encoding.UTF8, "application/x-www-form-urlencoded"),
            Headers = { { "Cookie", $"{s.CookieName}={s.SessionCookieValue}" } }
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Post())).StatusCode);
        var good = Post(); good.Headers.TryAddWithoutValidation("Origin", s.Origin);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(good)).StatusCode);
        await WaitLog(l => l.Contains("\"method\":\"POST\"") && l.Contains("\"status\":200"));
        Assert.Equal(1, UpstreamCalls());
    }

    [Fact]
    public async Task Redirect_and_body_are_rewritten_to_relay_origin()
    {
        using var s = Start((r, _) => Task.FromResult(r.RequestUri!.AbsolutePath == "/a.php"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(Kol + "/b.php?pwd=H&action=x") } }
            : Ok($"<a href=\"{Kol}/c.php\">x</a> <img src=//www.kingdomofloathing.com/i.gif> http://www.kingdomofloathing.com/d")));
        using var c = Client();
        var redirect = await c.SendAsync(Get(s, "/a.php"));
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        Assert.Equal(s.Origin + "/b.php?pwd=H&action=x", redirect.Headers.Location!.OriginalString);
        var body = await (await c.SendAsync(Get(s, "/c.php"))).Content.ReadAsStringAsync();
        Assert.Contains($"href=\"{s.Origin}/c.php\"", body);
        Assert.Contains($"src=//127.0.0.1:{new Uri(s.Origin).Port}/i.gif", body);
        Assert.DoesNotContain("kingdomofloathing", body);
    }

    [Fact]
    public async Task Latin1_charset_is_decoded_and_reencoded_without_corruption()
    {
        var bytes = Encoding.Latin1.GetBytes($"<p>Käse <a href=\"{Kol}/x\">ö</a></p>");
        using var s = Start((_, _) =>
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("text/html; charset=ISO-8859-1");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var c = Client();
        var res = await c.SendAsync(Get(s, "/m.php"));
        Assert.Contains("ISO-8859-1", res.Content.Headers.ContentType!.ToString());
        var got = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal(Encoding.Latin1.GetBytes($"<p>Käse <a href=\"{s.Origin}/x\">ö</a></p>"), got);
    }

    [Fact]
    public async Task Binary_is_streamed_unchanged_and_oversized_text_is_not_rewritten()
    {
        var png = Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray();
        var big = "<a href=\"" + Kol + "\">" + new string('x', 5000);
        using var s = Start((r, _) =>
        {
            if (r.RequestUri!.AbsolutePath == "/i.png")
            {
                var bc = new ByteArrayContent(png); bc.Headers.ContentType = new("image/png");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = bc });
            }
            return Task.FromResult(Ok(big));
        }, b => b.MaxRewrite = 1000);
        using var c = Client();
        Assert.Equal(png, await (await c.SendAsync(Get(s, "/i.png"))).Content.ReadAsByteArrayAsync());
        Assert.Equal(big, await (await c.SendAsync(Get(s, "/big.html"))).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Login_flow_passes_redirect_drops_set_cookie_and_sends_only_allowlisted_headers()
    {
        using var s = Start((r, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(Kol + "/login.php") } };
            resp.Headers.TryAddWithoutValidation("Set-Cookie", "PHPSESSID=NEWSECRET; path=/");
            return Task.FromResult(resp);
        });
        using var c = Client();
        var r = Get(s, "/main.php?pwd=ABC123");
        r.Headers.TryAddWithoutValidation("Authorization", "Bearer TOPSECRET");
        r.Headers.TryAddWithoutValidation("Referer", s.Origin + "/game.php?pwd=REFPWD");
        r.Headers.TryAddWithoutValidation("X-Custom", "freevalue");
        var res = await c.SendAsync(r);
        Assert.Equal(HttpStatusCode.Found, res.StatusCode);
        Assert.Equal(s.Origin + "/login.php", res.Headers.Location!.OriginalString);
        Assert.False(res.Headers.Contains("Set-Cookie"));

        var up = _seen.Single();
        Assert.Equal("PHPSESSID=SECRETKOL; appserver=x", up.Headers.GetValues("Cookie").Single());
        Assert.False(up.Headers.Contains("Authorization")); Assert.False(up.Headers.Contains("X-Custom"));
        Assert.Equal("LibKolibri/test", up.Headers.UserAgent.ToString());
        Assert.StartsWith(Kol + "/game.php", up.Headers.GetValues("Referer").Single());
        await WaitLog(l => l.Contains("\"status\":302"));
    }

    [Fact]
    public async Task Logs_console_and_errors_contain_no_secrets()
    {
        var consoleLines = new List<string>();
        var port = FreePort();
        var http = new HttpClient(new FakeUpstream((_, _) => throw new HttpRequestException("connect failed for https://www.kingdomofloathing.com/x?pwd=LEAKED")));
        using var s = new RelayServer(http, new RelayOptions
        {
            Port = port, KolCookie = "PHPSESSID=SECRETKOL", SessionUserAgent = "ua",
            Log = l => { lock (_log) _log.Add(l); }, Console = l => consoleLines.Add(l)
        });
        s.Start(); _ = s.RunAsync(_cts.Token);
        using var c = Client();
        var r = Get(s, "/a.php?pwd=PWD1&password=PW2&action=buy&whichitem=5&junk=zzz");
        r.Headers.TryAddWithoutValidation("Referer", s.Origin + "/b.php?pwd=REFPWD");
        r.Headers.TryAddWithoutValidation("Accept", "text/html");
        var res = await c.SendAsync(r);
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        await WaitLog(l => l.Contains("error:HttpRequestException"));
        var everything = string.Join("\n", _log) + string.Join("\n", consoleLines) + body;
        foreach (var secret in new[] { "PWD1", "PW2", "REFPWD", "LEAKED", "SECRETKOL", "zzz", s.Token, s.SessionCookieValue })
            Assert.DoesNotContain(secret, everything);
        Assert.Contains("action=buy", everything);
        Assert.Contains("whichitem=5", everything);
    }

    [Fact]
    public void RedactUrl_keeps_only_safe_values()
    {
        Assert.Equal("/a.php?pwd=…&action=x&flag", RelayServer.RedactUrl("/a.php?pwd=abc&action=x&flag"));
        Assert.Equal("/a.php", RelayServer.RedactUrl("/a.php"));
        Assert.Equal("/a.php?%70wd=…", RelayServer.RedactUrl("/a.php?%70wd=abc"));
    }

    [Fact]
    public async Task Upstream_timeout_returns_504()
    {
        using var s = Start(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Ok("never"); },
            b => b.Timeout = TimeSpan.FromMilliseconds(200));
        using var c = Client();
        var res = await c.SendAsync(Get(s, "/slow.php"));
        Assert.Equal(HttpStatusCode.GatewayTimeout, res.StatusCode);
        await WaitLog(l => l.Contains("\"outcome\":\"timeout\""));
    }

    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Hanging_upstream_body_is_cut_off_by_the_same_timeout()
    {
        using var s = Start((_, _) =>
        {
            var content = new StreamContent(new HangingStream());
            content.Headers.ContentType = new("application/octet-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }, b => b.Timeout = TimeSpan.FromMilliseconds(300));
        using var c = Client();
        try { using var res = await c.SendAsync(Get(s, "/hang.bin"), HttpCompletionOption.ResponseHeadersRead); }
        catch (HttpRequestException) { }
        await WaitLog(l => l.Contains("\"outcome\":\"timeout\""));
    }

    [Fact]
    public void Cookie_name_is_random_per_run_and_not_port_derived()
    {
        using var a = Start((_, _) => Task.FromResult(Ok("x")));
        using var b = Start((_, _) => Task.FromResult(Ok("x")));
        Assert.NotEqual(a.CookieName, b.CookieName);
        Assert.DoesNotContain(FreePortText(a), a.CookieName);
    }

    private static string FreePortText(RelayServer s) => new Uri(s.Origin).Port.ToString();

    private sealed class EndlessStream(TaskCompletionSource disposed) : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Array.Fill(buffer, (byte)1, offset, count); return count; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        { await Task.Yield(); buffer.Span.Fill(1); return buffer.Length; }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { disposed.TrySetResult(); base.Dispose(disposing); }
    }

    [Fact]
    public async Task Client_abort_stops_streaming_and_releases_upstream()
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var s = Start((_, _) =>
        {
            var content = new StreamContent(new EndlessStream(disposed));
            content.Headers.ContentType = new("application/octet-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var c = Client();
        var res = await c.SendAsync(Get(s, "/dl.bin"), HttpCompletionOption.ResponseHeadersRead);
        var stream = await res.Content.ReadAsStreamAsync();
        var buf = new byte[1024];
        Assert.True(await stream.ReadAsync(buf) > 0);
        res.Dispose(); c.Dispose();
        Assert.Same(disposed.Task, await Task.WhenAny(disposed.Task, Task.Delay(TimeSpan.FromSeconds(15))));
        await WaitLog(l => l.Contains("\"outcome\":\"client-abort\""));
    }

    [Fact]
    public void Port_in_use_gives_clear_error()
    {
        var port = FreePort();
        using var first = Start((_, _) => Task.FromResult(Ok("x")), port: port);
        var second = new RelayServer(new HttpClient(), new RelayOptions { Port = port });
        using var _ = second;
        var ex = Assert.Throws<InvalidOperationException>(() => second.Start());
        Assert.Contains("--port", ex.Message);
    }

    // ------------------------------------------------------------------ mainpane frameset navigation (6A)

    [Fact]
    public async Task Mainpane_strips_param_preserves_other_query_rewrites_frame_and_sets_no_store()
    {
        const string frameset = """
            <html><frameset cols="200,*">
              <frame name="charpane" src="charpane.php">
              <frame name="mainpane" src="main.php">
            </frameset></html>
            """;
        using var s = Start((_, _) => Task.FromResult(Ok(frameset)));
        using var c = Client();
        var res = await c.SendAsync(Get(s, "/game.php?a=1&__kolibri_mainpane=%2Finventory.php%3Fwhich%3D2&b=2"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("""<frame name="charpane" src="charpane.php">""", body);
        Assert.Contains("""<frame name="mainpane" src="/inventory.php?which=2">""", body);

        var upstream = _seen.Single();
        Assert.Equal("/game.php?a=1&b=2", upstream.RequestUri!.PathAndQuery);
        Assert.Equal("/game.php?a=…&__kolibri_mainpane=…&b=…",
            RelayServer.RedactUrl("/game.php?a=1&__kolibri_mainpane=%2Finventory.php%3Fwhich%3D2&b=2"));
        await WaitLog(l => l.Contains("/game.php") && (l.Contains("__kolibri_mainpane=\\u2026") || l.Contains("__kolibri_mainpane=…")));
        lock (_log)
        {
            Assert.DoesNotContain(_log, l => l.Contains("inventory.php", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData("""<frame name="mainpane" src="main.php">""", """<frame name="mainpane" src="/campground.php">""")]
    [InlineData("""<frame name='MAINPANE' src='main.php'>""", """<frame name='MAINPANE' src="/campground.php">""")]
    [InlineData("""<frame name=mainpane src=main.php>""", """<frame name=mainpane src="/campground.php">""")]
    [InlineData("""<frame name=mainpane src=/main.php>""", """<frame name=mainpane src="/campground.php">""")]
    [InlineData("""<frame name=mainpane src=/main.php?a=1&b=2>""", """<frame name=mainpane src="/campground.php">""")]
    [InlineData("""<FRAME SRC="main.php" NAME="mainpane">""", """<FRAME src="/campground.php" NAME="mainpane">""")]
    [InlineData("""<frame name="mainpane">""", """<frame name="mainpane" src="/campground.php">""")]
    [InlineData("""<frame name="mainpane"/>""", """<frame name="mainpane" src="/campground.php"/>""")]
    public void RewriteMainpaneFrame_handles_attribute_variants_and_leaves_charpane_alone(string mainFrame, string expected)
    {
        var html = $"""<frameset><frame name="charpane" src="charpane.php">{mainFrame}</frameset>""";
        var rewritten = RelayServer.RewriteMainpaneFrame(html, "/campground.php");
        Assert.Contains("""<frame name="charpane" src="charpane.php">""", rewritten);
        Assert.Contains(expected, rewritten);
    }

    [Fact]
    public void RewriteMainpaneFrame_ignores_name_mainpane_inside_other_attributes_and_removes_duplicate_src()
    {
        const string tricky = """
            <frameset>
              <frame name=charpane title='x name=mainpane y' src=charpane.php>
              <frame name=topmenu title="a > name=mainpane" src=topmenu.php>
              <frame name=chatpane src=chatlaunch.php?foo=1&name=mainpane>
              <frame name=mainpane src=/main.php src=/fallback.php>
            </frameset>
            """;
        var rewritten = RelayServer.RewriteMainpaneFrame(tricky, "/inventory.php");
        Assert.Contains("<frame name=charpane title='x name=mainpane y' src=charpane.php>", rewritten);
        Assert.Contains("<frame name=topmenu title=\"a > name=mainpane\" src=topmenu.php>", rewritten);
        Assert.Contains("<frame name=chatpane src=chatlaunch.php?foo=1&name=mainpane>", rewritten);
        Assert.Contains("<frame name=mainpane src=\"/inventory.php\">", rewritten);
        Assert.DoesNotContain("fallback.php", rewritten);
    }

    [Fact]
    public async Task Same_origin_referer_strips_kolibri_mainpane_before_forwarding_upstream()
    {
        using var s = Start((_, _) => Task.FromResult(Ok("frame")));
        using var c = Client();

        var req1 = Get(s, "/charpane.php");
        req1.Headers.TryAddWithoutValidation("Referer", s.Origin + "/game.php?__kolibri_mainpane=%2Finventory.php");
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(req1)).StatusCode);

        var req2 = Get(s, "/inventory.php?which=2");
        req2.Headers.TryAddWithoutValidation("Referer", s.Origin + "/game.php?a=1&__kolibri_mainpane=%2Finventory.php&b=2");
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(req2)).StatusCode);

        Assert.Equal(2, UpstreamCalls());
        lock (_seen)
        {
            var ref1 = _seen[0].Headers.GetValues("Referer").Single();
            var ref2 = _seen[1].Headers.GetValues("Referer").Single();
            Assert.Equal(Kol + "/game.php", ref1);
            Assert.Equal(Kol + "/game.php?a=1&b=2", ref2);
            Assert.DoesNotContain("__kolibri_mainpane", ref1, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("__kolibri_mainpane", ref2, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Mainpane_decodes_target_exactly_once_and_skips_utf16_frame_rewrite()
    {
        const string frameset = """<html><frameset><frame name="mainpane" src="main.php"></frameset></html>""";
        var utf16Bytes = Encoding.Unicode.GetBytes(frameset);

        using var s = Start((r, _) =>
        {
            if (r.RequestUri!.Query.Contains("mode=utf16"))
            {
                var content = new ByteArrayContent(utf16Bytes);
                content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("text/html; charset=utf-16");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            return Task.FromResult(Ok(frameset));
        });
        using var c = Client();

        // Single-decode: %25 -> '%', %2520 -> '%20', %25250d -> '%250d' (not double-decoded!)
        var resPct = await c.SendAsync(Get(s, "/game.php?__kolibri_mainpane=%2Fmall.php%3Fq%3D100%25%26s%3Da%2520b%26raw%3D%25250d"));
        Assert.Equal(HttpStatusCode.OK, resPct.StatusCode);
        var bodyPct = await resPct.Content.ReadAsStringAsync();
        Assert.Contains("""<frame name="mainpane" src="/mall.php?q=100%&amp;s=a%20b&amp;raw=%250d">""", bodyPct);

        // UTF-16 response must NOT run RewriteMainpaneFrame
        var utf16Res = await c.SendAsync(Get(s, "/game.php?mode=utf16&__kolibri_mainpane=%2Finventory.php"));
        Assert.Equal(HttpStatusCode.OK, utf16Res.StatusCode);
        Assert.Null(utf16Res.Headers.CacheControl);
        var utf16Text = Encoding.Unicode.GetString(await utf16Res.Content.ReadAsByteArrayAsync());
        Assert.Contains("""<frame name="mainpane" src="main.php">""", utf16Text);
        Assert.DoesNotContain("/inventory.php", utf16Text);
    }

    [Fact]
    public async Task Mainpane_preserves_latin1_charset_and_leaves_overflow_binary_and_head_untouched()
    {
        const string latinHtml = """<html><title>Käse</title><frameset><frame name="mainpane" src="main.php"></frameset></html>""";
        var latinBytes = Encoding.Latin1.GetBytes(latinHtml);
        var bigHtml = """<frameset><frame name="mainpane" src="main.php"></frameset>""" + new string('x', 2000);
        var bin = new byte[] { 0x89, 0x50, 0x4E, 0x47 };

        using var s = Start((r, _) =>
        {
            if (r.RequestUri!.Query.Contains("mode=latin"))
            {
                var content = new ByteArrayContent(latinBytes);
                content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("text/html; charset=ISO-8859-1");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            if (r.RequestUri.Query.Contains("mode=big"))
                return Task.FromResult(Ok(bigHtml));
            if (r.RequestUri.Query.Contains("mode=bin"))
            {
                var content = new ByteArrayContent(bin);
                content.Headers.ContentType = new("application/octet-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            return Task.FromResult(Ok(latinHtml));
        }, b => b.MaxRewrite = 1000);

        using var c = Client();

        var latinRes = await c.SendAsync(Get(s, "/game.php?mode=latin&__kolibri_mainpane=%2Fmain.php"));
        Assert.Equal(HttpStatusCode.OK, latinRes.StatusCode);
        Assert.Equal("no-store", latinRes.Headers.CacheControl?.ToString());
        Assert.Equal(
            Encoding.Latin1.GetBytes("""<html><title>Käse</title><frameset><frame name="mainpane" src="/main.php"></frameset></html>"""),
            await latinRes.Content.ReadAsByteArrayAsync());

        var bigRes = await c.SendAsync(Get(s, "/game.php?mode=big&__kolibri_mainpane=%2Fmain.php"));
        Assert.Equal(bigHtml, await bigRes.Content.ReadAsStringAsync());

        var binRes = await c.SendAsync(Get(s, "/game.php?mode=bin&__kolibri_mainpane=%2Fmain.php"));
        Assert.Equal(bin, await binRes.Content.ReadAsByteArrayAsync());

        var headReq = new HttpRequestMessage(HttpMethod.Head, s.Origin + "/game.php?mode=latin&__kolibri_mainpane=%2Fmain.php");
        headReq.Headers.TryAddWithoutValidation("Cookie", $"{s.CookieName}={s.SessionCookieValue}");
        var headRes = await c.SendAsync(headReq);
        Assert.Equal(HttpStatusCode.OK, headRes.StatusCode);
        Assert.Empty(await headRes.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("/game.php?__kolibri_mainpane=%2F%2Fevil%2Fx")]
    [InlineData("/game.php?__kolibri_mainpane=%2F%5Cevil")]
    [InlineData("/game.php?__kolibri_mainpane=https%3A%2F%2Fevil%2Fx")]
    [InlineData("/game.php?__kolibri_mainpane=javascript%3Ax")]
    [InlineData("/game.php?__kolibri_mainpane=main.php")]
    [InlineData("/game.php?__kolibri_mainpane=")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fa%22b")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fa%27b")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fa%3Cb")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fa%3Eb")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fa%250d%250ab")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fa%0d%0ab")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fa%2500")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fa%00")]
    [InlineData("/game.php?__kolibri_mainpane=%2F%C3%A4")]
    [InlineData("/game.php?__kolibri_mainpane=%2F__kolibri%2Fenter")]
    [InlineData("/game.php?__kolibri_mainpane=%2F__kolibri")]
    [InlineData("/game.php?__kolibri_mainpane=%2F.%2Fgame.php")]
    [InlineData("/game.php?__kolibri_mainpane=%2F..%2Fgame.php")]
    [InlineData("/game.php?__kolibri_mainpane=%2Ffoo%2F..%2F__kolibri%2Fenter")]
    [InlineData("/game.php?__kolibri_mainpane=%2Ffoo%2F.")]
    [InlineData("/game.php?__kolibri_mainpane=%2Ffoo%2F..")]
    [InlineData("/game.php?__kolibri_mainpane=%2F.")]
    [InlineData("/game.php?__kolibri_mainpane=%2F..")]
    [InlineData("/game.php?__kolibri_mainpane=%2F%252e%2Fgame.php")]
    [InlineData("/game.php?__kolibri_mainpane=%2F%2567ame.php")]
    [InlineData("/game.php?__kolibri_mainpane=%2F__kolibri%252Fenter")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fa%20b")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fgame.php")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fgame.php%3Fx%3D1")]
    [InlineData("/game.php?__kolibri_mainpane=%2Fmain.php&__kolibri_mainpane=%2Finventory.php")]
    public async Task Invalid_mainpane_returns_400_with_zero_upstream_calls(string rawPath)
    {
        using var s = Start((_, _) => Task.FromResult(Ok("should not run")));
        using var c = Client();
        var res = await c.SendAsync(Get(s, rawPath));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(0, UpstreamCalls());
        await WaitLog(l => l.Contains("\"outcome\":\"denied:mainpane\""));
    }

    [Fact]
    public async Task Missing_cookie_returns_403_before_mainpane_validation()
    {
        using var s = Start((_, _) => Task.FromResult(Ok("should not run")));
        using var c = Client();
        var res = await c.SendAsync(Get(s, "/game.php?__kolibri_mainpane=javascript%3Aalert(1)", session: false));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal(0, UpstreamCalls());
    }
}
