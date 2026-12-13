using KoLibri.Extras;
using Xunit;

namespace KoLibri.Tests;

/// <summary>Deterministic offline unit tests for <see cref="ArbitrageScanner"/>, <see cref="ArbitrageWatchlist"/> and <see cref="ArbitrageDayMeatStore"/>.</summary>
public sealed class ArbitrageScannerTests
{
    private const int MallbotId = 3856805;
    private const int MainId = 1001;
    private const int SellerA = 56226;
    private const int SellerB = 77777;

    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlySet<int> OwnIds = new HashSet<int> { MallbotId, MainId };
    private static readonly IReadOnlySet<string> OwnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Mallbot", "MainChar" };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static MallListing Listing(int itemId, int storeId, long price, int qty = 5, int? limit = null,
        string? storeName = null, string? sellerName = null, bool limitKnown = true, bool quantityKnown = true)
        => new(storeId, storeName ?? $"Store {storeId}", new ItemRef(itemId), price, qty, limit)
        {
            SellerName = sellerName,
            LimitKnown = limitKnown,
            QuantityKnown = quantityKnown
        };

    private static MallOffers Offers(int itemId, string name, params MallListing[] listings)
        => new(new ItemRef(itemId), name, listings, Now);

    private static PriceHistory History(int itemId, params (int DaysAgo, long Price, long Volume)[] sales)
        => new(new ItemRef(itemId), null, sales.Sum(s => s.Volume),
            sales.Select(s => new PricePoint(Now.AddDays(-s.DaysAgo), s.Price, s.Volume)).ToArray(), Now);

    private static PriceHistory RecentSales(int itemId, int count, long price, int startDaysAgo = 1)
        => History(itemId, Enumerable.Range(0, count).Select(i => (startDaysAgo + (i % 25), price, 1L)).ToArray());

    [Fact]
    public void Clear_mispricing_qualifies_and_sorts_hits_by_ratio_then_profit()
    {
        var item1 = new ArbitrageScanItemInput(1001, "Alpha",
            Offers(1001, "Alpha", Listing(1001, SellerA, 45_000, qty: 2)),
            RecentSales(1001, 10, 100_000));
        var item2 = new ArbitrageScanItemInput(1002, "Beta",
            Offers(1002, "Beta", Listing(1002, SellerA, 30_000, qty: 2)),
            RecentSales(1002, 10, 100_000));
        var item3 = new ArbitrageScanItemInput(1003, "Gamma",
            Offers(1003, "Gamma", Listing(1003, SellerA, 45_000, qty: 4)),
            RecentSales(1003, 10, 100_000));

        var report = ArbitrageScanner.Evaluate(
            [item1, item2, item3],
            startMeat: 10_000_000, dayStartMeat: 10_000_000, spentToday: 0,
            OwnIds, OwnNames, new ArbitrageScanOptions(), Now);

        Assert.Equal(3, report.UniverseCount);
        Assert.Equal(3, report.Hits.Count);
        // Beta has lowest ratio (0.30); Gamma and Alpha tie at 0.45 so Gamma (higher profit) comes first.
        Assert.Equal([1002, 1003, 1001], report.Hits.Select(h => h.ItemId).ToArray());
        Assert.Equal(500_000, report.Budgets.ItemBudgetMeat);
        Assert.Equal(1_500_000, report.Budgets.DayBudgetMeat);
        Assert.Equal(5_000_000, report.Budgets.ReserveMeat);
        Assert.All(report.Hits, h => Assert.Null(h.SkipReason));
    }

    [Fact]
    public void Offer_above_max_ratio_is_skipped()
    {
        var item = new ArbitrageScanItemInput(2001, "Normal Item",
            Offers(2001, "Normal Item", Listing(2001, SellerA, 55_000, qty: 3)),
            RecentSales(2001, 10, 100_000));

        var report = ArbitrageScanner.Evaluate(
            [item], startMeat: 10_000_000, dayStartMeat: 10_000_000, spentToday: 0,
            OwnIds, OwnNames, new ArbitrageScanOptions { MaxRatio = 0.5 }, Now);

        Assert.Empty(report.Hits);
        var entry = Assert.Single(report.Items);
        Assert.False(entry.Qualifies);
        Assert.Equal("AboveMaxRatio", entry.SkipReason);
        Assert.Equal(55_000, entry.Floor);
        Assert.Equal(100_000, entry.Reference30d);
    }

    [Fact]
    public void Sales_older_than_30_days_do_not_count_toward_min_sales()
    {
        // 12 sales total, but 7 are 31-45 days old and only 5 are within 30 days (< default minSales 8).
        var sales = Enumerable.Range(1, 5).Select(d => (d, 100_000L, 1L))
            .Concat(Enumerable.Range(31, 7).Select(d => (d, 100_000L, 1L)))
            .ToArray();
        var item = new ArbitrageScanItemInput(2002, "Old Sales Item",
            Offers(2002, "Old Sales Item", Listing(2002, SellerA, 20_000, qty: 3)),
            History(2002, sales));

        var report = ArbitrageScanner.Evaluate(
            [item], startMeat: 10_000_000, dayStartMeat: 10_000_000, spentToday: 0,
            OwnIds, OwnNames, new ArbitrageScanOptions { MinSales = 8 }, Now);

        Assert.Empty(report.Hits);
        var entry = Assert.Single(report.Items);
        Assert.Equal(5, entry.Sales30d);
        Assert.Equal("TooFewSales", entry.SkipReason);
    }

    [Fact]
    public void Hundred_meat_lure_excludes_lure_sales_respects_daily_limit_and_enforces_min_profit()
    {
        // Mimics "jar of psychoses (Jick)": 100 Meat x13 with 1/day limit, plus 20 Pricegun sales at 100 Meat and 10 real sales at 15,000.
        var sales = Enumerable.Range(1, 20).Select(d => (d % 25 + 1, 100L, 1L))
            .Concat(Enumerable.Range(1, 10).Select(d => (d % 25 + 1, 15_000L, 1L)))
            .ToArray();
        var lureSmallProfit = new ArbitrageScanItemInput(6016, "jar of psychoses (Jick)",
            Offers(6016, "jar of psychoses (Jick)",
                Listing(6016, SellerA, 100, qty: 13, limit: 1),
                Listing(6016, SellerB, 15_000, qty: 20)),
            History(6016, sales));

        var report = ArbitrageScanner.Evaluate(
            [lureSmallProfit], startMeat: 10_000_000, dayStartMeat: 10_000_000, spentToday: 0,
            OwnIds, OwnNames, new ArbitrageScanOptions(), Now);

        Assert.Empty(report.Hits);
        var entry = Assert.Single(report.Items);
        Assert.Equal(100, entry.Floor);
        Assert.Equal(10, entry.Sales30d);          // 20 lure sales at 100 Meat excluded
        Assert.Equal(15_000, entry.Reference30d);  // true median is 15,000, not skewed to 100
        Assert.Equal(1, entry.PlannedUnits);       // purchaseLimit = 1, never 13
        Assert.Equal(14_900, entry.ExpectedProfit);
        Assert.Equal("BelowMinProfit", entry.SkipReason);

        // When a 1/day lure actually yields >= 50,000 Meat profit, it still buys at most 1 unit (never 13).
        var highRefSales = Enumerable.Range(1, 15).Select(d => (d % 25 + 1, 100L, 1L))
            .Concat(Enumerable.Range(1, 10).Select(d => (d % 25 + 1, 120_000L, 1L)))
            .ToArray();
        var lureBigProfit = new ArbitrageScanItemInput(6017, "High-Value Lure",
            Offers(6017, "High-Value Lure",
                Listing(6017, SellerA, 100, qty: 13, limit: 1),
                Listing(6017, SellerB, 120_000, qty: 5)),
            History(6017, highRefSales));

        var bigReport = ArbitrageScanner.Evaluate(
            [lureBigProfit], startMeat: 10_000_000, dayStartMeat: 10_000_000, spentToday: 0,
            OwnIds, OwnNames, new ArbitrageScanOptions(), Now);

        var hit = Assert.Single(bigReport.Hits);
        Assert.Equal(1, hit.PlannedUnits);
        Assert.Equal(100, hit.PlannedCost);
        Assert.Equal(119_900, hit.ExpectedProfit);
    }

    [Fact]
    public void Own_stores_by_id_and_by_name_are_excluded_from_floor_and_never_planned()
    {
        var item = new ArbitrageScanItemInput(3001, "Own Listing Item",
            Offers(3001, "Own Listing Item",
                Listing(3001, MallbotId, 1_000, qty: 5, storeName: "Other Name"),      // own by mallbot store id
                Listing(3001, MainId, 2_000, qty: 5, storeName: "Main Shop"),          // own by main store id
                Listing(3001, 999999, 3_000, qty: 5, storeName: "mallbot"),            // own by store name (case-insensitive)
                Listing(3001, 888888, 4_000, qty: 5, storeName: "X", sellerName: "MAINCHAR"), // own by seller name
                Listing(3001, SellerA, 90_000, qty: 5, storeName: "Stranger")),
            RecentSales(3001, 10, 100_000));

        var report = ArbitrageScanner.Evaluate(
            [item], startMeat: 10_000_000, dayStartMeat: 10_000_000, spentToday: 0,
            OwnIds, OwnNames, new ArbitrageScanOptions(), Now);

        Assert.Empty(report.Hits);
        var entry = Assert.Single(report.Items);
        Assert.Equal(90_000, entry.Floor); // all four own listings ignored
        Assert.Equal("AboveMaxRatio", entry.SkipReason);
    }

    [Fact]
    public void Item_budget_day_budget_and_reserve_bound_planned_purchases()
    {
        // startMeat = 2,000,000 -> itemBudget (5%) = 100,000, dayBudget (15%) = 300,000, reserve (50%) = 1,000,000.
        var cheap = new ArbitrageScanItemInput(4001, "Capped Item",
            Offers(4001, "Capped Item", Listing(4001, SellerA, 30_000, qty: 10)),
            RecentSales(4001, 10, 100_000));

        var itemCapReport = ArbitrageScanner.Evaluate(
            [cheap], startMeat: 2_000_000, dayStartMeat: 2_000_000, spentToday: 0,
            OwnIds, OwnNames, new ArbitrageScanOptions(), Now);
        var hit = Assert.Single(itemCapReport.Hits);
        Assert.Equal(3, hit.PlannedUnits); // floor(100,000 / 30,000) = 3 units (90,000 <= 100,000 item budget)
        Assert.Equal(90_000, hit.PlannedCost);

        // Already spent 250,000 today -> only 50,000 remaining of 300,000 day budget -> max 1 unit (30,000).
        var dayCapReport = ArbitrageScanner.Evaluate(
            [cheap], startMeat: 2_000_000, dayStartMeat: 2_000_000, spentToday: 250_000,
            OwnIds, OwnNames, new ArbitrageScanOptions(), Now);
        var dayHit = Assert.Single(dayCapReport.Hits);
        Assert.Equal(1, dayHit.PlannedUnits);
        Assert.Equal(30_000, dayHit.PlannedCost);

        // Reserve 95% of 2,000,000 = 1,900,000 -> spendable = 100,000; across 2 items only 100,000 total can be spent.
        var second = new ArbitrageScanItemInput(4002, "Second Item",
            Offers(4002, "Second Item", Listing(4002, SellerB, 35_000, qty: 5)),
            RecentSales(4002, 10, 100_000));
        var reserveReport = ArbitrageScanner.Evaluate(
            [cheap, second], startMeat: 2_000_000, dayStartMeat: 2_000_000, spentToday: 0,
            OwnIds, OwnNames, new ArbitrageScanOptions { ReservePercent = 95, ItemBudgetPercent = 10, DayBudgetPercent = 20 }, Now);
        Assert.True(reserveReport.Hits.Sum(h => h.PlannedCost) <= 100_000);
        Assert.Equal("ReserveReached", reserveReport.Items.Single(i => i.ItemId == 4002).SkipReason);
    }

    [Fact]
    public void Watchlist_parses_comments_blanks_deduplicates_and_rejects_bad_lines()
    {
        var ids = ArbitrageWatchlist.Parse([
            "# header comment",
            "",
            "  10881  ",
            "6016 # inline comment",
            "10881",
            "   # indented comment",
            "42"
        ]);
        Assert.Equal([10881, 6016, 42], ids);

        var merged = ArbitrageScanner.MergeUniverse(
            [
                new ShopListing(10881, "11-leaf clover", 3, 50_000, 0),
                new ShopListing(99, "Thing", 1, 1000, 0),
                new ShopListing(12455, "12455", 1, 50_000, 0)
            ],
            ids);
        Assert.Equal([10881, 99, 12455, 6016, 42], merged.Select(u => u.ItemId).ToArray());
        Assert.Equal("11-leaf clover", merged.Single(u => u.ItemId == 10881).Name);
        Assert.Null(merged.Single(u => u.ItemId == 12455).Name);

        Assert.Throws<ArgumentException>(() => ArbitrageWatchlist.Parse(["10881", "not-a-number"]));
        Assert.Throws<ArgumentException>(() => ArbitrageWatchlist.Parse(["0"]));
        Assert.Throws<ArgumentException>(() => ArbitrageWatchlist.Parse(["-5"]));
    }

    [Fact]
    public void Day_meat_store_is_read_only_unless_persist_is_true_and_rolls_over_at_0330_utc()
    {
        var dir = Directory.CreateTempSubdirectory("kolibri-daymeat-").FullName;
        var path = Path.Combine(dir, ArbitrageDayMeatStore.DefaultFileName);
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 29, 3, 29, 0, TimeSpan.Zero)); // still 2026-11-28 KoL day
        var store = new ArbitrageDayMeatStore(path, clock);

        Assert.Equal("2026-11-28", store.CurrentGameDay);
        // Read-only does not touch disk.
        Assert.Equal(1_200_000, store.GetOrRecord("Mallbot", startMeat: 1_000_000, countedToday: 200_000, persist: false));
        Assert.False(File.Exists(path));

        // Persisted write anchors day-start Meat for the KoL day.
        Assert.Equal(1_200_000, store.GetOrRecord("Mallbot", startMeat: 1_000_000, countedToday: 200_000, persist: true));
        Assert.True(File.Exists(path));
        // Later on the same KoL day, stored day-start Meat is returned even if live Meat changed.
        Assert.Equal(1_200_000, store.GetOrRecord("mallbot", startMeat: 800_000, countedToday: 300_000, persist: false));

        // Rollover at 03:30 UTC starts a fresh KoL day (2026-11-29).
        clock.UtcNow = new DateTimeOffset(2026, 11, 29, 3, 30, 0, TimeSpan.Zero);
        Assert.Equal("2026-11-29", store.CurrentGameDay);
        Assert.Equal(800_000, store.GetOrRecord("Mallbot", startMeat: 800_000, countedToday: 0, persist: true));
    }

    [Fact]
    public void Future_dated_pricegun_sales_do_not_count_toward_min_sales()
    {
        // 5 valid past sales + 6 future-dated sales (> Now) must yield Sales30d == 5 (< default minSales 8).
        var sales = Enumerable.Range(1, 5).Select(d => (d, 100_000L, 1L))
            .Concat(Enumerable.Range(1, 6).Select(d => (-d, 100_000L, 1L)))
            .ToArray();
        var item = new ArbitrageScanItemInput(2003, "Future Sales Item",
            Offers(2003, "Future Sales Item", Listing(2003, SellerA, 20_000, qty: 3)),
            History(2003, sales));

        var report = ArbitrageScanner.Evaluate(
            [item], startMeat: 10_000_000, dayStartMeat: 10_000_000, spentToday: 0,
            OwnIds, OwnNames, new ArbitrageScanOptions { MinSales = 8 }, Now);

        Assert.Empty(report.Hits);
        var entry = Assert.Single(report.Items);
        Assert.Equal(5, entry.Sales30d);
        Assert.Equal("TooFewSales", entry.SkipReason);
    }

    [Fact]
    public async Task Day_meat_store_fails_closed_on_corrupt_file_and_coordinates_with_lock_file()
    {
        var dir = Directory.CreateTempSubdirectory("kolibri-daymeat-lock-").FullName;
        var path = Path.Combine(dir, ArbitrageDayMeatStore.DefaultFileName);
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var store = new ArbitrageDayMeatStore(path, clock, lockTimeoutMs: 150);

        // Corrupt JSON, non-object JSON, and negative values must all fail closed (never reset to empty).
        foreach (var badContent in new[] { "{not valid json", "null", "[]", "{\"mallbot:2026-11-29\": -5}" })
        {
            File.WriteAllText(path, badContent);
            Assert.Throws<InvalidOperationException>(() =>
                store.GetOrRecord("Mallbot", startMeat: 5_000_000, countedToday: 0, persist: true));
            Assert.Throws<InvalidOperationException>(() =>
                store.GetOrRecord("Mallbot", startMeat: 5_000_000, countedToday: 0, persist: false));
            Assert.Equal(badContent, File.ReadAllText(path));
        }

        File.Delete(path);

        // Holding the cross-process lock file blocks persist: true until timeout.
        var lockPath = path + ".lock";
        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<InvalidOperationException>(() =>
                store.GetOrRecord("Mallbot", startMeat: 1_000_000, countedToday: 0, persist: true));
        }

        // Concurrent persists across separate instances coordinate cleanly via the lock file.
        var tasks = Enumerable.Range(0, 6).Select(i => Task.Run(() =>
        {
            var instance = new ArbitrageDayMeatStore(path, clock, lockTimeoutMs: 5_000);
            return instance.GetOrRecord("Mallbot", startMeat: 1_000_000 + i * 100_000, countedToday: 0, persist: true);
        })).ToArray();
        var results = await Task.WhenAll(tasks);

        // All concurrent callers observe the exact first-writer anchor and leave valid JSON on disk.
        Assert.Single(results.Distinct());
        Assert.Equal(results[0], store.GetOrRecord("Mallbot", startMeat: 9_999_999, countedToday: 0, persist: false));
    }
}
