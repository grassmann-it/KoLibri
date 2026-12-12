using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using KoLibri.Internal;
using CoreBasis = KoLibri.Core.Basis;
using CoreMarkt = KoLibri.Core.Markt;
using CoreSpiel = KoLibri.Core.Spiel;

namespace KoLibri
{
    /// <summary>Eine angemeldete Sitzung eines Kontos. Alle Requests laufen über Allowlist, Limiter und IActionGuard.</summary>
    public sealed class KolibriSession : IAsyncDisposable
    {
        private const int MaxRedirects = 5;
        private readonly SemaphoreSlim _reconnectGate = new(1, 1);
        private readonly object _gate = new();
        private readonly HashSet<RelayServer> _relays = new();
        private AccountRecord _record;
        private HttpClient _http;
        private CoreSpiel.KoLAccountReadClient _read;
        private CoreMarkt.KoLMallReadClient _mallRead;
        private string? _passwordHash;
        private volatile bool _expired;
        private volatile bool _disposed;

        internal KolibriSession(KolibriClient client, AccountRecord record, string userAgent)
        {
            Client = client;
            _record = record with { UserAgent = userAgent };
            Events = new KolibriEvents();
            (_http, _read, _mallRead) = BuildClients(record.Account.Id, record.CookieHeader ?? string.Empty, userAgent);
            Character = new CharacterActions(this);
            Inventory = new InventoryReader(this);
            Adventure = new Adventurer(this);
            Mall = new Mall(this);
            Shop = new Shop(this);
            Mail = new Mailbox(this);
            PirateKeys = new PirateKeys(this);
            Daily = new DailyMarkers(client.DailyStore, DailyKey);
        }

        public Account Account
        {
            get { lock (_gate) return AccountRegistry.ToAccount(_record); }
        }
        public KolibriEvents Events { get; }
        public bool IsExpired
        {
            get
            {
                lock (_gate)
                    return _expired || string.IsNullOrWhiteSpace(_record.CookieHeader)
                        || (_record.ExpiresAt is { } at && at <= DateTimeOffset.UtcNow);
            }
        }

        public CharacterActions Character { get; }
        public InventoryReader Inventory { get; }
        public Adventurer Adventure { get; }
        public Mall Mall { get; }
        public Shop Shop { get; }
        public Mailbox Mail { get; }
        public PirateKeys PirateKeys { get; }
        public DailyMarkers Daily { get; }

        internal KolibriClient Client { get; }
        internal HttpClient Http { get { lock (_gate) { ThrowIfDisposed(); return _http; } } }
        internal CoreSpiel.KoLAccountReadClient Reader { get { lock (_gate) { ThrowIfDisposed(); return _read; } } }
        internal CoreMarkt.KoLMallReadClient MallReader { get { lock (_gate) { ThrowIfDisposed(); return _mallRead; } } }

        internal void InvalidateAccountReads()
        {
            lock (_gate) _read.Invalidate();
        }

        internal (HttpClient Http, CoreBasis.AccountCredentials Credentials) GetTransport()
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return (_http, new CoreBasis.AccountCredentials
                {
                    CookieHeader = _record.CookieHeader,
                    Username = _record.Account.PlayerName,
                    UserAgent = _record.UserAgent,
                    ExpiresAt = _record.ExpiresAt
                });
            }
        }

        /// <summary>
        /// GET auf eine relative KoL-Seite. Nur bekannte Lesepfade (Allowlist in KoLRequestLanes) laufen ohne Guard in der
        /// Read-Lane; alles andere ist eine Aktion und geht durch den <see cref="IActionGuard"/>. Ein erzwungenes
        /// <see cref="RequestLane.Read"/> macht aus einer Aktion keinen Lesezugriff.
        /// </summary>
        public Task<Page> GetPageAsync(string path, IReadOnlyDictionary<string, string>? query = null, RequestLane lane = RequestLane.Auto, CancellationToken cancellationToken = default)
            => GetPageAsync(path, query, lane, cancellationToken, beforeRedirect: null);

        /// <summary>
        /// Like the public overload; <paramref name="beforeRedirect"/> sees every redirect destination before it is requested and
        /// throws to refuse it (nothing is sent to that destination). Used by CLI commands that may only reach fixed pages.
        /// </summary>
        internal async Task<Page> GetPageAsync(string path, IReadOnlyDictionary<string, string>? query, RequestLane lane,
            CancellationToken cancellationToken, Action<Uri>? beforeRedirect)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var uri = BuildUri(path, query);
            var effective = EffectiveLane(HttpMethod.Get, uri, lane);
            if (effective == RequestLane.Action)
            {
                var target = SessionPipeline.Redact(uri);
                var action = new GuardedAction(Account.Id, GuardedActionKind.Other, $"GET {target}")
                {
                    Path = target,
                    Binding = BindRequest(HttpMethod.Get, uri)
                };
                return await GuardAsync(action, () => SendAsync(HttpMethod.Get, uri, null, lane, cancellationToken, beforeRedirect: beforeRedirect), _ => true, cancellationToken)
                    .ConfigureAwait(false);
            }
            return await SendAsync(HttpMethod.Get, uri, null, lane, cancellationToken, beforeRedirect: beforeRedirect).ConfigureAwait(false);
        }

        /// <summary>POST; fügt "pwd" automatisch hinzu, wenn es fehlt.</summary>
        public Task<Page> PostAsync(string path, IReadOnlyDictionary<string, string> form, RequestLane lane = RequestLane.Auto, CancellationToken cancellationToken = default)
            => PostAsync(path, form, lane, cancellationToken, beforeDispatch: null);

        internal async Task<Page> PostAsync(string path, IReadOnlyDictionary<string, string> form, RequestLane lane,
            CancellationToken cancellationToken, Action? beforeDispatch)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentNullException.ThrowIfNull(form);
            var uri = BuildUri(path, null);
            var fields = new Dictionary<string, string>(form, StringComparer.Ordinal);
            fields.Remove("pwd", out var passwordHash);
            if (fields.Keys.Any(key => key.Split(['[', '\0'], 2)[0].Trim().Equals("pwd", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Use the exact scalar 'pwd' field for the password hash.", nameof(form));

            // Use the same encoded field sequence for the approval and the wire, including overlapping PHP keys.
            var orderedFields = fields.OrderBy(field => field.Key, StringComparer.Ordinal).ToList();
            using var canonicalForm = new FormUrlEncodedContent(orderedFields);
            var hash = SHA256.HashData(await canonicalForm.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            var fingerprint = Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
            var target = SessionPipeline.Redact(uri);
            var action = new GuardedAction(Account.Id, GuardedActionKind.RawPost, $"POST {target} #{fingerprint}")
            {
                Path = target,
                Binding = BindRequest(HttpMethod.Post, uri, Convert.ToHexString(hash))
            };
            return await GuardAsync(action, async () =>
            {
                var pwd = passwordHash ?? await GetPasswordHashAsync(cancellationToken).ConfigureAwait(false);
                orderedFields.Add(new("pwd", pwd));
                return await SendAsync(HttpMethod.Post, uri, orderedFields, lane, cancellationToken, beforeDispatch).ConfigureAwait(false);
            }, _ => true, cancellationToken).ConfigureAwait(false);
        }

        private static string BindRequest(HttpMethod method, Uri uri, string? formHash = null)
        {
            // Keep the URI's escaped query and parameter order, including duplicate keys.
            var query = uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped).Split('&').Where(parameter =>
                Uri.UnescapeDataString(parameter.Split('=', 2)[0]) is not ("pwd" or "pwdhash"));
            var target = new { method.Method, uri.Scheme, uri.Host, uri.Port, uri.AbsolutePath, query, formHash };
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(target)));
        }

        /// <summary>api.php?what=status als JSON-Text.</summary>
        public async Task<string> GetApiAsync(string what, IReadOnlyDictionary<string, string>? query = null, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(what);
            var all = new Dictionary<string, string>(StringComparer.Ordinal) { ["what"] = what };
            if (query is not null) foreach (var (key, value) in query) all[key] = value;
            all.TryAdd("for", "KoLibri");
            var page = await SendAsync(HttpMethod.Get, BuildUri("api.php", all), null, RequestLane.Read, cancellationToken).ConfigureAwait(false);
            return page.Html;
        }

        public async Task<string> GetPasswordHashAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpClient http;
            lock (_gate)
            {
                ThrowIfDisposed();
                if (_expired || string.IsNullOrWhiteSpace(_record.CookieHeader))
                    throw new SessionExpiredException(_record.Account.Id);
                if (_passwordHash is { } known) return known;
                http = _http;
            }
            var hash = await ActAsync(() => CoreBasis.KoLPwdHashResolver.ResolveAsync(http, cancellationToken)).ConfigureAwait(false)
                ?? throw new KolibriException("KoL did not expose a request hash for this session. Sign in again; nothing was sent.");
            lock (_gate)
            {
                ThrowIfDisposed();
                if (http != _http)
                    throw new KolibriException("The session changed while reading the request hash. Try again.");
                return _passwordHash = hash;
            }
        }

        /// <summary>Neu anmelden mit gespeichertem Passwort. Wirft SessionExpiredException ohne Passwort.</summary>
        public async Task ReconnectAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            await _reconnectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                var stored = await Client.FindRecordAsync(_record.Account.Id.Value, byIdOnly: true, cancellationToken).ConfigureAwait(false) ?? _record;
                var password = stored.Password ?? _record.Password;
                if (string.IsNullOrEmpty(password))
                    throw Expire();

                var login = await Client.LoginCoreAsync(stored.Account.PlayerName, password, cancellationToken).ConfigureAwait(false);
                var userAgent = Client.LoginUserAgent;
                var (http, read, mall) = BuildClients(stored.Account.Id, login.CookieHeader ?? string.Empty, userAgent);
                HttpClient previous;
                try
                {
                    ThrowIfDisposed();
                    var renewed = await Client.SaveReconnectAsync(stored.Account, login.CookieHeader, login.ExpiresAt, cancellationToken)
                        .ConfigureAwait(false);
                    lock (_gate)
                    {
                        ThrowIfDisposed();
                        previous = _http;
                        (_http, _read, _mallRead) = (http, read, mall);
                        _record = renewed;
                        _passwordHash = null;
                        _expired = false;
                    }
                }
                catch
                {
                    http.Dispose();
                    throw;
                }
                previous.Dispose();
            }
            finally
            {
                _reconnectGate.Release();
            }
        }

        /// <summary>Startet einen lokalen Relay-Server, der den Browser mit dieser Sitzung verbindet.</summary>
        public Task<RelayServer> StartRelayAsync(RelayOptions? options = null, CancellationToken cancellationToken = default)
        {
            options ??= new RelayOptions();
            lock (_gate)
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                var session = new CoreBasis.AccountSession(
                    new CoreBasis.AccountProfile { Id = _record.Account.Id.Value, DisplayName = _record.Account.PlayerName, Role = CoreBasis.AccountRole.Main },
                    GetTransport().Credentials);
                var logPath = options.LogPath ?? (Client.StateDirectory is { } state ? Path.Combine(state, "relay-log.jsonl") : null);
                var host = CoreBasis.RelayHost.Start(session, options.Port, logPath, options.UseBrowserUserAgent, options.Output,
                    upstreamHandler: Client.Options.HttpHandler is null ? null : new NonDisposingHandler(Client.Options.HttpHandler),
                    kolOrigin: Client.Options.BaseUri.GetLeftPart(UriPartial.Authority),
                    limiter: Client.Limiter,
                    sessionCheck: options.SessionCheck);
                var relay = new RelayServer(host, ForgetRelay);
                _relays.Add(relay);
                return Task.FromResult(relay);
            }
        }

        private void ForgetRelay(RelayServer relay)
        {
            lock (_gate) _relays.Remove(relay);
        }

        public async ValueTask DisposeAsync()
        {
            RelayServer[] relays;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _passwordHash = null;
                relays = _relays.ToArray();
                _relays.Clear();
            }
            _http.Dispose();
            foreach (var relay in relays) await relay.DisposeAsync().ConfigureAwait(false);
            await _reconnectGate.WaitAsync().ConfigureAwait(false);
            _reconnectGate.Release();
            Client.Forget(this);
        }

        internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

        // ------------------------------------------------------------------ internals

        /// <summary>
        /// Marker owner, as 0.4's DailyDoneStore.AccountKey: for the CLI accounts "main"/"mallbot" it is
        /// "Main:&lt;player id&gt;", with the player id KoL itself reported in the last status read (the stored
        /// profile may not have one), else the stored id, else the name. Markers written by the 0.4 CLI stay valid.
        /// Other accounts use their account id.
        /// </summary>
        private string DailyKey()
        {
            ThrowIfDisposed();
            var account = _record.Account;
            if (account.Id.Value is not ("main" or "mallbot")) return account.Id.Value;
            var role = account.Id.Value == "main" ? "Main" : "Mallbot";
            var identity = _observedPlayerId is { Length: > 0 } seen ? seen
                : account.PlayerId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? account.PlayerName;
            return string.IsNullOrWhiteSpace(identity) ? role : $"{role}:{identity.Trim()}";
        }

        private string? _observedPlayerId;

        /// <summary>A read through the core read client: one reconnect on a login page, never stale data.</summary>
        internal async Task<T> ReadAsync<T>(Func<CoreSpiel.KoLAccountReadClient, Task<T>> read, CancellationToken cancellationToken)
        {
            T result;
            try { result = await ActAsync(() => read(Reader)).ConfigureAwait(false); }
            catch (SessionExpiredException) when (Client.Options.MayAutoReconnect)
            {
                await ReconnectAsync(cancellationToken).ConfigureAwait(false);
                result = await ActAsync(() => read(Reader)).ConfigureAwait(false);
            }
            if (result is CoreSpiel.KoLStatusSnapshot { IsStale: true } or CoreSpiel.KoLInventorySnapshot { IsStale: true })
                throw new KolibriException("KoL could not be read just now; only an older copy is available, so nothing is assumed.",
                    (result as CoreSpiel.KoLStatusSnapshot)?.RefreshFailure);
            if (result is CoreSpiel.KoLStatusSnapshot { PlayerId: { Length: > 0 } playerId })
                _observedPlayerId = playerId;
            return result;
        }

        /// <summary>A core call that changes the account: a login page ends it, nothing is repeated.</summary>
        internal async Task<T> ActAsync<T>(Func<Task<T>> call)
        {
            ThrowIfDisposed();
            try { return await call().ConfigureAwait(false); }
            catch (CoreBasis.KoLHtmlResponseException exception) when (exception.Kind == CoreBasis.KoLHtmlResponseKind.LoginPage)
            {
                throw Expire(exception);
            }
            catch (Exception exception) when (exception is CoreBasis.KoLSecurityException or CoreBasis.KoLHtmlResponseException or CoreMarkt.MallSearchParseException)
            {
                throw new KolibriException(exception.Message, exception);
            }
        }

        private SessionExpiredException Expire(Exception? inner = null)
        {
            lock (_gate)
            {
                _expired = true;
                _passwordHash = null;
                return new SessionExpiredException(_record.Account.Id, inner);
            }
        }

        internal async Task<Status> StatusAsync(CancellationToken cancellationToken)
        {
            var status = Mapping.ToStatus(await ReadAsync(r => r.FetchStatusAsync(true, cancellationToken), cancellationToken).ConfigureAwait(false), Client.Data);
            Status? before;
            lock (_gate) { before = _lastStatus; _lastStatus = status; }
            if (before is null || Changed(before, status)) RaiseStatus(before, status);
            return status;
        }

        private Status? _lastStatus;

        private static bool Changed(Status a, Status b)
            => a.Hp != b.Hp || a.MaxHp != b.MaxHp || a.Mp != b.Mp || a.MaxMp != b.MaxMp || a.Meat != b.Meat
               || a.Adventures != b.Adventures || a.Level != b.Level || a.Fullness != b.Fullness || a.Inebriety != b.Inebriety
               || a.Spleen != b.Spleen || a.FamiliarId != b.FamiliarId || !a.Effects.SequenceEqual(b.Effects);


        private (HttpClient, CoreSpiel.KoLAccountReadClient, CoreMarkt.KoLMallReadClient) BuildClients(AccountId account, string cookieHeader, string userAgent)
        {
            var http = SessionPipeline.CreateHttpClient(Client, account, cookieHeader, userAgent, this);
            var resolver = Client.Data.ItemNameResolver;
            var read = new CoreSpiel.KoLAccountReadClient(http, Client.Options.BaseUri, securityPolicy: Client.Policy, itemNameResolver: resolver)
            {
                ReadCharsheetForOrganLimits = true
            };
            var mall = new CoreMarkt.KoLMallReadClient(http, Client.Options.BaseUri, securityPolicy: Client.Policy, itemNameResolver: resolver);
            return (http, read, mall);
        }

        internal Uri BuildUri(string path, IReadOnlyDictionary<string, string>? query)
        {
            ThrowIfDisposed();
            var relative = path.TrimStart('/');
            if (query is { Count: > 0 })
            {
                var q = string.Join('&', query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
                relative += (relative.Contains('?') ? "&" : "?") + q;
            }
            var uri = new Uri(Client.Options.BaseUri, relative);
            try { Client.Policy.EnsureAllowed(uri, "KoLibri request"); }
            catch (CoreBasis.KoLSecurityException exception) { throw new KolibriException(exception.Message, exception); }
            return uri;
        }

        private static RequestLane EffectiveLane(HttpMethod method, Uri uri, RequestLane lane)
        {
            using var probe = new HttpRequestMessage(method, uri);
            probe.Options.Set(SessionPipeline.LaneKey, lane);
            return SessionPipeline.EffectiveLane(probe);
        }

        /// <summary>
        /// Sends one request (no guard) and follows redirects inside the allowlist. A login page triggers one
        /// reconnect with the stored password, but only read-lane requests are repeated afterwards.
        /// </summary>
        internal async Task<Page> SendAsync(HttpMethod method, Uri uri, IReadOnlyList<KeyValuePair<string, string>>? form, RequestLane lane,
            CancellationToken cancellationToken, Action? beforeDispatch = null, Action<Uri>? beforeRedirect = null)
        {
            ThrowIfDisposed();
            var effective = EffectiveLane(method, uri, lane);
            var page = await ActAsync(() => SendOnceAsync(method, uri, form, lane, cancellationToken, beforeDispatch, beforeRedirect)).ConfigureAwait(false);
            if (page.Kind == PageKind.LoginRequired)
            {
                var expired = Expire();
                if (effective == RequestLane.Read && Client.Options.MayAutoReconnect && !string.IsNullOrEmpty(_record.Password ?? (await Client.FindRecordAsync(_record.Account.Id.Value, true, cancellationToken).ConfigureAwait(false))?.Password))
                {
                    await ReconnectAsync(cancellationToken).ConfigureAwait(false);
                    page = await ActAsync(() => SendOnceAsync(method, uri, form, lane, cancellationToken, null, beforeRedirect)).ConfigureAwait(false);
                    if (page.Kind != PageKind.LoginRequired) return Check(page);
                    expired = Expire();
                }
                throw expired;
            }
            return Check(page);
        }

        private static Page Check(Page page) => page.Kind switch
        {
            PageKind.Maintenance => throw new UnexpectedPageException(page, "KoL is down for maintenance."),
            PageKind.TooFast => throw new UnexpectedPageException(page, "KoL asked to slow down; nothing more was sent."),
            PageKind.Error => throw new UnexpectedPageException(page, $"KoL answered HTTP {page.StatusCode}."),
            _ => page
        };

        private async Task<Page> SendOnceAsync(HttpMethod method, Uri uri, IReadOnlyList<KeyValuePair<string, string>>? form, RequestLane lane,
            CancellationToken cancellationToken, Action? beforeDispatch = null, Action<Uri>? beforeRedirect = null)
        {
            var http = Http; // keep all redirects on one cookie/User-Agent pair
            var current = uri;
            var currentMethod = method;
            var currentForm = form;
            for (var redirect = 0; ; redirect++)
            {
                using var request = new HttpRequestMessage(currentMethod, current);
                if (currentForm is not null) request.Content = new FormUrlEncodedContent(currentForm);
                request.Options.Set(SessionPipeline.LaneKey, lane);
                if (redirect == 0 && beforeDispatch is not null) request.Options.Set(SessionPipeline.BeforeDispatchKey, beforeDispatch);
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    var destination = Client.Policy.ResolveRedirect(current, location.OriginalString);
                    if (PageClassifier.IsLogin(destination))
                        return new Page(current, status, string.Empty, PageKind.LoginRequired, DateTimeOffset.UtcNow);
                    if (redirect >= MaxRedirects)
                        throw new KolibriException("KoL exceeded the redirect limit.");
                    beforeRedirect?.Invoke(destination);
                    current = destination;
                    // A redirect after a POST is followed with GET, like a browser does.
                    currentMethod = HttpMethod.Get;
                    currentForm = null;
                    continue;
                }
                var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var kind = PageClassifier.Classify(current, status, html, response.Headers.Location);
                return new Page(current, status, html, kind, DateTimeOffset.UtcNow);
            }
        }

        /// <summary>Runs <paramref name="body"/> under the configured <see cref="IActionGuard"/>.</summary>
        internal async Task<T> GuardAsync<T>(GuardedAction action, Func<Task<T>> body, Func<T, bool> succeeded, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            try { return await RunGuardedAsync(action, body, succeeded, cancellationToken).ConfigureAwait(false); }
            catch (CoreSpiel.CharacterActionOutcomeUnknownException exception)
            {
                throw new KolibriException(exception.Message, exception);
            }
        }

        private async Task<T> RunGuardedAsync<T>(GuardedAction action, Func<Task<T>> body, Func<T, bool> succeeded, CancellationToken cancellationToken)
        {
            var guard = Client.Options.ActionGuard;
            if (guard is null) return await body().ConfigureAwait(false);
            var decision = await guard.CheckAsync(action, cancellationToken).ConfigureAwait(false);
            if (!decision.Allowed)
                throw new ActionDeniedException(action, decision.Reason ?? "The action guard refused the action.");
            var ok = false;
            try
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                var result = await body().ConfigureAwait(false);
                ok = succeeded(result);
                return result;
            }
            catch (CoreSpiel.KoLMailCanceledAfterSendException) when (action.Kind == GuardedActionKind.SendMail)
            {
                ok = true; // KMail may already have delivered the attached meat.
                throw;
            }
            finally
            {
                await guard.CompletedAsync(action, ok, CancellationToken.None).ConfigureAwait(false);
            }
        }

        internal void RaiseRequest(RequestEventArgs args) => Raise(e => e.OnRequest(args), args.Account, nameof(KolibriEvents.Request));
        internal void RaiseEncounter(Encounter encounter)
            => Raise(e => e.OnEncounter(new EncounterEventArgs(Account.Id, DateTimeOffset.UtcNow, encounter)), Account.Id, nameof(KolibriEvents.Encounter));
        internal void RaiseFightEnded(FightResult result)
            => Raise(e => e.OnFightEnded(new FightEndedEventArgs(Account.Id, DateTimeOffset.UtcNow, result)), Account.Id, nameof(KolibriEvents.FightEnded));
        internal void RaiseItems(IEnumerable<InventoryItem> items, ItemSource source)
        {
            foreach (var item in items)
                Raise(e => e.OnItemAcquired(new ItemAcquiredEventArgs(Account.Id, DateTimeOffset.UtcNow, item, source)), Account.Id, nameof(KolibriEvents.ItemAcquired));
        }
        internal void RaiseStatus(Status? before, Status after)
            => Raise(e => e.OnStatusChanged(new StatusChangedEventArgs(Account.Id, DateTimeOffset.UtcNow, before, after)), Account.Id, nameof(KolibriEvents.StatusChanged));

        private void Raise(Func<KolibriEvents, List<Exception>> raise, AccountId account, string name)
        {
            foreach (var target in new[] { Events, Client.Events })
            {
                var failures = raise(target);
                foreach (var failure in failures)
                    target.OnHandlerFailed(new HandlerFailedEventArgs(account, DateTimeOffset.UtcNow, name, failure));
            }
        }

        private sealed class NonDisposingHandler(HttpMessageHandler target) : HttpMessageHandler
        {
            private readonly HttpMessageInvoker _invoker = new(target, disposeHandler: false);
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _invoker.SendAsync(request, cancellationToken);
        }
    }

    public enum RequestLane { Auto, Read, Action }

    public enum PageKind { Normal, Fight, Choice, NotInFight, LoginRequired, Maintenance, TooFast, Error }

    public sealed record Page(Uri Url, int StatusCode, string Html, PageKind Kind, DateTimeOffset ReceivedAt);

    public sealed class RelayOptions
    {
        public int Port { get; init; }
        public string? LogPath { get; init; }
        public bool UseBrowserUserAgent { get; init; }
        /// <summary>Gets one line per relayed request (redacted), e.g. for a console. Ergänzt in 0.5 Schritt 3.</summary>
        public Action<string>? Output { get; init; }
        /// <summary>
        /// Vor jeder weitergeleiteten Anfrage gefragt: null leitet weiter, ein Text lehnt mit dieser Meldung ab
        /// (z. B. "das Konto hat sich neu angemeldet"). Ergänzt in Schritt 3 (Desktop-Browser).
        /// </summary>
        public Func<Task<string?>>? SessionCheck { get; init; }
    }

    public sealed class RelayServer : IAsyncDisposable
    {
        private readonly CoreBasis.RelayHost _host;

        private readonly Action<RelayServer> _onDispose;

        internal RelayServer(CoreBasis.RelayHost host, Action<RelayServer> onDispose)
        {
            _host = host;
            _onDispose = onDispose;
        }

        public Uri BaseUri => new(_host.Origin + "/");
        /// <summary>URL, die den Browser anmeldet und auf <paramref name="path"/> weiterleitet.</summary>
        public Uri EntryUri(string path = "main.php") => new(_host.EnterUrl(path));
        public ValueTask DisposeAsync()
        {
            _host.Dispose();
            _onDispose(this);
            return ValueTask.CompletedTask;
        }
    }
}
