using System.Globalization;
using System.Net;
using System.Text.Json;
using KoLibri.Extras;
using KoLibri.Internal;
using KoLibri.Safety;
using KoLibri.Tests.Desktop;
using Xunit;

namespace KoLibri.Tests;

public sealed class ArchitectureReviewTests : IDisposable
{
    private static readonly AccountId Main = new("main");
    private readonly DirectoryInfo _state = Directory.CreateTempSubdirectory("kolibri-architecture-");

    [Theory]
    [InlineData(GuardedActionKind.MallBuy)]
    [InlineData(GuardedActionKind.Adventure)]
    public async Task Budget_guards_reserve_across_instances_and_release_on_denial(GuardedActionKind kind)
    {
        var path = Path.Combine(_state.FullName, "usage.json");
        var firstLedger = new UsageLedger(path);
        var secondLedger = new UsageLedger(path);
        var firstGuard = new BudgetGuard([new Budget(Main, 100, 10)], firstLedger);
        var secondGuard = new BudgetGuard([new Budget(Main, 100, 10)], secondLedger);
        var action = new GuardedAction(Main, kind, "first") { Meat = kind == GuardedActionKind.MallBuy ? 60 : 0, Quantity = 6 };
        var actions = new[] { action, action with { Summary = "second" } };
        IActionGuard[] guards = [firstGuard, secondGuard];

        var decisions = await Task.WhenAll(guards.Select((guard, i) => Task.Run(async () => await guard.CheckAsync(actions[i], default))));
        var allowed = Assert.Single(decisions.Select((d, i) => (d, i)), x => x.d.Allowed);
        Assert.False((await guards[1 - allowed.i].CheckAsync(actions[allowed.i], default)).Allowed);
        await guards[allowed.i].CompletedAsync(actions[allowed.i], succeeded: false, default);

        var deny = new RecordingGuard { Decide = _ => GuardDecision.Deny("second guard denied") };
        Assert.False((await new CompositeGuard(firstGuard, deny).CheckAsync(action, default)).Allowed);
        var composite = new CompositeGuard(firstGuard, secondGuard);
        Assert.True((await composite.CheckAsync(actions[1], default)).Allowed);
        await composite.CompletedAsync(actions[1], succeeded: true, default);
        Assert.Equal(action.Meat, firstLedger.MeatSpentToday(Main));
        Assert.Equal(kind == GuardedActionKind.Adventure ? 6 : 0, firstLedger.TurnsSpentToday(Main));
    }

    [Fact]
    public async Task Budget_holds_survive_rollover_until_booked_or_released()
    {
        var path = Path.Combine(_state.FullName, "usage.json");
        var rollover = new DateTimeOffset(2026, 11, 22, 3, 30, 0, TimeSpan.Zero);
        var now = rollover.AddSeconds(-1);
        var firstLedger = new UsageLedger(path, () => now);
        var secondLedger = new UsageLedger(path, () => now);
        var firstGuard = new BudgetGuard([new Budget(Main, 1_000)], firstLedger);
        var secondGuard = new BudgetGuard([new Budget(Main, 1_000)], secondLedger);
        var first = new GuardedAction(Main, GuardedActionKind.MallBuy, "first") { Meat = 600 };
        var second = first with { Summary = "second" };
        var released = first with { Summary = "released", Meat = 100 };
        var fitsAfterRelease = first with { Summary = "fits after release", Meat = 400 };
        firstLedger.Record(Main, 300, 0);
        Assert.True((await firstGuard.CheckAsync(first, default)).Allowed);
        Assert.True((await firstGuard.CheckAsync(released, default)).Allowed);

        now = rollover;
        secondLedger.Record(new AccountId("another"), 1, 0);
        Assert.Equal(0, secondLedger.MeatSpentToday(Main));
        Assert.False((await secondGuard.CheckAsync(second, default)).Allowed);
        await firstGuard.CompletedAsync(first, succeeded: true, default);
        Assert.Equal(600, secondLedger.MeatSpentToday(Main));
        Assert.False((await secondGuard.CheckAsync(fitsAfterRelease, default)).Allowed);
        await firstGuard.CompletedAsync(released, succeeded: false, default);
        Assert.True((await secondGuard.CheckAsync(fitsAfterRelease, default)).Allowed);
    }

    [Fact]
    public async Task An_abandoned_budget_hold_is_dropped_at_the_second_rollover()
    {
        // A process that reserved and then died never settles; its hold may block one more day, not forever.
        var path = Path.Combine(_state.FullName, "usage.json");
        var rollover = new DateTimeOffset(2026, 11, 22, 3, 30, 0, TimeSpan.Zero);
        var now = rollover.AddSeconds(-1);
        var crashed = new BudgetGuard([new Budget(Main, 1_000)], new UsageLedger(path, () => now));
        var full = new GuardedAction(Main, GuardedActionKind.MallBuy, "full") { Meat = 1_000 };
        Assert.True((await crashed.CheckAsync(full, default)).Allowed);

        var later = new BudgetGuard([new Budget(Main, 1_000)], new UsageLedger(path, () => now));
        now = rollover;
        Assert.False((await later.CheckAsync(full with { Summary = "next day" }, default)).Allowed);
        now = rollover.AddDays(1);
        Assert.True((await later.CheckAsync(full with { Summary = "day after" }, default)).Allowed);
    }

    [Fact]
    public async Task Cancelled_inventory_verification_counts_a_confirmed_purchase_against_the_budget()
    {
        using var cancellation = new CancellationTokenSource();
        var path = Path.Combine(_state.FullName, "usage.json");
        using var audit = new AuditJournal(Path.Combine(_state.FullName, "audit.jsonl"));
        var guard = new CompositeGuard(new BudgetGuard([new Budget(Main, 100, null)], new UsageLedger(path)), audit);
        var kol = MallKit.Kol(100, "{}")
            .On("POST mallstore.php", "You acquire an item: <b>11-leaf clover</b>. You spent 100 Meat.")
            .On("GET api.php?what=inventory", (_, _) =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });
        await using var client = TestClient.Create(kol, guard: guard, state: _state.FullName);
        await using var session = await client.OpenAsync("main");
        var quote = await session.Mall.QuoteAsync(new PurchaseOrder(MallKit.Clover, 1, 100));

        var result = await session.Mall.BuyAsync(quote, cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(PurchaseStatus.Unclear, result.Status);
        Assert.Equal(100, result.MeatSpent);
        Assert.Equal(100, new UsageLedger(path).MeatSpentToday(Main));
        Assert.Equal("MallBuy:completed", audit.Read()[^1].Kind);
        await Assert.ThrowsAsync<ActionDeniedException>(() => session.Mall.BuyAsync(quote));
        Assert.Single(MallKit.Purchases(kol));
    }

    [Fact]
    public async Task Cancelled_in_flight_KMail_counts_attached_meat_against_the_library_budget()
    {
        using var cancellation = new CancellationTokenSource();
        var ledger = new UsageLedger(Path.Combine(_state.FullName, "usage.json"));
        var guard = new BudgetGuard([new Budget(Main, 100, null)], ledger);
        var kol = new FakeKol().On("POST sendmessage.php", (_, _) =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        await using var client = TestClient.Create(kol, guard: guard, state: _state.FullName);
        await using var session = await client.OpenAsync("main");
        var mail = new MailMessage("recipient", "test") { Meat = 100 };

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Mail.SendAsync(mail, cancellation.Token));

        Assert.True(Mailbox.MayHaveDispatched(error));
        Assert.Equal(100, ledger.MeatSpentToday(Main));
        await Assert.ThrowsAsync<ActionDeniedException>(() => session.Mail.SendAsync(mail));
        Assert.Equal(1, kol.Count("POST", "sendmessage.php"));
    }

    [Fact]
    public async Task Audit_journal_keeps_one_chain_across_writers()
    {
        var path = Path.Combine(_state.FullName, "audit.jsonl");
        using var first = new AuditJournal(path);
        using var second = new AuditJournal(path);
        var action = new GuardedAction(Main, GuardedActionKind.Use, "use");
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
            await (i % 2 == 0 ? first : second).CheckAsync(action, default))));
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), second.Read().Select(row => row.Sequence));
        await first.CheckAsync(action with { Summary = new string('ä', 4096) }, default);
        // A complete last row can be missing its final newline after a partial append.
        File.WriteAllText(path, File.ReadAllText(path).TrimEnd('\n'));
        await second.CompletedAsync(action, succeeded: true, default);
        Assert.Equal(22, second.Read()[^1].Sequence);
        Assert.Null(first.Verify());
    }

    [Fact]
    public async Task Security_and_mall_exceptions_keep_their_core_causes()
    {
        var kol = new FakeKol()
            .On("GET charpane.php", (_, _) => FakeKol.Redirect("https://foreign.invalid/login.php"))
            .On("POST mall.php", "<html><body>Unexpected mall markup</body></html>");
        await using var client = TestClient.Create(kol, state: _state.FullName);
        await using var session = await client.OpenAsync("main");

        var baseUri = Assert.Throws<KolibriException>(() => KolibriClient.Create(new KolibriOptions { BaseUri = new Uri("http://kol.invalid/") }));
        var foreign = await Assert.ThrowsAsync<KolibriException>(() => session.GetPageAsync("https://foreign.invalid/"));
        var redirect = await Assert.ThrowsAsync<KolibriException>(() => session.GetPageAsync("charpane.php"));
        var parse = await Assert.ThrowsAsync<KolibriException>(() => session.Mall.GetOffersAsync(123, refresh: true));

        Assert.All(new[] { baseUri, foreign, redirect }, e => Assert.Equal("KoLSecurityException", e.InnerException?.GetType().Name));
        Assert.Equal("MallSearchParseException", parse.InnerException?.GetType().Name);
        Assert.False(session.IsExpired);
        Assert.Equal(2, kol.Requests.Count);
    }

    [Fact]
    public async Task First_cast_with_unreadable_followup_is_unclear()
    {
        var kol = new FakeKol();
        kol.On("POST runskillz.php", (_, _) =>
        {
            kol.On("GET api.php?what=status", (_, _) => FakeKol.Html("Unavailable", HttpStatusCode.BadGateway));
            return FakeKol.Html("An unverified cast");
        });
        await using var client = TestClient.Create(kol, state: _state.FullName);
        await using var session = await client.OpenAsync("main");

        var result = await session.Character.CastAsync(1001);

        Assert.Equal(ActionStatus.Unclear, result.Status);
        Assert.Equal(1, kol.Count("POST", "runskillz.php"));
    }

    [Theory]
    [InlineData("rest", "POST campground.php", false)]
    [InlineData("rest", "POST campground.php", true)]
    [InlineData("pirate", "GET inv_use.php", false)]
    [InlineData("pirate", "GET inv_use.php", true)]
    [InlineData("shop", "POST backoffice.php", false)]
    [InlineData("shop", "POST backoffice.php", true)]
    [InlineData("pwd", "GET api.php?what=status", false)]
    [InlineData("pwd", "GET api.php?what=status", true)]
    [InlineData("login", "POST login.php", true)]
    public async Task Cancellation_and_login_redirects_reach_the_public_caller(string action, string route, bool cancel)
    {
        using var cts = new CancellationTokenSource();
        var kol = new FakeKol()
            .On("GET api.php?what=inventory", """{"11386":1,"11387":1,"11388":1,"11389":1}""")
            .On("GET backoffice.php", """<html><body>Shop <input name="pwd" value="0123456789abcdef"></body></html>""")
            .On("GET login.php", "<html><body>login <input name=loginname></body></html>")
            .On(route, (_, _) =>
            {
                if (!cancel) return FakeKol.Redirect("login.php");
                cts.Cancel();
                throw new TaskCanceledException();
            });
        await using var client = TestClient.Create(kol, state: _state.FullName);
        await using var session = await client.OpenAsync("main");

        Task RunAsync() => action switch
        {
            "rest" => session.Character.RestAsync(cancellationToken: cts.Token),
            "pirate" => session.PirateKeys.AssembleAsync(1, cts.Token),
            "shop" => session.Shop.AddAsync(1, 1, 100, cancellationToken: cts.Token),
            "pwd" => session.GetPasswordHashAsync(cts.Token),
            _ => client.LoginAsync("Tester", "offline", cancellationToken: cts.Token)
        };

        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(RunAsync);
            Assert.False(session.IsExpired);
        }
        else
        {
            var error = await Assert.ThrowsAsync<SessionExpiredException>(RunAsync);
            Assert.Equal("KoLHtmlResponseException", error.InnerException?.GetType().Name);
            Assert.True(session.IsExpired);
        }
        Assert.Equal(action == "login" ? 1 : 0, kol.Count("GET", "login.php"));
        Assert.DoesNotContain(kol.Requests, request => request.Path.StartsWith("/charpane.php") || request.Path.StartsWith("/inventory.php"));
    }

    [Fact]
    public async Task Seller_name_and_store_id_exclude_own_shops()
    {
        var html = MallKit.SearchPage(100).Replace("Crazy Gordon</b></a>", """Special Shop</b></a> <a href="showplayer.php?who=56226">OwnSeller</a>""");
        var kol = new FakeKol().On("POST mall.php", html);
        await using var client = TestClient.Create(kol, state: _state.FullName);
        await using var session = await client.OpenAsync("main");
        var offers = await session.Mall.GetOffersAsync(MallKit.Clover);

        var listing = Assert.Single(offers.Listings);
        Assert.Equal("Special Shop", listing.StoreName);
        Assert.Equal("OwnSeller", listing.SellerName);

        var reprice = ShopRepricer.Suggest(new ShopListing(MallKit.Clover, "Clover", 3, 110, 0), offers, new HashSet<int>(), null,
            new ShopRepricerOptions { OwnStoreNames = new HashSet<string> { "ownseller" } });
        Assert.Equal(1, reprice.OwnListingsExcluded);
        Assert.Null(reprice.CompetitorFloor);

        var settings = new ItemArbitrageSettings { ReferencePrice = 300 };
        var byName = await ItemArbitrageService.PlanAsync(session, MallKit.Clover, settings, ownStoreNames: new HashSet<string> { "ownseller" });
        var byId = await ItemArbitrageService.PlanAsync(session, MallKit.Clover, settings, ownStoreIds: new HashSet<string> { MallKit.Store.ToString(CultureInfo.InvariantCulture) });
        Assert.All(new[] { byName, byId }, plan =>
        {
            Assert.Empty(plan.Steps);
            Assert.Equal(ArbitrageSkipReason.OwnShop, Assert.Single(plan.Skipped).Reason);
        });
    }

    [Fact]
    public async Task Arbitrage_guard_denial_releases_the_reservation()
    {
        var kol = MallKit.Kol(100);
        var guard = new RecordingGuard { Decide = _ => GuardDecision.Deny("denied") };
        await using var client = TestClient.Create(kol, guard: guard, state: _state.FullName);
        await using var session = await client.OpenAsync("main");
        var ledger = new ArbitrageSpendLedger(Path.Combine(_state.FullName, "arbitrage.json"));
        var settings = new ItemArbitrageSettings { ReferencePrice = 300, UnitsPerRun = 1 };
        var plan = await ItemArbitrageService.PlanAsync(session, MallKit.Clover, settings);

        var result = await new ItemArbitrageExecutor(session, ledger, "main", settings).ExecuteAsync(plan);

        Assert.Equal(ArbitrageStepStatus.NotSent, Assert.Single(result.Steps).Status);
        Assert.Equal(0, ledger.CountedToday("main"));
        Assert.Empty(MallKit.Purchases(kol));
    }

    [Fact]
    public async Task Arbitrage_rechecks_the_new_day_budget_at_the_Mall_POST()
    {
        var clock = new MallKit.Clock(MallKit.Now);
        var path = Path.Combine(_state.FullName, "arbitrage.json");
        var ledger = new ArbitrageSpendLedger(path, clock);
        var other = new ArbitrageSpendLedger(path, clock);
        var kol = new FakeKol().On("POST mall.php", MallKit.SearchPage(100)).On("GET api.php?what=inventory", (_, _) =>
        {
            Assert.Equal(100, ledger.ReservedAmount("main"));
            clock.Value = MallKit.Now.AddDays(1);
            Assert.True(other.TryReserve("main", 1_000, 1_000, out _, out _));
            return FakeKol.Html("{}");
        });
        await using var client = TestClient.Create(kol, state: _state.FullName);
        await using var session = await client.OpenAsync("main");
        var settings = new ItemArbitrageSettings { ReferencePrice = 300, UnitsPerRun = 1, Budget = 1_000, MeatReserve = 0 };
        var plan = await ItemArbitrageService.PlanAsync(session, MallKit.Clover, settings);
        Assert.Single(plan.Steps);

        var result = await new ItemArbitrageExecutor(session, ledger, "main", settings).ExecuteAsync(plan);

        Assert.Equal(ArbitrageStepStatus.NotSent, Assert.Single(result.Steps).Status);
        Assert.Empty(MallKit.Purchases(kol));
        Assert.Equal(1_000, ledger.CountedToday("main"));
    }

    [Fact]
    public async Task State_directory_contains_relay_and_daily_files_and_disposal_stops_new_work()
    {
        var kol = new FakeKol().On("GET main.php", "<html><body>Offline relay</body></html>");
        await using var client = TestClient.Create(kol, state: _state.FullName);
        var session = await client.OpenAsync("main");
        session.Daily.MarkDone("synthetic-marker");
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var relay = await session.StartRelayAsync(new RelayOptions
        {
            Output = line => { if (line.StartsWith("GET  /main.php", StringComparison.Ordinal)) logged.TrySetResult(); }
        });
        using var browser = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        Assert.Contains("Offline relay", await browser.GetStringAsync(relay.EntryUri()));
        await logged.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(File.Exists(Path.Combine(_state.FullName, "daily-done.json")));
        Assert.True(File.Exists(Path.Combine(_state.FullName, "relay-log.jsonl")));

        await session.DisposeAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => browser.GetStringAsync(relay.BaseUri));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.StartRelayAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.GetPasswordHashAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReconnectAsync());
        Assert.Throws<ObjectDisposedException>(() => session.Daily.MarkDone("after-disposal"));
        await client.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetPriceHistoryAsync(1));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.OpenAsync("main"));
    }

    [Fact]
    public async Task Password_hash_cache_is_scoped_to_the_session()
    {
        static FakeKol Game(string hash)
            => new FakeKol().On("GET api.php?what=status", $$"""{"pwd":"{{hash}}"}""");
        await using var first = TestClient.Create(Game("1234567890abcdef"), state: _state.FullName);
        await using var second = TestClient.Create(Game("abcdef1234567890"), state: _state.FullName);
        await using var a = await first.OpenAsync("main");
        await using var b = await second.OpenAsync("main");

        Assert.Equal("1234567890abcdef", await a.GetPasswordHashAsync());
        Assert.Equal("abcdef1234567890", await b.GetPasswordHashAsync());
    }

    [Fact]
    public async Task Daily_markers_for_a_custom_account_store_live_with_the_client()
    {
        var options = new KolibriOptions { AccountStore = MemoryAccountStore.WithMain(), HttpHandler = new FakeKol() };
        await using var client = KolibriClient.Create(options);
        await using var one = await client.OpenAsync("main");
        await using var two = await client.OpenAsync("main");
        await using var separate = KolibriClient.Create(options);
        await using var three = await separate.OpenAsync("main");

        one.Daily.MarkDone("test-" + _state.Name);

        Assert.True(two.Daily.IsDone("test-" + _state.Name));
        Assert.False(three.Daily.IsDone("test-" + _state.Name));
    }

    [Fact]
    public async Task Grant_files_are_updated_across_instances_and_corrupt_input_is_preserved()
    {
        var path = Path.Combine(_state.FullName, "grants.json");
        var first = new Safety.Access.GrantStore(path);
        var second = new Safety.Access.GrantStore(path);
        var rights = new Dictionary<string, Safety.Access.RightLimit>();
        var existing = first.Create("old", ["main"], rights, TimeSpan.FromDays(1)).Grant;
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            (i % 2 == 0 ? first : second).Create($"new-{i}", ["main"], rights, TimeSpan.FromDays(1));
        })).Append(Task.Run(() => { second.Revoke(existing.Id); })));
        Assert.Equal(13, first.List().Count);
        Assert.NotNull(first.Get(existing.Id)?.RevokedAt);

        File.WriteAllText(path, "null");
        Assert.Throws<JsonException>(() => first.Create("extra", ["main"], rights, TimeSpan.FromDays(1)));
        Assert.Throws<JsonException>(() => second.Revoke(existing.Id));
        Assert.Equal("null", File.ReadAllText(path));
    }

    [Fact]
    public async Task Role_accounts_reload_and_keep_corrupt_labels_untouched()
    {
        var first = new RoleAccountStore(_state.FullName);
        var second = new RoleAccountStore(_state.FullName);
        Assert.Empty(await first.LoadAsync(default));
        var main = Record("main", "Main label");
        var mallbot = Record("mallbot", "Mallbot label");
        await Task.WhenAll(first.SaveAsync(main, default), second.SaveAsync(mallbot, default));
        Assert.Equal(new[] { "Main label", "Mallbot label" }, (await first.LoadAsync(default)).Select(r => r.Account.Label));

        var labels = Path.Combine(_state.FullName, "account-labels.json");
        File.WriteAllText(labels, "{broken");
        await Assert.ThrowsAsync<JsonException>(() => second.DeleteAsync(Main, default));
        await Assert.ThrowsAsync<JsonException>(() => first.SaveAsync(main, default));
        Assert.Equal("{broken", File.ReadAllText(labels));
    }

    [Fact]
    public async Task Reconnect_keeps_labels_and_tags_changed_while_login_is_in_flight()
    {
        var store = new RoleAccountStore(_state.FullName);
        await store.SaveAsync(Record("main", "Before") with { CookieHeader = "PHPSESSID=old", Password = "offline" }, default);
        var kol = new FakeKol()
            .On("GET login.php", "<html><body>login <input name=loginname></body></html>")
            .On("POST login.php", (_, _) =>
            {
                var response = FakeKol.Redirect("main.php");
                response.Headers.Add("Set-Cookie", "PHPSESSID=renewed; path=/");
                return response;
            });
        using var transport = new HeldActionLane(kol, "/login.php");
        await using var client = KolibriClient.Create(new KolibriOptions
        {
            HttpHandler = transport,
            StateDirectory = _state.FullName,
            UserAgent = "KoLibriTest/5.0",
            DisableLimiterForTests = true
        });
        await using var session = await client.OpenAsync("main");
        var reconnect = session.ReconnectAsync();
        try
        {
            await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await new RoleAccountStore(_state.FullName).SetLabelAsync(Main, "After", ["updated"], default);
        }
        finally
        {
            transport.Release.TrySetResult();
            await reconnect;
        }

        var renewed = Assert.Single(await store.LoadAsync(default));
        Assert.Equal(("PHPSESSID=renewed", "KoLibriTest/5.0"), (renewed.CookieHeader, renewed.UserAgent));
        Assert.Equal("After", renewed.Account.Label);
        Assert.Equal(["updated"], renewed.Account.Tags);
        Assert.Equal("After", session.Account.Label);
        Assert.Equal(["updated"], session.Account.Tags);
    }

    [Theory]
    [InlineData(null, "Edited")]
    [InlineData("Explicit", "Explicit")]
    public async Task Fresh_login_saves_latest_metadata_and_honors_explicit_label(string? label, string expected)
    {
        var store = new RoleAccountStore(_state.FullName);
        await store.SaveAsync(Record("main", "Before"), default);
        var stale = Assert.Single(await store.LoadAsync(default));
        await new RoleAccountStore(_state.FullName).SetLabelAsync(Main, "Edited", ["new-tag"], default);

        var saved = await store.SaveLoginAsync(stale with { CookieHeader = "PHPSESSID=new" }, "KoLibriTest/5.0", label, default);
        var persisted = Assert.Single(await store.LoadAsync(default));

        Assert.Equal(expected, saved.Account.Label);
        Assert.Equal(["new-tag"], saved.Account.Tags);
        Assert.Equal(saved.Account.Label, persisted.Account.Label);
        Assert.Equal(saved.Account.Tags.ToArray(), persisted.Account.Tags.ToArray());
        Assert.Equal(("PHPSESSID=new", "KoLibriTest/5.0"), (persisted.CookieHeader, persisted.UserAgent));
    }

    [Fact]
    public async Task Mailbox_changes_require_the_mail_right_and_limiter_defaults_match_the_spec()
    {
        var limiter = new LimiterOptions();
        Assert.Equal(TimeSpan.FromSeconds(2), limiter.ActionInterval);
        Assert.Equal(TimeSpan.FromSeconds(1), limiter.ReadInterval);
        var grants = new JsonGrantStore(Path.Combine(_state.FullName, "mail-grants.json"));
        await grants.SaveAsync(new Grant("subject", Main, Rights.RawPost, null), default);
        var guard = new GrantGuard("subject", grants, new UsageLedger(Path.Combine(_state.FullName, "usage.json")));
        var kol = new FakeKol();
        await using var client = TestClient.Create(kol, guard: guard, state: _state.FullName);
        await using var session = await client.OpenAsync("main");

        await Assert.ThrowsAsync<ActionDeniedException>(() => session.Mail.SaveAsync("123"));
        await Assert.ThrowsAsync<ActionDeniedException>(() => session.Mail.DeleteAsync(MailFolder.Saved, "123"));
        Assert.Empty(kol.Requests);

        await grants.SaveAsync(new Grant("subject", Main, Rights.SendMail, null), default);
        await session.Mail.SaveAsync("123");
        await session.Mail.DeleteAsync(MailFolder.Saved, "123");
        Assert.Equal(2, kol.Count("POST", "messages.php"));
        Assert.All(kol.Requests.Where(r => r.Method == "POST"), r => Assert.Contains("sel123=on", r.Form));
    }

    [Fact]
    public async Task Legacy_cookie_and_reconnect_keep_user_agent_with_its_cookie()
    {
        var store = new RoleAccountStore(_state.FullName);
        await store.SaveAsync(Record("main", null) with { CookieHeader = "PHPSESSID=legacy", Password = "offline" }, default);
        var legacy = Assert.Single(await store.LoadAsync(default));
        var sent = new List<(string Cookie, string UserAgent)>();
        var kol = new FakeKol()
            .On("GET login.php", "<html><body>login <input name=loginname></body></html>")
            .On("POST login.php", (_, _) =>
            {
                var response = FakeKol.Redirect("main.php");
                response.Headers.Add("Set-Cookie", "PHPSESSID=fresh; path=/");
                return response;
            })
            .On("GET main.php", Observe)
            .On("GET charpane.php", Observe);
        HttpResponseMessage Observe(HttpRequestMessage request, string _)
        {
            sent.Add((Assert.Single(request.Headers.GetValues("Cookie")), request.Headers.UserAgent.ToString()));
            return FakeKol.Html("<html><body>Offline relay</body></html>");
        }
        using var transport = new HeldActionLane(kol, "/login.php");
        await using var client = KolibriClient.Create(new KolibriOptions
        {
            HttpHandler = transport,
            StateDirectory = _state.FullName,
            UserAgent = "KoLibriTest/5.0",
            DisableLimiterForTests = true
        });
        await using var session = await client.OpenAsync("main");
        using var browser = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var reconnect = session.ReconnectAsync();
        try
        {
            await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await using var relay = await session.StartRelayAsync();
            await browser.GetStringAsync(relay.EntryUri("/charpane.php"));
        }
        finally
        {
            transport.Release.TrySetResult();
            await reconnect;
        }
        await using (var relay = await session.StartRelayAsync())
            await browser.GetStringAsync(relay.EntryUri());

        var fresh = Assert.Single(await store.LoadAsync(default));
        Assert.Equal(("PHPSESSID=legacy", "KoLibri/0.1 (Kingdom of Loathing client)"), sent[0]);
        // Login itself also fetches main.php after setting the new cookie.
        Assert.All(sent.Skip(1), record => Assert.Equal(("PHPSESSID=fresh", "KoLibriTest/5.0"), record));
        Assert.Equal(("PHPSESSID=fresh", "KoLibriTest/5.0"), (fresh.CookieHeader, fresh.UserAgent));
        Assert.Equal(sent[0], (legacy.CookieHeader, legacy.UserAgent));
    }

    private static AccountRecord Record(string id, string? label)
        => new(new Account(new AccountId(id), id, null, label, []), null, null, null);

    public void Dispose() => _state.Delete(recursive: true);
}
