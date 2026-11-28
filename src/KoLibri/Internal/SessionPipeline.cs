using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using CoreBasis = KoLibri.Core.Basis;
using CoreSpiel = KoLibri.Core.Spiel;

namespace KoLibri.Internal;

/// <summary>Builds the HTTP chain of a session: allowlist → request events → limiter lane → transport.</summary>
internal static class SessionPipeline
{
    internal static readonly HttpRequestOptionsKey<RequestLane> LaneKey = new("kolibri.lane");
    internal static readonly HttpRequestOptionsKey<TimeSpan> WaitedKey = new("kolibri.waited");
    internal static readonly HttpRequestOptionsKey<Action> BeforeDispatchKey = new("kolibri.beforeDispatch");
    private static readonly AsyncLocal<MallSendScope?> MallSend = new();

    private sealed record MallSendScope(
        Func<CancellationToken, ValueTask<GuardDecision>>? Gate, Action? OnDispatch, MallSendScope? Parent)
    {
        public async ValueTask<GuardDecision> CheckAsync(CancellationToken cancellationToken)
        {
            if (Gate is not null)
            {
                var decision = await Gate(cancellationToken).ConfigureAwait(false);
                if (!decision.Allowed) return decision;
            }
            return Parent is null ? GuardDecision.Allow : await Parent.CheckAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<T> WithMallSendGateAsync<T>(Func<Task<T>> send,
        Func<CancellationToken, ValueTask<GuardDecision>>? gate, Action? onDispatch = null)
    {
        var previous = MallSend.Value;
        MallSend.Value = new MallSendScope(gate, onDispatch, previous);
        try { return await send().ConfigureAwait(false); }
        finally { MallSend.Value = previous; }
    }

    public static CoreBasis.KoLSecurityPolicy CreatePolicy(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUri.IsAbsoluteUri ? baseUri.Host : null, nameof(baseUri));
        try
        {
            var officialHosts = CoreBasis.KoLHostAllowlist.OfficialHosts;
            IReadOnlyCollection<string> hosts = officialHosts.Contains(baseUri.Host) ? officialHosts : [baseUri.Host];
            var policy = new CoreBasis.KoLSecurityPolicy { AllowedHosts = hosts };
            policy.Validate();
            policy.EnsureAllowed(baseUri, "KoLibri base");
            return policy;
        }
        catch (CoreBasis.KoLSecurityException exception)
        {
            throw new KolibriException(exception.Message, exception);
        }
    }

    public static CoreBasis.KoLRateLimiter CreateLimiter(KolibriOptions options)
    {
        if (options.DisableLimiterForTests) return new CoreBasis.KoLRateLimiter(TimeSpan.Zero, null);
        var limiter = options.Limiter ?? new LimiterOptions();
        return new CoreBasis.KoLRateLimiter(new CoreBasis.KoLLimiterOptions
        {
            // Floors: the action lane never runs faster than one request per second.
            ActionInterval = limiter.ActionInterval < CoreBasis.KoLRateLimiter.MinimumInterval ? CoreBasis.KoLRateLimiter.MinimumInterval : limiter.ActionInterval,
            ReadInterval = limiter.ReadInterval,
            ReadConcurrency = limiter.ReadConcurrency,
            MaxPerSecond = double.IsNaN(limiter.MaxPerSecond) ? 2 : limiter.MaxPerSecond <= 0 ? 0 : Math.Clamp(limiter.MaxPerSecond, 1, CoreBasis.KoLLimiterOptions.MaximumPerSecond),
        });
    }

    /// <summary>Handler chain for login.php: the cookie jar captures the session cookie, the limiter still applies.</summary>
    public static Func<CookieContainer, HttpMessageHandler> LoginHandlerFactory(KolibriClient client) => jar =>
    {
        CoreBasis.KoLAllowlistHandler.EnsureNoAutoRedirect(client.Options.HttpHandler);
        HttpMessageHandler transport = client.Options.HttpHandler is { } custom
            ? new CookieCaptureHandler(jar, new ForwardingHandler(custom))
            : new HttpClientHandler
            {
                UseCookies = true,
                CookieContainer = jar,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All
            };
        return new LaneHandler(client.Limiter, transport);
    };

    public static HttpClient CreateHttpClient(KolibriClient client, AccountId account, string cookieHeader, string userAgent, KolibriSession? events)
    {
        HttpMessageHandler transport;
        if (client.Options.HttpHandler is { } custom)
        {
            try { CoreBasis.KoLAllowlistHandler.EnsureNoAutoRedirect(custom); }
            catch (CoreBasis.KoLSecurityException exception) { throw new KolibriException(exception.Message, exception); }
            transport = new ForwardingHandler(custom);
        }
        else
        {
            transport = new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All };
        }
        HttpMessageHandler chain = new LaneHandler(client.Limiter, transport);
        if (events is not null) chain = new RequestEventsHandler(events, chain);
        var http = new HttpClient(new CoreBasis.KoLAllowlistHandler(chain, client.Policy, markDispatched: false))
        {
            BaseAddress = client.Options.BaseUri,
            Timeout = client.Options.RequestTimeout
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", cookieHeader);
        CoreBasis.KoLAllowlistHandler.MarkTrusted(http);
        return http;
    }

    /// <summary>Path and query without secrets (pwd, password, hashes, cookies).</summary>
    public static string Redact(Uri? uri)
    {
        if (uri is null) return string.Empty;
        var path = uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString.Split('?')[0];
        var query = uri.IsAbsoluteUri ? uri.Query : (uri.OriginalString.Contains('?') ? uri.OriginalString[uri.OriginalString.IndexOf('?')..] : "");
        return path + SecretParameter.Replace(query, m => m.Groups[1].Value + "=***");
    }

    private static readonly Regex SecretParameter = new(
        @"(?<=[?&])(pwd|password|pass|hash|pwdhash|response|challenge|t|token|cookie)=[^&]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Delegates to a handler the caller owns without disposing it.</summary>
    private sealed class ForwardingHandler(HttpMessageHandler target) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker = new(target, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _invoker.SendAsync(request, cancellationToken);
    }

    /// <summary>Reads Set-Cookie headers into a jar (a custom transport does not do this itself).</summary>
    private sealed class CookieCaptureHandler(CookieContainer jar, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { } uri && jar.GetCookieHeader(uri) is { Length: > 0 } header)
                request.Headers.TryAddWithoutValidation("Cookie", header);
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (request.RequestUri is { } target && response.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var value in values)
                    jar.SetCookies(target, value);
            return response;
        }
    }

    /// <summary>Waits for a start slot in the request's lane and holds it until the response headers arrive.</summary>
    private sealed class LaneHandler(CoreBasis.KoLRateLimiter limiter, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(CoreBasis.KoLAllowlistHandler.DispatchedKey, out var dispatched);
            if (dispatched is not null) dispatched.Value = false;
            var lane = EffectiveLane(request);
            var started = Stopwatch.GetTimestamp();
            using var lease = await limiter.AcquireAsync(
                lane == RequestLane.Read ? CoreBasis.KoLRequestLane.Read : CoreBasis.KoLRequestLane.Action, cancellationToken).ConfigureAwait(false);
            request.Options.Set(WaitedKey, Stopwatch.GetElapsedTime(started));
            Action? onDispatch = null;
            if (MallSend.Value is { } scope && request.Method == HttpMethod.Post
                && request.RequestUri?.AbsolutePath.EndsWith("/mallstore.php", StringComparison.OrdinalIgnoreCase) == true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var decision = await scope.CheckAsync(cancellationToken).ConfigureAwait(false);
                if (!decision.Allowed) throw new PreSendBlockedException(decision.Reason);
                onDispatch = scope.OnDispatch;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Options.TryGetValue(BeforeDispatchKey, out var beforeDispatch)) beforeDispatch();
            onDispatch?.Invoke();
            if (dispatched is not null) dispatched.Value = true;
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The lane of a request. Only a known read-only page (KoLRequestLanes allowlist) is a read; a caller may force
    /// Action on a read, but never Read on anything else (a state-changing GET such as inv_use.php stays an action).
    /// </summary>
    public static RequestLane EffectiveLane(HttpRequestMessage request)
    {
        var classified = CoreBasis.KoLRequestLanes.Classify(request) == CoreBasis.KoLRequestLane.Read ? RequestLane.Read : RequestLane.Action;
        if (request.Options.TryGetValue(LaneKey, out var forced) && forced == RequestLane.Action) return RequestLane.Action;
        return classified;
    }

    /// <summary>Raises <see cref="KolibriEvents.Request"/> for every request of a session.</summary>
    private sealed class RequestEventsHandler(KolibriSession session, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var started = Stopwatch.GetTimestamp();
            var at = DateTimeOffset.UtcNow;
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var total = Stopwatch.GetElapsedTime(started);
            request.Options.TryGetValue(WaitedKey, out var waited);
            var kind = PageKind.Normal;
            try
            {
                await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
                var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                kind = PageClassifier.Classify(request.RequestUri, (int)response.StatusCode, html, response.Headers.Location);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                kind = PageKind.Error;
            }
            var args = new RequestEventArgs(session.Account.Id, at,
                request.Method == HttpMethod.Post ? RequestMethod.Post : RequestMethod.Get,
                Redact(request.RequestUri), EffectiveLane(request), (int)response.StatusCode,
                total - waited < TimeSpan.Zero ? TimeSpan.Zero : total - waited, waited, kind);
            session.RaiseRequest(args);
            return response;
        }
    }
}

internal sealed class PreSendBlockedException(string? reason) : Exception(reason ?? "Blocked before send.");

/// <summary>Sorts a KoL answer into <see cref="PageKind"/>.</summary>
internal static class PageClassifier
{
    private static readonly Regex Maintenance = new(
        @"(down for (nightly )?maintenance|nightly maintenance|currently down for|rollover is in progress)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TooFast = new(
        @"(whoa,? slow down|too many requests|you're (clicking|doing that) too fast)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static PageKind Classify(Uri? url, int statusCode, string? html, Uri? location = null)
    {
        if (statusCode is >= 300 and < 400)
            return IsLogin(location) ? PageKind.LoginRequired : PageKind.Normal;
        if (statusCode == 429) return PageKind.TooFast;
        html ??= string.Empty;
        if (CoreBasis.KoLHtmlResponseClassifier.Classify(html) == CoreBasis.KoLHtmlResponseKind.LoginPage) return PageKind.LoginRequired;
        if (statusCode is 401 or 403) return PageKind.LoginRequired;
        if (Maintenance.IsMatch(html) && html.Length < 20_000) return PageKind.Maintenance;
        if (statusCode >= 400) return PageKind.Error;
        if (TooFast.IsMatch(html) && html.Length < 20_000) return PageKind.TooFast;
        if (CoreSpiel.KoLAdventureEncounterParser.IsNotInAFightPage(html)) return PageKind.NotInFight;
        var page = url is null ? string.Empty : (url.IsAbsoluteUri ? url.AbsolutePath : url.OriginalString.Split('?')[0]);
        if (page.EndsWith("fight.php", StringComparison.OrdinalIgnoreCase)) return PageKind.Fight;
        if (page.EndsWith("choice.php", StringComparison.OrdinalIgnoreCase) || CoreSpiel.OpenChoiceClient.LooksLikeChoicePage(html))
            return PageKind.Choice;
        return PageKind.Normal;
    }

    public static bool IsLogin(Uri? location)
        => location is not null
           && (location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?', '#')[0])
               .TrimEnd('/').EndsWith("login.php", StringComparison.OrdinalIgnoreCase);
}
