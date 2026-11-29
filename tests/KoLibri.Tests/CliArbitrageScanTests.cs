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
    private IActionGuard? _customGuard;

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    public CliArbitrageScanTests()
    {
        _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("mallbot"), "Mallbot", MallbotPlayerId, null, Array.Empty<string>()),
            "PHPSESSID=mallbot-cookie", null, null), default).GetAwaiter().GetResult();

        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(MallbotStatusJson()));
        _kol.On("GET api.php?what=inventory", (_, _) => FakeKol.Html(InventoryJson()));

        KolibriCli.GuardedOptionsOverride = extraGuard => new KolibriOptions
        {
            HttpHandler = _kol,
            AccountStore = _store,
            StateDirectory = _state,
            ActionGuard = Combine(_customGuard, extraGuard),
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

    private static IActionGuard? Combine(IActionGuard? first, IActionGuard? second) => (first, second) switch
    {
        (null, null) => null,
        (not null, null) => first,
        (null, not null) => second,
        _ => new CompositeGuard(first, second)
    };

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
    public async Task Existing_action_guard_is_chained_with_audit_and_denial_returns_exit_3()
    {
        var guard = new RecordingGuard { Decide = _ => GuardDecision.Deny("blocked by test guard") };
        _customGuard = guard;
        _kol.On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 200_000, 3)))
            .On("POST mall.php", MallPage((10881, "11-leaf clover", [MallRow(10881, SellerA, "Crazy Gordon", 40_000, 2)])))
            .On("GET item/10881", RecentPricegunHtml("11-leaf clover", 10, 100_000));

        var token = await MintTokenAsync();
        var (code, json, _, _) = await Cli(
            "--experimental", "arbitrage", "scan", "--role", "mallbot", "--auto-buy", "--execute", "--approval-token", token);

        Assert.Equal(3, code);
        Assert.Equal(0, json.GetProperty("unitsBought").GetInt32());
        Assert.Equal(0, MallBuyPostCount());
        Assert.Single(guard.Checked);
        Assert.Equal(GuardedActionKind.MallBuy, guard.Checked[0].Kind);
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
}
