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

    [Fact]
    public async Task Pure_price_edit_sends_null_LimitPerDay_and_preserves_externally_set_daily_limit()
    {
        var livePrice = 28_000L;
        var liveLimit = 0;
        var postedForm = string.Empty;
        var kol = new FakeKol()
            .On("GET backoffice.php", (_, _) => FakeKol.Html(ShopHtml((10881, "11-leaf clover", 4, livePrice, liveLimit))))
            .On("POST backoffice.php", (_, form) =>
            {
                postedForm = Uri.UnescapeDataString(form);
                livePrice = 26_500L;
                return FakeKol.Html("<!-- U:ok -->");
            });

        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var vm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(accounts));
        await vm.LoadAsync();

        // User edits ONLY the price (limit stays untouched at 0)
        var clover = Assert.Single(vm.Rows);
        clover.DraftPriceText = "26500";

        // Meanwhile, an external tool sets a daily limit of 5 in KoL
        liveLimit = 5;

        var result = await vm.SaveChangesAsync();
        Assert.Equal(ActionStatus.Done, result.Status);
        Assert.Contains("price[10881]=26500", postedForm);
        Assert.Contains("limit[10881]=5", postedForm);
        Assert.Equal(5, Assert.Single(vm.Rows).CurrentLimitPerDay);
    }

    [Fact]
    public async Task SaveChangesAsync_executes_exact_confirmed_snapshot_even_if_drafts_change_later()
    {
        var cloverPrice = 28_000L;
        var meatcarPrice = 17_999L;
        var postedForm = string.Empty;
        var kol = new FakeKol()
            .On("GET backoffice.php", (_, _) => FakeKol.Html(ShopHtml(
                (10881, "11-leaf clover", 4, cloverPrice, 0),
                (989, "tiny plastic bitchin' meatcar", 10, meatcarPrice, 0))))
            .On("POST backoffice.php", (_, form) =>
            {
                postedForm = Uri.UnescapeDataString(form);
                cloverPrice = 26_500L;
                return FakeKol.Html("<!-- U:ok -->");
            });

        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var vm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(accounts));
        await vm.LoadAsync();

        var clover = vm.Rows.Single(r => r.ItemId == "10881");
        var meatcar = vm.Rows.Single(r => r.ItemId == "989");
        clover.DraftPriceText = "26500";

        // Snapshot confirmed in the modal
        var confirmed = vm.GetPendingChanges().ToArray();
        Assert.Single(confirmed);

        // Mutate drafts after snapshot (including an invalid value on another row)
        clover.DraftPriceText = "19000";
        meatcar.DraftPriceText = "not-a-number";

        var result = await vm.SaveChangesAsync(confirmed);
        Assert.Equal(ActionStatus.Done, result.Status);
        Assert.Contains("price[10881]=26500", postedForm);
        Assert.DoesNotContain("price[10881]=19000", postedForm);
        Assert.DoesNotContain("price[989]=", postedForm);

        // Also rejects > 999,999,999 in confirmed snapshot and in draft validation
        Assert.False(MallStoreRow.TryParsePrice("1000000000", out _));
        var overMax = await vm.SaveChangesAsync([new ShopPendingChange(10881, "11-leaf clover", 4, 26_500, 1_000_000_000, 0, 0)]);
        Assert.Equal(ActionStatus.Rejected, overMax.Status);
    }

    [Fact]
    public async Task Role_switch_or_window_close_during_modal_prevents_sending_action_and_load_errors_are_caught()
    {
        var kol = new FakeKol()
            .On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 4, 28_000, 0)))
            .On("GET api.php?what=inventory", (_, _) => FakeKol.Html("""{"10881":"5"}"""));

        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var provider = new DesktopLiveDataProvider(accounts);
        var mallbotVm = new LiveMallViewModel(AccountRole.Mallbot, provider);
        var mainVm = new LiveMallViewModel(AccountRole.Main, provider);
        await mallbotVm.LoadAsync();

        var clover = Assert.Single(mallbotVm.Rows);
        clover.DraftPriceText = "26500";

        // 1. Role switch while Save confirmation dialog is open -> 0 POSTs
        LiveMallViewModel? currentOwn = mallbotVm;
        var ownerVisible = true;
        await OwnShopActionFlow.SaveAsync(
            () => currentOwn,
            () => ownerVisible,
            (_, _) =>
            {
                currentOwn = mainVm; // role switched!
                return Task.FromResult<ShopConfirmResult?>(new ShopConfirmResult(Confirmed: true, HoardingUnlocked: false));
            });
        Assert.Equal(0, kol.Count("POST", "backoffice.php"));

        // 2. Window closes while Take-back dialog is open -> 0 POSTs
        currentOwn = mallbotVm;
        ownerVisible = true;
        await OwnShopActionFlow.TakeBackAsync(
            () => currentOwn,
            () => ownerVisible,
            clover,
            (_, _) =>
            {
                ownerVisible = false; // window closed!
                return Task.FromResult<int?>(2);
            });
        Assert.Equal(0, kol.Count("POST", "backoffice.php"));

        // 3. Role switch during inventory fetch (before Add dialog opens) -> dialog never opens, 0 POSTs
        currentOwn = mallbotVm;
        ownerVisible = true;
        var addDialogOpened = false;
        var switchingKol = new FakeKol()
            .On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 4, 28_000, 0)))
            .On("GET api.php?what=inventory", (_, _) =>
            {
                currentOwn = mainVm; // role switched during async inventory fetch!
                return FakeKol.Html("""{"10881":"5"}""");
            });
        await using var switchingAccounts = CreateAccountsWithMainAndMallbot(switchingKol);
        var switchingProvider = new DesktopLiveDataProvider(switchingAccounts);
        var switchingMallbot = new LiveMallViewModel(AccountRole.Mallbot, switchingProvider);
        currentOwn = switchingMallbot;
        await OwnShopActionFlow.AddFromInventoryAsync(
            () => currentOwn,
            () => ownerVisible,
            (_, _) =>
            {
                addDialogOpened = true;
                return Task.FromResult<ShopAddRequest?>(new ShopAddRequest(10881, "11-leaf clover", 1, 25_000, 0));
            });
        Assert.False(addDialogOpened);
        Assert.Equal(0, switchingKol.Count("POST", "backoffice.php"));

        // 4. Inventory fetch error is caught cleanly and surfaced on own.ActionError (never crashes async void)
        var failingKol = new FakeKol()
            .On("GET api.php?what=inventory", (_, _) => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError));
        await using var failingAccounts = CreateAccountsWithMainAndMallbot(failingKol);
        var failingVm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(failingAccounts));
        LiveMallViewModel? currentFailing = failingVm;
        await OwnShopActionFlow.AddFromInventoryAsync(
            () => currentFailing,
            () => true,
            (_, _) => Task.FromResult<ShopAddRequest?>(null));
        Assert.True(failingVm.HasActionError);
        Assert.False(failingVm.IsOwnShopBusy);
    }

    [Fact]
    public async Task Unclear_take_back_preserves_error_banner_after_reload_and_busy_disables_controls()
    {
        var postDone = false;
        var postCount = 0;
        var kol = new FakeKol()
            .On("GET backoffice.php", (_, _) =>
            {
                if (postDone && postCount == 1)
                {
                    postCount++;
                    return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
                }
                return FakeKol.Html(ShopHtml((10881, "11-leaf clover", 4, 28_000, 0)));
            })
            .On("POST backoffice.php", (_, _) =>
            {
                postDone = true;
                postCount = 1;
                return FakeKol.Html("<!-- U:ok -->");
            });

        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var vm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(accounts));
        await vm.LoadAsync();

        var row = Assert.Single(vm.Rows);
        Assert.True(vm.CanInteract);
        Assert.True(row.CanTakeBack);

        // TakeBack control GET returns 500 -> Unclear -> subsequent reload succeeds, but error banner MUST stay visible!
        var unclear = await vm.TakeBackAsync(10881, 2);
        Assert.Equal(ActionStatus.Unclear, unclear.Status);
        Assert.True(vm.HasActionError);
        Assert.Contains("not readable", vm.ActionError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.IsOwnShopBusy);
        Assert.True(vm.CanInteract);
        Assert.True(Assert.Single(vm.Rows).CanTakeBack);
    }

    [Fact]
    public async Task CheckPrices_disables_all_own_shop_actions_while_running_and_reenables_on_cancel()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kol = new FakeKol()
            .On("GET backoffice.php", ShopHtml((10881, "11-leaf clover", 4, 28_000, 0)))
            .On("POST mall.php", (_, _) =>
            {
                entered.TrySetResult();
                release.Task.Wait(TimeSpan.FromSeconds(5));
                return FakeKol.Html(MallOffersHtml(10881, "11-leaf clover", (CompetitorStoreId, "Other", 26_000, 10)));
            });

        await using var accounts = CreateAccountsWithMainAndMallbot(kol);
        var vm = new LiveMallViewModel(AccountRole.Mallbot, new DesktopLiveDataProvider(accounts));
        await vm.LoadAsync();
        var row = Assert.Single(vm.Rows);
        row.DraftPriceText = "27000";

        var checkTask = Task.Run(() => vm.CheckPricesAsync());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.IsOwnShopBusy);
        Assert.True(vm.IsCheckingPrices);
        Assert.False(vm.CanInteract);
        Assert.False(vm.CanCheckPrices);
        Assert.False(vm.CanSaveChanges);
        Assert.False(vm.CanResetEdits);
        Assert.False(row.CanTakeBack);

        // Concurrent Save while CheckPrices is running must be rejected without sending any POST
        var blockedSave = await vm.SaveChangesAsync();
        Assert.Equal(ActionStatus.Rejected, blockedSave.Status);
        Assert.Equal(0, kol.Count("POST", "backoffice.php"));

        vm.CancelPriceCheck();
        release.TrySetResult();
        await checkTask;

        Assert.False(vm.IsOwnShopBusy);
        Assert.False(vm.IsCheckingPrices);
        Assert.True(vm.CanInteract);
        Assert.True(row.CanTakeBack);
    }
}
