using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Web;
using KoLibri.Extras;
using KoLibri.Safety;
using Xunit;

namespace KoLibri.Tests;

/// <summary>End-to-end offline CLI tests for <c>kolibri --experimental arbitrage scan</c> against <see cref="FakeKol"/>.</summary>
[Collection("Cli")]
public sealed class CliArbitrageScanTests : IDisposable
{
    private const int MainPlayerId = 1001;
    private const int MallbotPlayerId = 3856805;
    private const int SellerA = 56226;
    private const int SellerB = 77777;

    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-arbscan-").FullName;
    private readonly FakeKol _kol = new() { Meat = 10_000_000 };
    private readonly MemoryAccountStore _store = MemoryAccountStore.WithMain();
    private readonly Dictionary<int, int> _inventory = new();
    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
    private Action? _onInventoryRead;

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    public CliArbitrageScanTests()
    {
        File.WriteAllText(Path.Combine(_state, "agent-mode.json"), """{"allowUnattended":true}""");
        _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("mallbot"), "Mallbot", MallbotPlayerId, null, Array.Empty<string>()),
            "PHPSESSID=mallbot-cookie", null, null), default).GetAwaiter().GetResult();

        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(MallbotStatusJson()));
        _kol.On("GET api.php?what=inventory", (_, _) =>
        {
            _onInventoryRead?.Invoke();
            return FakeKol.Html(InventoryJson());
        });

        KolibriCli.GuardedOptionsOverride = extraGuard => new KolibriOptions
        {
            HttpHandler = _kol,
            AccountStore = _store,
            StateDirectory = _state,
            ActionGuard = extraGuard,
            DisableLimiterForTests = true
        };
        KolibriCli.ClockOverride = _clock;
        AgentGuard.TokenRootOverride = Path.Combine(_state, "token");
    }

    public void Dispose()
    {
        KolibriCli.OptionsOverride = null;
        KolibriCli.GuardedOptionsOverride = null;
        KolibriCli.ClockOverride = null;
        AgentGuard.TokenRootOverride = null;
    }

    private string MallbotStatusJson() =>
        $$"""{"name":"Mallbot","playerid":"{{MallbotPlayerId}}","level":15,"meat":{{_kol.Meat}},"adventures":40,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"full":0,"fullnessmax":15,"drunk":0,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":{} }""";

    private string InventoryJson()
    {
        var entries = _inventory.Select(kv => $"\"{kv.Key}\":{kv.Value}");
        return "{" + string.Join(",", entries) + "}";
    }

    private async Task<(int Code, JsonElement Json, string RawOut, string Error)> Cli(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var (oldOut, oldErr) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try { code = await KolibriCli.RunAsync(args, _ => null); }
        finally { Console.SetOut(oldOut); Console.SetError(oldErr); }
        var text = output.ToString().Trim();
        var json = text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default;
        return (code, json, text, error.ToString());
    }

    private async Task<string> MintTokenAsync()
    {
        var (code, json, _, _) = await Cli("token", "mint");
        Assert.Equal(0, code);
        return json.GetProperty("token").GetString()!;
    }

    private static string ShopHtml(params (int ItemId, string Name, long Price, int Qty)[] items)
    {
        var rows = items.Select(i => $"""
            <tr class="deets"><td><input type="text" name="price[{i.ItemId}]" value="{i.Price}"></td>
            <td><b>{i.Name}</b></td><td>{i.Qty}</td>
            <td><span class="tohide">{i.Price.ToString("N0", CultureInfo.InvariantCulture)}</span><input type="text" class="hideit price" value="{i.Price}"></td>
            <td><input name="limit[{i.ItemId}]" value="0"></td></tr>
            """);
        return $"<table>{string.Join("\n", rows)}</table>";
    }

    private static string MallRow(int itemId, int storeId, string storeName, long price, int stock, int? dailyLimit = null)
    {
        var limitCell = dailyLimit is > 0 ? $"{dailyLimit}&nbsp;/&nbsp;day" : "&nbsp;";
        return $"""
            <tr class="graybelow" id="stock_{storeId}_{itemId}">
              <td style="border:none"></td>
              <td class="small store"><a href="mallstore.php?whichstore={storeId}"><b>{storeName}</b></a></td>
              <td class="small stock">{stock.ToString("N0", CultureInfo.InvariantCulture)}</td>
              <td class="small">{limitCell}</td>
              <td class="small price"><a href="mallstore.php?whichstore={storeId}">{price.ToString("N0", CultureInfo.InvariantCulture)}&nbsp;Meat</a></td>
            </tr>
            """;
    }

    private static string MallPage(params (int ItemId, string Name, string[] Rows)[] groups)
    {
        var tables = groups.Select(g => $"""
            <br /><a name="results_{g.ItemId}"></a>
            <table class="itemtable" summary="Stores selling {g.Name}">
            <tr class="blackabove" id="item_{g.ItemId}">
              <td><img src='x.gif' alt="{g.Name}" title="{g.Name}"></td>
              <td><b><a href="/mall.php?pudnuggler=%22{Uri.EscapeDataString(g.Name)}%22">{g.Name}</a></b></td>
            </tr>
            {string.Join("\n", g.Rows)}
            </table>
            """);
        return $"""
            <center><b>Search Results:</b> <b>(Items 1-{groups.Length} of {groups.Length})</b></center>
            <div id='searchresults'><a name="searchresults"></a>
            {string.Join("\n", tables)}
            </div>
            """;
    }

    private string PricegunHtml(string itemName, params (int DaysAgo, long Price, int Qty)[] sales)
    {
        var rows = sales.Select(s =>
            $"<li><span>{_clock.UtcNow.AddDays(-s.DaysAgo):yyyy-MM-ddTHH:mm:ssZ}</span> {s.Qty} @ {s.Price.ToString("N0", CultureInfo.InvariantCulture)}</li>");
        return $"<html><head><title>{itemName} - Pricegun</title></head><body><ul>{string.Join("\n", rows)}</ul></body></html>";
    }

    private string RecentPricegunHtml(string itemName, int count, long price)
        => PricegunHtml(itemName, Enumerable.Range(1, count).Select(i => (i % 25 + 1, price, 1)).ToArray());

    private void WireSuccessfulMallBuy()
    {
        _kol.On("POST mallstore.php", (_, form) =>
        {
            var parsed = HttpUtility.ParseQueryString(form);
            var whichItem = parsed["whichitem"] ?? "";
            var parts = whichItem.Split('.');
            var itemId = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var unitPrice = long.Parse(parts[1], CultureInfo.InvariantCulture);
            var qty = int.Parse(parsed["quantity"] ?? "1", CultureInfo.InvariantCulture);
            var total = checked(unitPrice * qty);
            _kol.Meat -= total;
            _inventory[itemId] = _inventory.GetValueOrDefault(itemId) + qty;
            return FakeKol.Html(
                $"You acquire an item: <b>item {itemId}</b> ({qty}). You spent {total.ToString("N0", CultureInfo.InvariantCulture)} Meat.");
        });
    }

    private int MallBuyPostCount() => _kol.Count("POST", "mallstore.php");

    [Fact]
    public async Task Safety_gates_and_strict_option_validation_reject_before_any_http_request()
    {
        // Hidden without --experimental (exit 3)
        var (hiddenCode, _, _, hiddenErr) = await Cli("arbitrage", "scan");
        Assert.Equal(3, hiddenCode);
        Assert.Contains("experimental", hiddenErr);

        // --execute without --auto-buy (exit 2)
        var (execNoAuto, _, _, execNoAutoErr) = await Cli("--experimental", "arbitrage", "scan", "--execute");
        Assert.Equal(2, execNoAuto);
        Assert.Contains("--execute requires --auto-buy", execNoAutoErr);

        // --auto-buy --execute without valid token (exit 2)
        var (noToken, _, _, noTokenErr) = await Cli("--experimental", "arbitrage", "scan", "--auto-buy", "--execute", "--approval-token", "wrong-token");
        Assert.Equal(2, noToken);
        Assert.Contains("approval token", noTokenErr);

        // Unknown flag & out-of-range numbers (exit 2)
        var (badFlag, _, _, _) = await Cli("--experimental", "arbitrage", "scan", "--bogus");
        Assert.Equal(2, badFlag);
        var (badRatio, _, _, _) = await Cli("--experimental", "arbitrage", "scan", "--max-ratio", "0");
        Assert.Equal(2, badRatio);
        var (badReserve, _, _, _) = await Cli("--experimental", "arbitrage", "scan", "--reserve-percent", "100");
        Assert.Equal(2, badReserve);
        var (badSales, _, _, _) = await Cli("--experimental", "arbitrage", "scan", "--min-sales", "0");
        Assert.Equal(2, badSales);

        // Missing explicit --watchlist (exit 2)
        var (missingWl, _, _, missingWlErr) = await Cli("--experimental", "arbitrage", "scan", "--watchlist", Path.Combine(_state, "nope.txt"));
        Assert.Equal(2, missingWl);
        Assert.Contains("Watchlist file not found", missingWlErr);

        // Invalid line in watchlist (exit 2)
        var badWlPath = Path.Combine(_state, "bad-wl.txt");
        File.WriteAllText(badWlPath, "# ok\n10881\noops\n");
        var (badWl, _, _, _) = await Cli("--experimental", "arbitrage", "scan", "--watchlist", badWlPath);
        Assert.Equal(2, badWl);

        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Clear_mispricing_supports_scan_preview_and_execute_with_ledger_and_audit_chain()
    {
        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 3)))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 2)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000));
        WireSuccessfulMallBuy();

        // Mode 1: scan only (read-only, no POST, no day-meat/audit files created)
        var (scanCode, scanJson, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot");
        Assert.Equal(0, scanCode);
        Assert.True(scanJson.GetProperty("readOnly").GetBoolean());
        Assert.False(scanJson.GetProperty("autoBuy").GetBoolean());
        Assert.False(scanJson.GetProperty("executed").GetBoolean());
        Assert.Equal(1, scanJson.GetProperty("hits").GetArrayLength());
        Assert.Equal(0, MallBuyPostCount());
        Assert.False(File.Exists(Path.Combine(_state, ArbitrageDayMeatStore.DefaultFileName)));
        Assert.False(File.Exists(Path.Combine(_state, "audit.jsonl")));

        // Mode 2: --auto-buy without --execute -> preview only, no POST
        var (prevCode, prevJson, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy");
        Assert.Equal(0, prevCode);
        Assert.True(prevJson.GetProperty("readOnly").GetBoolean());
        Assert.True(prevJson.GetProperty("autoBuy").GetBoolean());
        Assert.False(prevJson.GetProperty("executed").GetBoolean());
        var previewItem = prevJson.GetProperty("previews")[0];
        Assert.Equal(2, previewItem.GetProperty("previewedUnits").GetInt32());
        Assert.Equal(80_000, previewItem.GetProperty("previewedCost").GetInt64());
        Assert.Equal(0, MallBuyPostCount());
        Assert.False(File.Exists(Path.Combine(_state, ArbitrageDayMeatStore.DefaultFileName)));
        Assert.False(File.Exists(Path.Combine(_state, "audit.jsonl")));

        // Mode 3: --auto-buy --execute --approval-token -> buys, logs PURCHASE line to stderr, updates ledger + audit.jsonl
        var token = await MintTokenAsync();
        var (execCode, execJson, rawOut, execErr) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(0, execCode);
        Assert.True(execJson.GetProperty("executed").GetBoolean());
        Assert.Equal(2, execJson.GetProperty("unitsBought").GetInt32());
        Assert.Equal(80_000, execJson.GetProperty("meatSpent").GetInt64());
        Assert.False(execJson.GetProperty("unclear").GetBoolean());
        Assert.Equal(1, MallBuyPostCount());

        // Stdout must remain pure valid JSON; stderr carries one compact PURCHASE line per purchase
        using (var parsedOut = JsonDocument.Parse(rawOut))
            Assert.Equal("arbitrage scan", parsedOut.RootElement.GetProperty("command").GetString());
        Assert.Contains("PURCHASE item=10881 (11-leaf clover) qty=2 unit=40000 total=80000 store=56226", execErr);

        // Ledger recorded the spend
        var ledger = new ArbitrageSpendLedger(Path.Combine(_state, "arbitrage-ledger.json"), _clock);
        Assert.Equal(80_000, ledger.CountedToday("Mallbot"));

        // Audit journal exists, verifies cleanly, and contains MallBuy entries
        var auditPath = execJson.GetProperty("auditPath").GetString()!;
        Assert.True(File.Exists(auditPath));
        using var journal = new AuditJournal(auditPath);
        Assert.Null(journal.Verify());
        var entries = journal.Read();
        Assert.Contains(entries, e => e.Kind == "MallBuy:requested");
        Assert.Contains(entries, e => e.Kind == "MallBuy:completed");
    }

    [Fact]
    public async Task Existing_action_guard_is_chained_via_OptionsOverride_and_WithExtraGuard()
    {
        // Use the production KolibriCli.OptionsOverride -> KolibriCli.WithExtraGuard path (no test-side Combine).
        var guard = new RecordingGuard { Decide = _ => GuardDecision.Deny("blocked by test guard") };
        KolibriCli.GuardedOptionsOverride = null;
        KolibriCli.OptionsOverride = () => new KolibriOptions
        {
            HttpHandler = _kol,
            AccountStore = _store,
            StateDirectory = _state,
            ActionGuard = guard,
            Limiter = new LimiterOptions
            {
                ReadInterval = TimeSpan.FromMilliseconds(200),
                ReadConcurrency = 4,
                ActionInterval = TimeSpan.FromSeconds(1),
                MaxPerSecond = 5
            }
        };

        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 3)))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 2)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000));
        WireSuccessfulMallBuy();

        var token = await MintTokenAsync();
        var (code, json, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(3, code);
        Assert.Equal(0, json.GetProperty("unitsBought").GetInt32());
        Assert.Equal(0, MallBuyPostCount());
        Assert.Single(guard.Checked);
        Assert.Equal(GuardedActionKind.MallBuy, guard.Checked[0].Kind);

        // Now allow in the existing guard and confirm both the existing guard AND AuditJournal run via WithExtraGuard.
        guard.Decide = _ => GuardDecision.Allow;
        var (allowCode, allowJson, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(0, allowCode);
        Assert.Equal(2, allowJson.GetProperty("unitsBought").GetInt32());
        Assert.Equal(1, MallBuyPostCount());
        Assert.Equal(2, guard.Checked.Count);
        using var journal = new AuditJournal(allowJson.GetProperty("auditPath").GetString()!);
        Assert.Null(journal.Verify());
        var auditEntries = journal.Read();
        Assert.Contains(auditEntries, e => e.Kind == "MallBuy:requested");
        Assert.Contains(auditEntries, e => e.Kind == "MallBuy:completed");
    }

    [Fact]
    public async Task Requote_price_rise_and_missing_offer_send_no_post_and_book_zero_meat()
    {
        var token = await MintTokenAsync();
        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000))
            // 1st mall read (scan): cheap 40,000; 2nd mall read (re-quote): jumped to 95,000
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 2)])))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 95_000, 2)])));

        var (code, json, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Equal(0, json.GetProperty("unitsBought").GetInt32());
        Assert.Equal(0, json.GetProperty("meatSpent").GetInt64());
        Assert.Equal(0, MallBuyPostCount());
        var step = json.GetProperty("executions")[0].GetProperty("steps")[0];
        Assert.Equal("NotSent", step.GetProperty("status").GetString());
        Assert.Contains("PriceChanged", step.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));

        var ledger = new ArbitrageSpendLedger(Path.Combine(_state, "arbitrage-ledger.json"), _clock);
        Assert.Equal(0, ledger.CountedToday("Mallbot"));

        // Now test offer disappearing on re-quote
        _kol.On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 2)])))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerB, "Other Store", 99_000, 2)])));

        var (code2, json2, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);
        Assert.Equal(0, code2);
        Assert.Equal(0, MallBuyPostCount());
        var step2 = json2.GetProperty("executions")[0].GetProperty("steps")[0];
        Assert.Equal("NotSent", step2.GetProperty("status").GetString());
        Assert.Contains("OfferMissing", step2.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public async Task Day_budget_persists_across_runs_on_same_kol_day_and_resets_after_0330_utc_rollover()
    {
        var token = await MintTokenAsync();
        // Start right before rollover (03:20 UTC -> KoL day 2026-11-28)
        _clock.UtcNow = new DateTimeOffset(2026, 11, 29, 3, 20, 0, TimeSpan.Zero);
        _kol.Meat = 1_000_000; // item budget 10% = 100k, day budget 15% = 150k, reserve 50% = 500k

        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 10)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000));
        WireSuccessfulMallBuy();

        // Run 1: item budget 100k -> buys 2 units (80,000 Meat), leaving 70,000 of 150,000 day budget.
        var (c1, j1, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot",
            "--item-budget-percent", "10", "--day-budget-percent", "15", "--auto-buy", "--execute", "--approval-token", token);
        Assert.Equal(0, c1);
        Assert.Equal(2, j1.GetProperty("unitsBought").GetInt32());
        Assert.Equal(80_000, j1.GetProperty("meatSpent").GetInt64());

        // Run 2 (same KoL day, 03:25 UTC): remaining day budget is 70,000 -> buys only 1 unit (40,000 Meat).
        _clock.UtcNow = new DateTimeOffset(2026, 11, 29, 3, 25, 0, TimeSpan.Zero);
        var (c2, j2, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot",
            "--item-budget-percent", "10", "--day-budget-percent", "15", "--auto-buy", "--execute", "--approval-token", token);
        Assert.Equal(0, c2);
        Assert.Equal(1_000_000, j2.GetProperty("dayStartMeat").GetInt64());
        Assert.Equal(1, j2.GetProperty("unitsBought").GetInt32());
        Assert.Equal(40_000, j2.GetProperty("meatSpent").GetInt64());

        // Run 3 (same KoL day, 03:29 UTC): remaining day budget is 30,000 (< 40,000 unit price) -> buys 0!
        _clock.UtcNow = new DateTimeOffset(2026, 11, 29, 3, 29, 0, TimeSpan.Zero);
        var (c3, j3, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot",
            "--item-budget-percent", "10", "--day-budget-percent", "15", "--auto-buy", "--execute", "--approval-token", token);
        Assert.Equal(0, c3);
        Assert.Equal(0, j3.GetProperty("unitsBought").GetInt32());

        // Run 4 (after 03:30 UTC rollover -> new KoL day 2026-11-29): day budget resets!
        _clock.UtcNow = new DateTimeOffset(2026, 11, 29, 3, 35, 0, TimeSpan.Zero);
        var (c4, j4, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot",
            "--item-budget-percent", "10", "--day-budget-percent", "15", "--auto-buy", "--execute", "--approval-token", token);
        Assert.Equal(0, c4);
        Assert.Equal(880_000, j4.GetProperty("dayStartMeat").GetInt64());
        Assert.Equal(2, j4.GetProperty("unitsBought").GetInt32()); // 80,000 <= 88,000 (10% of 880k)
    }

    [Fact]
    public async Task Watchlist_deduplicates_with_own_shop_and_cumulative_preview_tracks_reserve()
    {
        // Own shop has item 10881; default scan-watchlist.txt has comments, blanks, duplicate 10881, and new item 6016.
        File.WriteAllText(Path.Combine(_state, ArbitrageWatchlist.DefaultFileName),
            "# watchlist\n\n10881 # already in shop\n6016\n6016\n");

        _kol.Meat = 1_000_000;
        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("POST mall.php", MallPage(
                (10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 1)]),
                (6016, "jar of psychoses (Jick)", [MallRow(6016, SellerB, "Other Shop", 40_000, 1)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 120_000))
            .On("GET item/6016", RecentPricegunHtml("jar of psychoses (Jick)", 10, 100_000));

        // Reserve 95% (950,000) -> only 50,000 spendable total across both items.
        // Item 10881 (ratio 0.333) takes 40,000; Item 6016 (ratio 0.40) cannot fit inside the remaining 10,000.
        var (code, json, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot",
            "--reserve-percent", "95", "--item-budget-percent", "10", "--day-budget-percent", "20", "--auto-buy");

        Assert.Equal(0, code);
        Assert.Equal(2, json.GetProperty("universeCount").GetInt32());
        Assert.Single(json.GetProperty("hits").EnumerateArray());
        Assert.Equal(10881, json.GetProperty("hits")[0].GetProperty("itemId").GetInt32());
        var skipped6016 = json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("itemId").GetInt32() == 6016);
        Assert.Equal("ReserveReached", skipped6016.GetProperty("skipReason").GetString());
        Assert.Equal(0, MallBuyPostCount());
    }

    [Fact]
    public async Task Own_stores_are_never_bought_and_lure_offer_is_skipped_by_min_profit()
    {
        var wl = Path.Combine(_state, "wl.txt");
        File.WriteAllText(wl, "6016\n");

        var lureSales = Enumerable.Range(1, 15).Select(i => (i % 20 + 1, 100L, 1))
            .Concat(Enumerable.Range(1, 10).Select(i => (i % 20 + 1, 15_000L, 1))).ToArray();

        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("POST mall.php", MallPage(
                (10881, "11-leaf clover", [
                    MallRow(10881, MallbotPlayerId, "Mallbot", 10_000, 5),
                    MallRow(10881, MainPlayerId, "Tester", 10_000, 5),
                    MallRow(10881, SellerA, "Crazy Gordon", 90_000, 5)
                ]),
                (6016, "jar of psychoses (Jick)", [
                    MallRow(6016, SellerA, "Crazy Gordon", 100, 13, dailyLimit: 1),
                    MallRow(6016, SellerB, "Other Shop", 15_000, 10)
                ])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000))
            .On("GET item/6016", PricegunHtml("jar of psychoses (Jick)", lureSales));

        var token = await MintTokenAsync();
        var (code, json, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot",
            "--watchlist", wl, "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Empty(json.GetProperty("hits").EnumerateArray());
        Assert.Equal(0, json.GetProperty("unitsBought").GetInt32());
        Assert.Equal(0, MallBuyPostCount());

        var item10881 = json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("itemId").GetInt32() == 10881);
        Assert.Equal(90_000, item10881.GetProperty("floor").GetInt64());
        Assert.Equal("AboveMaxRatio", item10881.GetProperty("skipReason").GetString());

        var item6016 = json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("itemId").GetInt32() == 6016);
        Assert.Equal(10, item6016.GetProperty("sales30d").GetInt32());
        Assert.Equal(15_000, item6016.GetProperty("reference30d").GetInt64());
        Assert.Equal(1, item6016.GetProperty("plannedUnits").GetInt32());
        Assert.Equal("BelowMinProfit", item6016.GetProperty("skipReason").GetString());
    }

    [Fact]
    public async Task Unclear_purchase_stops_remaining_items_immediately_and_exits_4()
    {
        var token = await MintTokenAsync();
        _kol.On("GET backoffice.php", ShopHtml(
                (10881, "11-leaf clover", 200_000, 1),
                (6016, "jar of psychoses (Jick)", 200_000, 1)))
            .On("POST mall.php", MallPage(
                (10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 30_000, 1)]),
                (6016, "jar of psychoses (Jick)", [MallRow(6016, SellerB, "Other Shop", 40_000, 1)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000))
            .On("GET item/6016", RecentPricegunHtml("jar of psychoses (Jick)", 10, 100_000))
            // Simulate an ambiguous 500 response on the first purchase POST: outcome is Unclear!
            .On("POST mallstore.php", (_, _) => FakeKol.Html("<html>500 Internal Server Error</html>", HttpStatusCode.InternalServerError));

        var (code, json, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot",
            "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(4, code);
        Assert.True(json.GetProperty("unclear").GetBoolean());
        // Only the first hit (item 10881, lower ratio 0.30) was attempted; item 6016 was NOT tried at all!
        Assert.Equal(1, MallBuyPostCount());
        Assert.Single(json.GetProperty("executions").EnumerateArray());
        Assert.Equal(10881, json.GetProperty("executions")[0].GetProperty("itemId").GetInt32());
    }

    [Fact]
    public async Task Auto_buy_preview_carries_cumulative_planned_spend_across_multiple_hits()
    {
        // Start with 1,000,000 Meat: reserve 90% = 900,000 -> 100,000 spendable; both items (40k + 40k = 80k) fit in scan.
        // Then before preview checks run, live Meat drops by 30,000 to 970,000 (70,000 above reserve):
        // Item #1 (40,000) previews OK, leaving only 30,000 above reserve -> Item #2 (40,000) must report MeatReserve!
        _kol.Meat = 1_000_000;
        var statusCalls = 0;
        _kol.On("GET api.php?what=status", (_, _) =>
        {
            statusCalls++;
            if (statusCalls >= 2) _kol.Meat = 970_000; // drop after initial startMeat read
            return FakeKol.Html(MallbotStatusJson());
        });
        _kol.On("GET backoffice.php", ShopHtml(
                (10881, "11-leaf clover", 200_000, 1),
                (6016, "jar of psychoses (Jick)", 200_000, 1)))
            .On("POST mall.php", MallPage(
                (10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 1)]),
                (6016, "jar of psychoses (Jick)", [MallRow(6016, SellerB, "Other Shop", 40_000, 1)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 120_000))
            .On("GET item/6016", RecentPricegunHtml("jar of psychoses (Jick)", 10, 100_000));

        var (code, json, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot",
            "--reserve-percent", "90", "--item-budget-percent", "10", "--day-budget-percent", "20", "--auto-buy");

        Assert.Equal(0, code);
        Assert.Equal(2, json.GetProperty("hits").GetArrayLength());
        var previews = json.GetProperty("previews");
        Assert.Equal(2, previews.GetArrayLength());
        Assert.Equal("Previewed", previews[0].GetProperty("steps")[0].GetProperty("status").GetString());
        Assert.Equal("NotSent", previews[1].GetProperty("steps")[0].GetProperty("status").GetString());
        Assert.Contains("MeatReserve", previews[1].GetProperty("steps")[0].GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(0, MallBuyPostCount());
    }

    [Fact]
    public async Task Corrupt_day_meat_file_blocks_live_execution_fail_closed()
    {
        var dayMeatPath = Path.Combine(_state, ArbitrageDayMeatStore.DefaultFileName);
        File.WriteAllText(dayMeatPath, "{corrupt json");

        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 2)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000));
        WireSuccessfulMallBuy();

        var token = await MintTokenAsync();
        var (code, _, _, err) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(1, code);
        Assert.Contains("Day-meat store", err);
        Assert.Equal(0, MallBuyPostCount());
        Assert.Equal("{corrupt json", File.ReadAllText(dayMeatPath));
    }

    [Fact]
    public async Task Kol_day_rollover_between_items_stops_remaining_purchases_with_KolDayChanged()
    {
        _clock.UtcNow = new DateTimeOffset(2026, 11, 29, 3, 29, 30, TimeSpan.Zero); // KoL day 2026-11-28
        _kol.On("GET backoffice.php", ShopHtml(
                (10881, "11-leaf clover", 200_000, 1),
                (6016, "jar of psychoses (Jick)", 200_000, 1)))
            .On("POST mall.php", MallPage(
                (10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 30_000, 1)]),
                (6016, "jar of psychoses (Jick)", [MallRow(6016, SellerB, "Other Shop", 40_000, 1)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000))
            .On("GET item/6016", RecentPricegunHtml("jar of psychoses (Jick)", 10, 100_000));

        _kol.On("POST mallstore.php", (_, form) =>
        {
            var parsed = HttpUtility.ParseQueryString(form);
            var parts = (parsed["whichitem"] ?? "").Split('.');
            var itemId = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var unitPrice = long.Parse(parts[1], CultureInfo.InvariantCulture);
            var qty = int.Parse(parsed["quantity"] ?? "1", CultureInfo.InvariantCulture);
            var total = checked(unitPrice * qty);
            _kol.Meat -= total;
            _inventory[itemId] = _inventory.GetValueOrDefault(itemId) + qty;
            // Roll over past 03:30 UTC right as Item #1 finishes!
            _clock.UtcNow = new DateTimeOffset(2026, 11, 29, 3, 30, 5, TimeSpan.Zero);
            return FakeKol.Html(
                $"You acquire an item: <b>item {itemId}</b> ({qty}). You spent {total.ToString("N0", CultureInfo.InvariantCulture)} Meat.");
        });

        var token = await MintTokenAsync();
        var (code, json, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Equal(1, MallBuyPostCount());
        Assert.Equal(1, json.GetProperty("unitsBought").GetInt32());
        var executions = json.GetProperty("executions");
        Assert.Equal(2, executions.GetArrayLength());
        Assert.Equal(10881, executions[0].GetProperty("itemId").GetInt32());
        Assert.Equal("Purchased", executions[0].GetProperty("steps")[0].GetProperty("status").GetString());
        Assert.Equal(6016, executions[1].GetProperty("itemId").GetInt32());
        var secondStep = executions[1].GetProperty("steps")[0];
        Assert.Equal("NotSent", secondStep.GetProperty("status").GetString());
        Assert.Contains("KolDayChanged", secondStep.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public async Task Kol_day_rollover_inside_send_gate_blocks_post_and_releases_reservation()
    {
        _clock.UtcNow = new DateTimeOffset(2026, 11, 29, 3, 29, 30, TimeSpan.Zero); // KoL day 2026-11-28
        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 30_000, 1)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000));
        // Inventory read happens inside BuyCoreAsync right after CheckAsync + TryReserve, right before beforeEachSend!
        _onInventoryRead = () => _clock.UtcNow = new DateTimeOffset(2026, 11, 29, 3, 30, 5, TimeSpan.Zero);
        WireSuccessfulMallBuy();

        var token = await MintTokenAsync();
        var (code, json, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Equal(0, MallBuyPostCount());
        Assert.Equal(0, json.GetProperty("unitsBought").GetInt32());
        Assert.Equal(0, json.GetProperty("meatSpent").GetInt64());
        var step = json.GetProperty("executions")[0].GetProperty("steps")[0];
        Assert.Equal("NotSent", step.GetProperty("status").GetString());
        Assert.Contains("KolDayChanged", step.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));

        var ledger = new ArbitrageSpendLedger(Path.Combine(_state, "arbitrage-ledger.json"), _clock);
        Assert.Equal(0, ledger.CountedToday("Mallbot"));
    }

    [Fact]
    public async Task Overlapping_execute_run_returns_exit_3_with_zero_posts_and_readonly_never_locks()
    {
        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 2)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000));
        WireSuccessfulMallBuy();

        var lockPath = Path.Combine(_state, "arbitrage-scan-mallbot.lock");

        // Read-only scan and --auto-buy preview never create the lock file.
        var (roCode, _, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot");
        Assert.Equal(0, roCode);
        Assert.False(File.Exists(lockPath));

        var (prevCode, _, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy");
        Assert.Equal(0, prevCode);
        Assert.False(File.Exists(lockPath));

        var token = await MintTokenAsync();
        var requestsBefore = _kol.Requests.Count;

        // Simulate an overlapping cron run holding the per-account execute lock.
        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var (lockedCode, lockedJson, _, _) = await Cli(
                "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

            Assert.Equal(3, lockedCode);
            Assert.True(lockedJson.GetProperty("locked").GetBoolean());
            Assert.False(lockedJson.GetProperty("executed").GetBoolean());
            Assert.Equal("ScanLockHeld", lockedJson.GetProperty("reason").GetString());
            Assert.Equal(0, lockedJson.GetProperty("unitsBought").GetInt32());
            Assert.Equal(0, MallBuyPostCount());
            Assert.Equal(requestsBefore, _kol.Requests.Count);
        }
    }

    [Fact]
    public async Task Live_status_player_id_excludes_own_shop_even_when_stored_account_lacks_player_id()
    {
        // Save mallbot account with PlayerId = null, while status.playerid returns MallbotPlayerId (3856805).
        await _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("mallbot"), "Mallbot", PlayerId: null, null, Array.Empty<string>()),
            "PHPSESSID=mallbot-cookie", null, null), default);

        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [
                // Store name does NOT match player name, so ONLY live status.PlayerId can exclude it!
                MallRow(10881, MallbotPlayerId, "Completely Different Shop Name", 10_000, 5),
                MallRow(10881, SellerA, "Crazy Gordon", 90_000, 5)
            ])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000));
        WireSuccessfulMallBuy();

        var token = await MintTokenAsync();
        var (code, json, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Empty(json.GetProperty("hits").EnumerateArray());
        Assert.Equal(0, MallBuyPostCount());
        var item = Assert.Single(json.GetProperty("items").EnumerateArray());
        Assert.Equal(90_000, item.GetProperty("floor").GetInt64());
        Assert.Equal("AboveMaxRatio", item.GetProperty("skipReason").GetString());
    }

    [Fact]
    public async Task Invalid_approval_token_does_not_create_missing_token_directory()
    {
        var missingTokenDir = Path.Combine(_state, "never-created-token-dir");
        AgentGuard.TokenRootOverride = missingTokenDir;
        Assert.False(Directory.Exists(missingTokenDir));

        var (code, _, _, err) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", "bogus-token");

        Assert.Equal(2, code);
        Assert.Contains("approval token", err);
        Assert.Empty(_kol.Requests);
        Assert.False(Directory.Exists(missingTokenDir));
    }

    [Fact]
    public void AgentGuard_prompt_redacts_approval_token_arguments()
    {
        string? capturedSeparate = null;
        var error1 = new StringWriter();
        var result1 = AgentGuard.Check(
            ["--experimental", "arbitrage", "scan", "--auto-buy", "--execute", "--approval-token", "super-secret-value-123"],
            name => name == "CLAUDECODE" ? "1" : null,
            stdinRedirected: true, stdoutRedirected: true, unattendedAllowed: false,
            question => { capturedSeparate = question; return false; },
            error1);

        Assert.Equal(3, result1);
        Assert.NotNull(capturedSeparate);
        Assert.Contains("--approval-token [redacted]", capturedSeparate);
        Assert.DoesNotContain("super-secret", capturedSeparate);
        Assert.DoesNotContain("123", capturedSeparate);

        string? capturedInline = null;
        var error2 = new StringWriter();
        var result2 = AgentGuard.Check(
            ["arbitrage", "buy", "--execute", "--approval-token=inline-secret-987"],
            name => name == "CLAUDECODE" ? "1" : null,
            stdinRedirected: true, stdoutRedirected: true, unattendedAllowed: false,
            question => { capturedInline = question; return false; },
            error2);

        Assert.Equal(3, result2);
        Assert.NotNull(capturedInline);
        Assert.Contains("--approval-token=[redacted]", capturedInline);
        Assert.DoesNotContain("inline-secret", capturedInline);
        Assert.DoesNotContain("987", capturedInline);
    }

    [Fact]
    public async Task Requote_changed_or_unknown_daily_limit_sends_no_post_and_books_zero_meat()
    {
        var token = await MintTokenAsync();
        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000))
            // 1st mall read (scan): unlimited, 5 in stock -> plans 5 units; 2nd mall read (re-quote): now 1 / day!
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 5)])))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 5, dailyLimit: 1)])));
        WireSuccessfulMallBuy();

        var (code1, json1, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(0, code1);
        Assert.Equal(0, MallBuyPostCount());
        var step1 = json1.GetProperty("executions")[0].GetProperty("steps")[0];
        Assert.Equal("NotSent", step1.GetProperty("status").GetString());
        Assert.Contains("LimitChanged", step1.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));

        // Now test re-quote where the limit cell becomes unreadable (LimitKnown == false).
        const string unknownLimitRow = """
            <tr class="graybelow" id="stock_56226_10881">
              <td style="border:none"></td>
              <td class="small store"><a href="mallstore.php?whichstore=56226"><b>Crazy Gordon</b></a></td>
              <td class="small stock">5</td>
              <td class="small">unknown</td>
              <td class="small price"><a href="mallstore.php?whichstore=56226">40,000&nbsp;Meat</a></td>
            </tr>
            """;
        _kol.On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 5)])))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [unknownLimitRow])));

        var (code2, json2, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(0, code2);
        Assert.Equal(0, MallBuyPostCount());
        var step2 = json2.GetProperty("executions")[0].GetProperty("steps")[0];
        Assert.Equal("NotSent", step2.GetProperty("status").GetString());
        Assert.Contains("LimitUnknown", step2.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));

        var ledger = new ArbitrageSpendLedger(Path.Combine(_state, "arbitrage-ledger.json"), _clock);
        Assert.Equal(0, ledger.CountedToday("Mallbot"));
    }

    [Fact]
    public async Task Zero_budget_and_ultra_high_reserve_respect_executor_bounds_without_throwing()
    {
        var token = await MintTokenAsync();
        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 2)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000));
        WireSuccessfulMallBuy();

        // DayBudgetMeat == 0 -> clean exit 0 with empty previews/executions and no executor constructed.
        _kol.Meat = 0;
        var (zeroPrevCode, zeroPrevJson, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy");
        Assert.Equal(0, zeroPrevCode);
        Assert.Empty(zeroPrevJson.GetProperty("previews").EnumerateArray());

        var (zeroExecCode, zeroExecJson, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);
        Assert.Equal(0, zeroExecCode);
        Assert.Empty(zeroExecJson.GetProperty("executions").EnumerateArray());
        Assert.Equal(0, MallBuyPostCount());

        // Ultra-high balance (4B Meat -> 50% reserve = 2B > ArbitrageLimits.MaxMeatReserve 1B):
        // Live Meat drops to 2,000,010,000 before check, so full 2B reserve must block the 40,000 Meat buy!
        _clock.UtcNow = _clock.UtcNow.AddDays(1); // fresh KoL day so day-meat anchor resets
        _kol.Meat = 4_000_000_000;
        var statusReads = 0;
        _kol.On("GET api.php?what=status", (_, _) =>
        {
            statusReads++;
            if (statusReads >= 2) _kol.Meat = 2_000_010_000; // only 10,000 above the full 2,000,000,000 reserve
            return FakeKol.Html(MallbotStatusJson());
        });

        var (highPrevCode, highPrevJson, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy");
        Assert.Equal(0, highPrevCode);
        Assert.Equal(2_000_000_000, highPrevJson.GetProperty("budgets").GetProperty("reserveMeat").GetInt64());
        var highStep = highPrevJson.GetProperty("previews")[0].GetProperty("steps")[0];
        Assert.Equal("NotSent", highStep.GetProperty("status").GetString());
        Assert.Contains("MeatReserve", highStep.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(0, MallBuyPostCount());
    }

    [Fact]
    public async Task Scan_skips_unknown_item_name_continues_scanning_and_never_buys_skipped_item()
    {
        // 3-item universe: 10881 (known, qualifying hit), 12455 (missing from item data & no shop name -> skipped),
        // 6016 (known, above max ratio -> scanned, not a hit).
        var wl = Path.Combine(_state, "wl-unknown.txt");
        File.WriteAllText(wl, "12455\n");

        _kol.On("GET backoffice.php", ShopHtml(
                (10881, "11-leaf clover", 200_000, 2),
                (6016, "orcish rubber", 200_000, 1)))
            .On("POST mall.php", (_, form) =>
            {
                var parsed = HttpUtility.ParseQueryString(form);
                var query = parsed["pudnuggler"] ?? "";
                if (query.Contains("11-leaf clover", StringComparison.OrdinalIgnoreCase))
                    return FakeKol.Html(MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 2)])));
                if (query.Contains("orcish rubber", StringComparison.OrdinalIgnoreCase))
                    return FakeKol.Html(MallPage((6016, "orcish rubber", [MallRow(6016, SellerB, "Other Shop", 90_000, 2)])));
                throw new InvalidOperationException($"Unexpected mall search term: {query}");
            })
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000))
            .On("GET item/6016", RecentPricegunHtml("orcish rubber", 10, 100_000));
        WireSuccessfulMallBuy();

        // Read-only scan: 2 scanned items, 1 skipped (12455), Exit 0
        var (scanCode, scanJson, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--watchlist", wl);
        Assert.Equal(0, scanCode);
        Assert.Equal(3, scanJson.GetProperty("universeCount").GetInt32());
        Assert.Equal([10881, 6016], scanJson.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("itemId").GetInt32()).ToArray());
        var skippedEntry = Assert.Single(scanJson.GetProperty("skipped").EnumerateArray());
        Assert.Equal(12455, skippedEntry.GetProperty("itemId").GetInt32());
        Assert.Equal("name unknown", skippedEntry.GetProperty("reason").GetString());
        var hit = Assert.Single(scanJson.GetProperty("hits").EnumerateArray());
        Assert.Equal(10881, hit.GetProperty("itemId").GetInt32());

        // --auto-buy preview: lists skipped item and never previews it
        var (prevCode, prevJson, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--watchlist", wl, "--auto-buy");
        Assert.Equal(0, prevCode);
        Assert.Equal(12455, Assert.Single(prevJson.GetProperty("skipped").EnumerateArray()).GetProperty("itemId").GetInt32());
        Assert.Equal([10881], prevJson.GetProperty("previews").EnumerateArray().Select(p => p.GetProperty("itemId").GetInt32()).ToArray());
        Assert.Equal(0, MallBuyPostCount());

        // --auto-buy --execute: buys only the qualifying known item (10881) and never buys skipped item 12455
        var token = await MintTokenAsync();
        var (execCode, execJson, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--watchlist", wl,
            "--auto-buy", "--execute", "--approval-token", token);
        Assert.Equal(0, execCode);
        Assert.Equal(3, execJson.GetProperty("universeCount").GetInt32());
        Assert.Equal(2, execJson.GetProperty("items").GetArrayLength());
        Assert.Equal(12455, Assert.Single(execJson.GetProperty("skipped").EnumerateArray()).GetProperty("itemId").GetInt32());
        Assert.Equal(2, execJson.GetProperty("unitsBought").GetInt32());
        Assert.Equal([10881], execJson.GetProperty("purchases").EnumerateArray().Select(p => p.GetProperty("itemId").GetInt32()).ToArray());
        Assert.Equal(1, MallBuyPostCount());
        Assert.DoesNotContain(_kol.Requests, r => r.Path == "mallstore.php" && r.Form.Contains("12455", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Scan_uses_own_shop_display_name_fallback_for_item_missing_from_item_data()
    {
        // Item 12455 is NOT in KoLmafia item data, but its display name IS present in mallbot's own shop.
        // Scan, preview, and execute must all search using that fallback name and NOT skip item 12455.
        var mallSearchTerms = new List<string>();
        _kol.On("GET backoffice.php", ShopHtml((12455, "brand new gizmo", 200_000, 1)))
            .On("POST mall.php", (_, form) =>
            {
                var parsed = HttpUtility.ParseQueryString(form);
                var query = parsed["pudnuggler"] ?? "";
                mallSearchTerms.Add(query);
                Assert.Equal("\"brand new gizmo\"", query);
                return FakeKol.Html(MallPage((12455, "brand new gizmo", [MallRow(12455, SellerA, "Crazy Gordon", 40_000, 2)])));
            })
            .On("GET item/12455", RecentPricegunHtml("brand new gizmo", 10, 100_000));
        WireSuccessfulMallBuy();

        var (scanCode, scanJson, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot");
        Assert.Equal(0, scanCode);
        Assert.Equal(1, scanJson.GetProperty("universeCount").GetInt32());
        Assert.Empty(scanJson.GetProperty("skipped").EnumerateArray());
        var scannedItem = Assert.Single(scanJson.GetProperty("items").EnumerateArray());
        Assert.Equal(12455, scannedItem.GetProperty("itemId").GetInt32());
        Assert.Equal("brand new gizmo", scannedItem.GetProperty("name").GetString());
        Assert.Single(scanJson.GetProperty("hits").EnumerateArray());
        Assert.NotEmpty(mallSearchTerms);

        // --auto-buy preview and --execute also succeed using the own-shop fallback name on re-quote
        var (prevCode, prevJson, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy");
        Assert.Equal(0, prevCode);
        Assert.Empty(prevJson.GetProperty("skipped").EnumerateArray());
        Assert.Equal(2, Assert.Single(prevJson.GetProperty("previews").EnumerateArray()).GetProperty("previewedUnits").GetInt32());

        var token = await MintTokenAsync();
        var (execCode, execJson, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);
        Assert.Equal(0, execCode);
        Assert.Empty(execJson.GetProperty("skipped").EnumerateArray());
        Assert.Equal(2, execJson.GetProperty("unitsBought").GetInt32());
        Assert.Equal(1, MallBuyPostCount());
    }

    [Fact]
    public async Task Scan_with_only_unknown_items_returns_exit_0_and_never_buys()
    {
        // Own shop row has an empty <b></b> name for unknown item 12455 -> must be skipped, not searched as "12455".
        _kol.On("GET backoffice.php", ShopHtml((12455, "", 200_000, 1)));
        WireSuccessfulMallBuy();

        var (prevCode, prevJson, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy");
        Assert.Equal(0, prevCode);
        Assert.Equal(1, prevJson.GetProperty("universeCount").GetInt32());
        Assert.Empty(prevJson.GetProperty("items").EnumerateArray());
        Assert.Empty(prevJson.GetProperty("hits").EnumerateArray());
        var prevSkip = Assert.Single(prevJson.GetProperty("skipped").EnumerateArray());
        Assert.Equal(12455, prevSkip.GetProperty("itemId").GetInt32());
        Assert.Equal("name unknown", prevSkip.GetProperty("reason").GetString());
        Assert.Equal(0, _kol.Count("POST", "mall.php"));

        var token = await MintTokenAsync();
        var (execCode, execJson, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);
        Assert.Equal(0, execCode);
        Assert.Equal(0, execJson.GetProperty("unitsBought").GetInt32());
        Assert.Equal(12455, Assert.Single(execJson.GetProperty("skipped").EnumerateArray()).GetProperty("itemId").GetInt32());
        Assert.Equal(0, _kol.Count("POST", "mall.php"));
        Assert.Equal(0, MallBuyPostCount());
    }

    [Fact]
    public async Task Single_item_commands_remain_strict_for_unknown_item_id()
    {
        var (planCode, _, _, planErr) = await Cli("--experimental", "arbitrage", "plan", "--role", "mallbot", "--item", "12455");
        Assert.Equal(1, planCode);
        Assert.Contains("Item id 12455 cannot be searched in the mall", planErr);
        Assert.Equal(0, _kol.Count("POST", "mall.php"));

        var (buyCode, _, _, buyErr) = await Cli("--experimental", "arbitrage", "buy", "--role", "mallbot", "--item", "12455");
        Assert.Equal(1, buyCode);
        Assert.Contains("Item id 12455 cannot be searched in the mall", buyErr);
        Assert.Equal(0, _kol.Count("POST", "mall.php"));

        var (mallCode, _, _, mallErr) = await Cli("mall", "--role", "mallbot", "--item", "12455");
        Assert.Equal(1, mallCode);
        Assert.Contains("Item id 12455 cannot be searched in the mall", mallErr);
        Assert.Equal(0, _kol.Count("POST", "mall.php"));
    }

    [Fact]
    public async Task Scan_does_not_swallow_real_mall_parse_errors_or_http_errors()
    {
        // Real mall-page MallSearchParseException (unrecognized markup) must still abort the scan with Exit 1.
        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 1)))
            .On("POST mall.php", "<html><body>Unexpected mall markup</body></html>");

        var (parseCode, _, _, parseErr) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot");
        Assert.Equal(1, parseCode);
        Assert.Contains("not a search result page", parseErr);

        // HTTP 500 error from mall.php must also abort the scan with Exit 1.
        _kol.On("POST mall.php", (_, _) => FakeKol.Html("<html>Server error</html>", HttpStatusCode.InternalServerError));

        var (httpCode, _, _, _) = await Cli("--experimental", "arbitrage", "scan", "--role", "mallbot");
        Assert.Equal(1, httpCode);
    }
}
