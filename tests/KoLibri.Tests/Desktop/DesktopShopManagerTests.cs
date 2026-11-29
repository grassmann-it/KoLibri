using System.Globalization;
using KoLibri.Desktop;
using KoLibri.Extras;
using Xunit;

namespace KoLibri.Tests.Desktop;

/// <summary>Offline tests for the Desktop My shop store manager (search/filter, reprice preview, hoarding lock, batch save, add &amp; take-back).</summary>
public sealed class DesktopShopManagerTests
{
    private const int MainPlayerId = 1001;
    private const int MallbotPlayerId = 2002;
    private const int CompetitorStoreId = 56226;

    private static string ShopHtml(params (int Id, string Name, int Qty, long Price, int Limit)[] items)
    {
        var rows = string.Join("\n", items.Select(i => string.Create(CultureInfo.InvariantCulture,
            $$"""
            <tr class="deets">
              <td><input type="text" name="price[{{i.Id}}]" value="{{i.Price}}"></td>
              <td><b>{{i.Name}}</b></td>
              <td>{{i.Qty}}</td>
              <td><span class="tohide">{{i.Price:N0}}</span><input type="text" class="hideit price" name="price[{{i.Id}}]" value="{{i.Price}}"></td>
              <td><input type="text" name="limit[{{i.Id}}]" value="{{i.Limit}}"></td>
            </tr>
            """)));
        return $"""<html><body><form><input type="hidden" name="pwd" value="deadbeef">{rows}</form></body></html>""";
    }

    private static string MallOffersHtml(int itemId, string itemName, params (int StoreId, string StoreName, long Price, int Stock)[] offers)
    {
        var rows = string.Join("\n", offers.Select(o => string.Create(CultureInfo.InvariantCulture,
            $$"""
            <tr class="graybelow" id="stock_{{o.StoreId}}_{{itemId}}">
              <td style="border:none"></td>
              <td class="small store"><a href="mallstore.php?whichstore={{o.StoreId}}"><b>{{o.StoreName}}</b></a></td>
              <td class="small stock">{{o.Stock}}</td>
              <td class="small">&nbsp;</td>
              <td class="small price"><a href="mallstore.php?whichstore={{o.StoreId}}">{{o.Price:N0}}&nbsp;Meat</a></td>
            </tr>
            """)));
        return $"""
            <center><b>Search Results:</b> <b>(Items 1-{offers.Length} of {offers.Length})</b></center>
            <div id='searchresults'><a name="searchresults"></a>
            <br /><a name="results_{itemId}"></a>
            <table class="itemtable" summary="Stores selling {itemName}">
            <tr class="blackabove" id="item_{itemId}"><td><img src='x.gif' alt="{itemName}" title="{itemName}"></td>
            <td><b><a href="/mall.php?pudnuggler=%22{Uri.EscapeDataString(itemName)}%22">{itemName}</a></b></td></tr>
            {rows}
            </table></div>
            """;
    }

    private static DesktopAccounts CreateAccountsWithMainAndMallbot(FakeKol kol)
    {
        var store = new MemoryAccountStore();
        store.SaveAsync(new AccountRecord(new Account(new AccountId("main"), "MainChar", MainPlayerId, null, Array.Empty<string>()),
            "PHPSESSID=main", null, null), default).GetAwaiter().GetResult();
        store.SaveAsync(new AccountRecord(new Account(new AccountId("mallbot"), "MallbotChar", MallbotPlayerId, null, Array.Empty<string>()),
            "PHPSESSID=mallbot", null, null), default).GetAwaiter().GetResult();
        return DesktopKit.Accounts(kol, store);
    }

    [Fact]
    public async Task Search_and_filters_narrow_visible_rows_cleanly()
    {
        var kol = new FakeKol().On("GET backoffice.php", ShopHtml(
            (10881, "11-leaf clover", 4, 28_000, 0),
            (989, "tiny plastic bitchin' meatcar", 73, 17_999, 1),
            (194, "Mr. Accessory", 2, 999_999_999, 0)));
        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var vm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(accounts));
        await vm.LoadAsync();

        Assert.Equal(3, vm.TotalCount);
        Assert.Equal(3, vm.VisibleCount);
        Assert.Equal(1, vm.HoardingCount);

        // Search by substring & by exact item ID
        vm.SearchText = "clover";
        Assert.Equal(["10881"], vm.VisibleRows.Select(r => r.ItemId));
        vm.SearchText = "989";
        Assert.Equal(["989"], vm.VisibleRows.Select(r => r.ItemId));
        vm.SearchText = "";

        // Filter: Hoarding
        vm.Filter = OwnShopFilter.Hoarding;
        Assert.Equal(["194"], vm.VisibleRows.Select(r => r.ItemId));

        // Filter: Limited
        vm.Filter = OwnShopFilter.Limited;
        Assert.Equal(["989"], vm.VisibleRows.Select(r => r.ItemId));

        // Filter: Changed
        vm.Filter = OwnShopFilter.All;
        vm.Rows.Single(r => r.ItemId == "10881").DraftPriceText = "26500";
        vm.Filter = OwnShopFilter.Changed;
        Assert.Equal(["10881"], vm.VisibleRows.Select(r => r.ItemId));

        // Filter: Suggestions
        vm.Rows.Single(r => r.ItemId == "989").SuggestedPrice = 16_500;
        vm.Filter = OwnShopFilter.Suggestions;
        Assert.Equal(["989"], vm.VisibleRows.Select(r => r.ItemId));

        // Reset edits restores drafts
        vm.Filter = OwnShopFilter.All;
        vm.ResetEdits();
        Assert.Equal(0, vm.ChangedCount);
        Assert.Equal("28000", vm.Rows.Single(r => r.ItemId == "10881").DraftPriceText);
    }

    [Fact]
    public async Task CheckPrices_excludes_both_own_stores_and_ApplySuggestions_skips_hoarding_items()
    {
        var kol = new FakeKol()
            .On("GET backoffice.php", ShopHtml(
                (10881, "11-leaf clover", 4, 28_000, 0),
                (194, "Mr. Accessory", 2, 999_999_999, 0)))
            .On("POST mall.php", (_, form) =>
            {
                var decoded = Uri.UnescapeDataString(form);
                if (decoded.Contains("Accessory", StringComparison.OrdinalIgnoreCase))
                {
                    return FakeKol.Html(MallOffersHtml(194, "Mr. Accessory",
                        (CompetitorStoreId, "OtherSeller", 75_000_000, 3),
                        (MallbotPlayerId, "MallbotChar", 999_999_999, 2)));
                }
                // Main and Mallbot both sit below competitor; both MUST be excluded!
                return FakeKol.Html(MallOffersHtml(10881, "11-leaf clover",
                    (MainPlayerId, "MainChar", 10_000, 5),
                    (MallbotPlayerId, "MallbotChar", 20_000, 4),
                    (CompetitorStoreId, "Crazy Gordon", 26_000, 10)));
            });

        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var log = new SessionLogViewModel();
        var vm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(accounts), log);
        await vm.LoadAsync();

        await vm.CheckPricesAsync();

        var clover = vm.Rows.Single(r => r.ItemId == "10881");
        Assert.Equal(26_000, clover.CompetitorFloor); // Main (10k) & Mallbot (20k) excluded
        Assert.Equal(25_870, clover.SuggestedPrice);  // floor(26000 * 0.995) = 25870
        Assert.True(clover.HasSuggestion);

        var mrA = vm.Rows.Single(r => r.ItemId == "194");
        Assert.True(mrA.IsHoarding);
        Assert.Equal(75_000_000, mrA.CompetitorFloor);
        Assert.Null(mrA.SuggestedPrice);
        Assert.False(mrA.HasSuggestion);
        Assert.Contains("Hoarding-Schutz", mrA.SuggestionText ?? "", StringComparison.OrdinalIgnoreCase);

        // ApplySuggestions updates clover only, never touches Mr. Accessory
        var applied = vm.ApplySuggestions();
        Assert.Equal(1, applied);
        Assert.Equal("25870", clover.DraftPriceText);
        Assert.Equal("999999999", mrA.DraftPriceText);
        Assert.False(mrA.HasValidChange);
    }

    [Fact]
    public async Task Hoarding_lock_blocks_lowering_100M_item_without_explicit_unlock()
    {
        var mrAPrice = 999_999_999L;
        var kol = new FakeKol()
            .On("GET backoffice.php", (_, _) => FakeKol.Html(ShopHtml((194, "Mr. Accessory", 1, mrAPrice, 0))))
            .On("POST backoffice.php", (_, form) =>
            {
                var decoded = Uri.UnescapeDataString(form);
                Assert.Contains("price[194]=80000000", decoded);
                mrAPrice = 80_000_000L;
                return FakeKol.Html("<!-- U:ok -->");
            });

        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var vm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(accounts));
        await vm.LoadAsync();

        var row = Assert.Single(vm.Rows);
        row.DraftPriceText = "80000000";
        Assert.True(row.IsLoweringHoarding);

        var pending = vm.GetPendingChanges();
        Assert.True(LiveMallViewModel.RequiresHoardingUnlock(pending));

        // Without explicit unlock -> rejected, ZERO POSTs sent!
        var blocked = await vm.SaveChangesAsync(hoardingUnlocked: false);
        Assert.Equal(ActionStatus.Rejected, blocked.Status);
        Assert.Equal(0, kol.Count("POST", "backoffice.php"));
        Assert.True(vm.HasActionError);

        // With explicit unlock -> succeeds!
        var ok = await vm.SaveChangesAsync(hoardingUnlocked: true);
        Assert.Equal(ActionStatus.Done, ok.Status);
        Assert.Equal(1, kol.Count("POST", "backoffice.php"));
        Assert.Equal(80_000_000L, Assert.Single(vm.Rows).Price);
    }

    [Fact]
    public async Task Batch_save_passes_expected_price_and_limit_to_reprice_and_refreshes()
    {
        var cloverPrice = 28_000L;
        var cloverLimit = 0;
        var meatcarPrice = 17_999L;
        var meatcarLimit = 1;
        var kol = new FakeKol()
            .On("GET backoffice.php", (_, _) => FakeKol.Html(ShopHtml(
                (10881, "11-leaf clover", 4, cloverPrice, cloverLimit),
                (989, "tiny plastic bitchin' meatcar", 73, meatcarPrice, meatcarLimit))))
            .On("POST backoffice.php", (_, form) =>
            {
                var decoded = Uri.UnescapeDataString(form);
                Assert.Contains("action=updateinv", decoded);
                Assert.Contains("price[10881]=26500", decoded);
                Assert.Contains("limit[10881]=2", decoded);
                Assert.Contains("price[989]=17999", decoded);
                Assert.Contains("limit[989]=5", decoded);
                cloverPrice = 26_500L;
                cloverLimit = 2;
                meatcarLimit = 5;
                return FakeKol.Html("<!-- U:ok -->");
            });

        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var log = new SessionLogViewModel();
        var vm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(accounts), log);
        await vm.LoadAsync();

        var clover = vm.Rows.Single(r => r.ItemId == "10881");
        clover.DraftPriceText = "26500";
        clover.DraftLimitText = "2";

        // Limit-only change on meatcar
        var meatcar = vm.Rows.Single(r => r.ItemId == "989");
        meatcar.DraftLimitText = "5";

        Assert.True(vm.CanSaveChanges);
        Assert.Equal(2, vm.ChangedCount);

        var result = await vm.SaveChangesAsync();
        Assert.Equal(ActionStatus.Done, result.Status);
        Assert.Equal(1, kol.Count("POST", "backoffice.php"));
        Assert.Equal(26_500L, vm.Rows.Single(r => r.ItemId == "10881").Price);
        Assert.Equal(2, vm.Rows.Single(r => r.ItemId == "10881").CurrentLimitPerDay);
        Assert.Equal(5, vm.Rows.Single(r => r.ItemId == "989").CurrentLimitPerDay);
        Assert.Contains(log.Entries, e => e.Message.Contains("Updated 2 own-shop listing(s)"));
    }

    [Fact]
    public async Task AddFromInventory_calls_Shop_AddAsync_and_TakeBack_calls_Shop_TakeBackAsync()
    {
        var cloverQty = 3;
        var hotWingQty = 0;
        var kol = new FakeKol()
            .On("GET backoffice.php", (_, _) =>
            {
                var list = new List<(int, string, int, long, int)>();
                if (cloverQty > 0) list.Add((10881, "11-leaf clover", cloverQty, 25_000, 0));
                if (hotWingQty > 0) list.Add((471, "hot wing", hotWingQty, 1_500, 5));
                return FakeKol.Html(ShopHtml(list.ToArray()));
            })
            .On("POST backoffice.php", (_, form) =>
            {
                var decoded = Uri.UnescapeDataString(form);
                if (decoded.Contains("action=additem"))
                {
                    Assert.Contains("itemid=471", decoded);
                    Assert.Contains("quantity=6", decoded);
                    Assert.Contains("price=1500", decoded);
                    Assert.Contains("limit=5", decoded);
                    hotWingQty += 6;
                    return FakeKol.Html(ShopHtml(
                        (10881, "11-leaf clover", cloverQty, 25_000, 0),
                        (471, "hot wing", hotWingQty, 1_500, 5)));
                }
                if (decoded.Contains("action=removeitem"))
                {
                    Assert.Contains("itemid=10881", decoded);
                    Assert.Contains("qty=2", decoded);
                    cloverQty -= 2;
                    return FakeKol.Html("<!-- U:ok -->");
                }
                throw new InvalidOperationException("Unexpected POST: " + decoded);
            });

        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var log = new SessionLogViewModel();
        var vm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(accounts), log);
        await vm.LoadAsync();

        var addResult = await vm.AddFromInventoryAsync(471, 6, 1_500, limitPerDay: 5);
        Assert.Equal(ActionStatus.Done, addResult.Status);
        Assert.Contains(vm.Rows, r => r.ItemId == "471" && r.Quantity == 6 && r.Price == 1_500 && r.CurrentLimitPerDay == 5);
        Assert.Contains(log.Entries, e => e.Message.Contains("Added 6"));

        var takeResult = await vm.TakeBackAsync(10881, 2);
        Assert.Equal(ActionStatus.Done, takeResult.Status);
        Assert.Equal(1, vm.Rows.Single(r => r.ItemId == "10881").Quantity);
        Assert.Contains(log.Entries, e => e.Message.Contains("Took back 2"));
    }
}
