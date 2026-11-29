using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KoLibri;
using KoLibri.Desktop;
using KoLibri.Extras;

// Offline: in-memory accounts (no stored session, no network), a temp settings file, fixture data.
if (Environment.GetEnvironmentVariable("KOLIBRI_QA_XVFB") != "1")
{
    Console.Error.WriteLine("Run inside xvfb-run with KOLIBRI_QA_XVFB=1. Refusing to open on a real desktop.");
    return 2;
}

var outDir = Path.GetFullPath(args.FirstOrDefault(a => !a.StartsWith("--")) ?? "qa");
Directory.CreateDirectory(outDir);
var only = args.FirstOrDefault(a => a.StartsWith("--only="))?[7..];
var done = new TaskCompletionSource();
var thread = new Thread(() =>
{
    try
    {
        EmbeddedBrowserBackend.Initialize(AppBuilder.Configure<App>().UsePlatformDetect()).SetupWithoutStarting();
        using var stop = new CancellationTokenSource();
        Dispatcher.UIThread.Post(async () =>
        {
            try { await RunAsync(); done.SetResult(); }
            catch (Exception e) { done.TrySetException(e); }
            finally { stop.Cancel(); }
        });
        Dispatcher.UIThread.MainLoop(stop.Token);
    }
    catch (Exception e) { done.TrySetException(e); }
});
thread.Start();
try { await done.Task; } catch (Exception e) { Console.Error.WriteLine(e); return 1; }
return 0;

async Task RunAsync()
{
    var tmp = Directory.CreateTempSubdirectory("kolibri-qa-");
    try
    {
        foreach (var (w, h) in new[] { (820, 700), (1280, 900) })
        foreach (var dark in new[] { false, true })
        {
            var theme = dark ? "dark" : "light";
            var settings = new DesktopSettingsStore(Path.Combine(tmp.FullName, $"s-{w}-{theme}.json"));
            // No stored account and an offline-only handler: the window can never reach KoL.
            var store = new InMemoryAccountStore();
            var offline = new NoNetwork();
            var accounts = new DesktopAccounts(new KolibriOptions
            {
                AccountStore = store,
                StateDirectory = tmp.FullName,
                HttpHandler = offline,
                AutoReconnect = () => false
            });
            var window = new MainWindow(null, tmp.FullName, accounts, settings)
            { Width = w, Height = h };
            Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            window.Show();
            await Pump(2500); // Opened handler: sign-in offer opens Settings
            Application.Current.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            string P(string n) => $"{w}-{theme}-{n}";
            var set = (string name) => !(only is not null && !name.Contains(only));
            CheckPrimaryNavigation(window);

            SeedFixtures(window);
            if (set("settings-signin")) Shot(window, P("settings-signin"));
            var pickerScenarios = new[] { "picker-empty", "picker-skel", "picker-christmas", "picker-show-all", "picker-access", "picker-favorites", "picker-stage-b" };
            if (set("adventures") || set("adventures-choice") || set("adventures-mood") || pickerScenarios.Any(set))
                await Section(window, "NavAdventure");
            Shot(window, P("adventures"));
            if (set("adventures-mood"))
            {
                SeedCharpane(window, withSkills: true);
                var moodExpander = window.FindControl<Expander>("MoodExpander")
                    ?? throw new InvalidOperationException("MoodExpander was not found on AdventuresView.");
                moodExpander.IsExpanded = true;
                var moodEditor = Priv<MoodEditorViewModel?>(window, "_moodEditor")
                    ?? throw new InvalidOperationException("MoodEditorViewModel was not initialized.");
                moodEditor.Rows.Clear();
                moodEditor.AddRow("Polka of Plenty", 5, "skill:The Polka of Plenty");
                moodEditor.AddRow("Empathy", 10, "cast Empathy of the Newt");
                moodEditor.AddRow("Pungent", 3, "item:Doc Galaktik's Pungent Unguent");
                moodEditor.Rows[0].PreviewStatus = "ok (12t)";
                moodEditor.Rows[1].PreviewStatus = "cast (0t)";
                moodEditor.Rows[2].PreviewStatus = "use (0t)";
                moodEditor.StatusMessage = "Preview (cached): 1 ok · 2 to renew";
                var maintainCheck = window.FindControl<CheckBox>("MaintainMoodCheck")!;
                maintainCheck.IsChecked = true;
                await Pump(400);
                if (moodExpander.FindAncestorOfType<ScrollViewer>() is { } moodScroll
                    && moodExpander.TranslatePoint(new Point(0, 0), (Visual)moodScroll.Content!) is { } moodAt)
                    moodScroll.Offset = new Vector(0, Math.Max(0, moodAt.Y - 8));
                await Pump(400);
                CheckMoodLayout(window, moodExpander);
                Shot(window, P("adventures-mood"));
                moodExpander.IsExpanded = false;
            }
            if (pickerScenarios.Any(set))
            {
                var picker = Priv<LocationPickerViewModel?>(window, "_locationPicker")
                    ?? throw new InvalidOperationException("The location picker did not load.");
                var search = window.FindControl<TextBox>("EncounterFilterBox")!;
                var showAll = window.FindControl<CheckBox>("LocationPickerShowAll")!;
                var list = window.FindControl<ListBox>("EncounterLocationsGrid")!;
                var stopItemBox = window.FindControl<TextBox>("EncounterBatchItem")!;
                var stopSuggestions = window.FindControl<ListBox>("EncounterBatchItemSuggestions")!;
                var startOnce = window.FindControl<Button>("EncounterStartButton")!;
                var startBatch = window.FindControl<Button>("EncounterBatchStart")!;
                Shot(window, P("picker-empty"));
                search.Text = "skel"; await Pump(400); Shot(window, P("picker-skel"));
                search.Text = "Christmas";
                await Pump(400);
                list.ScrollIntoView(picker.Entries.Last(entry => entry.IsHeader));
                await Pump(400); Shot(window, P("picker-christmas"));
                search.Text = "";
                showAll.IsChecked = true;
                await Pump(400);
                if (!picker.ShowAllLocations || picker.Entries.Last().Section != LocationPickerViewModel.ArchiveSection)
                    throw new InvalidOperationException("Show all did not reveal the archive.");
                picker.Move(-1);
                await Pump(400); Shot(window, P("picker-show-all"));
                showAll.IsChecked = false;
                picker.SetOwnedInventoryItems(["deed to Oliver's Place"]);
                picker.SetCharacterMainStat(120);
                search.Text = "speakeasy"; await Pump(400); Shot(window, P("picker-access"));
                search.Text = "";
                foreach (var id in new[] { "adventure=439:The Skeleton Store", "adventure=264:The Defiled Nook" })
                    picker.ToggleFavorite(id);
                foreach (var id in new[] { "adventure=15:The Spooky Forest", "adventure=439:The Skeleton Store" })
                    picker.MarkUsed(id);
                picker.Select("adventure=439:The Skeleton Store");
                picker.SetAccess(264, false, "The Cyrpt is not open yet.");
                await Pump(400);
                list.ScrollIntoView(0);
                await Pump(400); Shot(window, P("picker-favorites"));

                // Stage B + #9/#2 visual check: Requires access item (owned sorted first), stat warning, stop-item suggestions, special-route tooltip.
                picker.Select("clan_gym=MUSCLE:Pump Up Muscle");
                await Pump(200);
                if (ToolTip.GetTip(startOnce)?.ToString() != "This location cannot be started directly (special route)."
                    || ToolTip.GetTip(startBatch)?.ToString() != "This location cannot be started directly (special route).")
                    throw new InvalidOperationException("Special route must set the special-route tooltip on both start buttons.");
                showAll.IsChecked = false;
                picker.ToggleFavorite("adventure=166:A Maze of Sewer Tunnels");
                picker.ToggleZone(LocationPickerViewModel.RequiresAccessSection, expand: true);
                search.Text = "";
                stopItemBox.Text = "hot wing";
                await Pump(400);
                if (!stopSuggestions.IsVisible || stopSuggestions.ItemCount == 0)
                    throw new InvalidOperationException("Stop-item suggestions did not appear for 'hot wing'.");
                var reqHeader = picker.Entries.First(e => e.IsHeader && e.Section == LocationPickerViewModel.RequiresAccessSection);
                list.ScrollIntoView(reqHeader);
                await Pump(400);
                Shot(window, P("picker-stage-b"));
                stopItemBox.Text = "";
                await Pump(100);
            }
            if (w == 1280 && !dark && set("adventures-choice"))
            {
                window.ShowDecisionForQa(new NeedsDecisionInfo
                {
                    RunId = "qa", ChoiceId = "1003", Title = "A Turtle Tamer appears",
                    Options = new[] { new ChoiceOptionInfo(1, "Help the turtle"),
                        new ChoiceOptionInfo(2, "Leave it alone") },
                    Reason = "No choice policy answers this choice. Pick an option."
                });
                await Pump(400); Shot(window, P("adventures-choice"));
            }
            if (set("inventory-items") || set("inventory-gear") || set("inventory-skills") || set("charpane-skills"))
            {
                await Section(window, "NavInventory"); SeedFixtures(window); await Pump(500); Shot(window, P("inventory-items"));
                if (set("inventory-gear"))
                {
                    SeedCharpane(window);
                    Click(window, "InvViewGear");
                    SeedGear(window);
                    await Pump(400);
                    var gear = window.FindControl<GearView>("InventoryGearView")!;
                    var famPicker = gear.FindControl<ComboBox>("FamiliarPicker")!;
                    var outfitPicker = gear.FindControl<ComboBox>("OutfitPicker")!;
                    var equipBtn = gear.FindControl<Button>("EquipMaximizedButton")!;
                    var changes = gear.FindControl<ItemsControl>("MaximizerChangesList")!;
                    if (!famPicker.IsEffectivelyVisible || famPicker.ItemCount < 2
                        || !outfitPicker.IsEffectivelyVisible || outfitPicker.ItemCount < 2
                        || !equipBtn.IsEffectivelyVisible || !equipBtn.IsEnabled
                        || changes.ItemCount == 0)
                        throw new InvalidOperationException("GearView controls or maximizer preview rows are missing.");
                    Shot(window, P("inventory-gear"));
                }
                if (set("inventory-skills") || set("charpane-skills"))
                {
                    Click(window, "InvViewSkills"); await Pump(400);
                    var skills = window.FindControl<ListBox>("SkillList")!;
                    var message = window.FindControl<TextBlock>("SkillListMessage")!;
                    if (skills.Items.Count != 0 || !message.IsEffectivelyVisible || message.Text != "Sign in to see your skills")
                        throw new InvalidOperationException("Signed-out Inventory Skills must show the sign-in prompt.");
                    Shot(window, P("inventory-skills-signed-out"));
                    SeedCharpane(window, withSkills: true);
                    await Pump(300);
                    if (!skills.Items.OfType<SkillRow>().Select(skill => skill.Name).SequenceEqual(["Cannelloni Cocoon", "The Ode to Booze"])
                        || message.IsVisible)
                        throw new InvalidOperationException("Inventory Skills must show the fixture character's castable skills.");
                    Shot(window, P("inventory-skills")); Shot(window, P("charpane-skills"));
                }
                Click(window, "InvViewItems");
            }
            else SeedCharpane(window);
            if (set("mall-empty") || set("mall-results") || set("mall-clover") || set("mall-queued-buys") || set("mall-own-shop"))
            {
                await Section(window, "NavMall"); Shot(window, P("mall-empty"));
                if (set("mall-results")) { await SeedMallResults(window); await Pump(500); Shot(window, P("mall-results")); }
                if (set("mall-clover")) { await SeedCloverResults(window); await Pump(500); Shot(window, P("mall-clover")); }
                if (set("mall-queued-buys"))
                {
                    await SeedQueuedBuys(window); await Pump(900);
                    var mall = window.FindControl<MallSearchView>("MallSearch")!;
                    CheckTextFits(mall.FindControl<TextBlock>("UnclearPurchasesText")!, mustWrap: w == 820);
                    Shot(window, P("mall-queued-buys"));
                }
                if (set("mall-own-shop"))
                {
                    await SeedOwnShop(window);
                    await Pump(500);
                    var mall = window.FindControl<MallSearchView>("MallSearch")!;
                    var filterBox = mall.FindControl<TextBox>("OwnShopFilterBox")!;
                    var saveBtn = mall.FindControl<Button>("OwnShopSaveButton")!;
                    var checkBtn = mall.FindControl<Button>("OwnShopCheckPricesButton")!;
                    var applyBtn = mall.FindControl<Button>("OwnShopApplySuggestionsButton")!;
                    var addBtn = mall.FindControl<Button>("OwnShopAddInventoryButton")!;
                    var rowsList = mall.FindControl<ListBox>("OwnShopRows")!;
                    if (!filterBox.IsEffectivelyVisible || !saveBtn.IsEffectivelyVisible || !checkBtn.IsEffectivelyVisible
                        || !applyBtn.IsEffectivelyVisible || !addBtn.IsEffectivelyVisible || rowsList.Items.Count != 3)
                        throw new InvalidOperationException("Own shop store manager controls or seeded rows are not visible.");
                    CheckTextFits(mall.FindControl<TextBlock>("OwnShopSummary")!, mustWrap: false);
                    CheckTextFits(mall.FindControl<TextBlock>("OwnShopFilterSummary")!, mustWrap: false);
                    Shot(window, P("mall-own-shop"));
                    var hoardConfirm = new ShopConfirmDialog(AccountRole.Mallbot,
                        [new ShopPendingChange(194, "Mr. Accessory", 2, 999_999_999, 50_000_000, 0, 0)]);
                    if (!hoardConfirm.RequiresHoardingUnlock || hoardConfirm.IsConfirmButtonEnabled)
                        throw new InvalidOperationException("ShopConfirmDialog must disable Confirm before the hoarding unlock checkbox is checked.");
                    hoardConfirm.SetHoardingUnlocked(true);
                    if (!hoardConfirm.IsConfirmButtonEnabled)
                        throw new InvalidOperationException("ShopConfirmDialog must enable Confirm once the hoarding unlock checkbox is checked.");
                    hoardConfirm.SetHoardingUnlocked(false);
                    if (hoardConfirm.IsConfirmButtonEnabled)
                        throw new InvalidOperationException("ShopConfirmDialog must disable Confirm again when the hoarding unlock checkbox is unchecked.");
                }
            }
            if (set("daily") || set("daily-stale") || set("daily-invalid-cargo"))
            {
                await Section(window, "NavDaily");
                if (set("daily"))
                {
                    var snapshot = window.FindControl<TextBlock>("DailySnapshotText")!;
                    var summary = window.FindControl<TextBlock>("DailySummaryText")!;
                    if (!snapshot.IsEffectivelyVisible || snapshot.Text != "Sign in to load today's steps." || summary.IsVisible)
                        throw new InvalidOperationException("Signed-out Daily must show the sign-in prompt.");
                    Shot(window, P("daily-signed-out"));
                    SeedDaily(window, stale: false); await Pump(400);
                    if (snapshot.IsVisible || summary.Text != "3 open · 3 done")
                        throw new InvalidOperationException("Populated Daily fixtures must replace the empty messages.");
                    Shot(window, P("daily"));
                }
                SeedDaily(window, stale: true); await Pump(400); Shot(window, P("daily-stale"));
                SeedDaily(window, stale: false);
                await CheckDailyOptions(window, settings);
                if (set("daily-invalid-cargo"))
                {
                    window.FindControl<TextBox>("DailyCargoPockets")!.Text = "abc";
                    await Pump(400);
                    var error = window.FindControl<TextBlock>("DailyItemError")!;
                    if (!error.IsVisible || settings.Load().DailyCargoPockets != "621,484")
                        throw new InvalidOperationException("Invalid Cargo pockets must show an error and keep the last saved list.");
                    var scroll = window.FindControl<ScrollViewer>("PageScroll")!;
                    var errorPosition = error.TranslatePoint(new Point(), scroll);
                    if (errorPosition is not { } at || at.Y < -1 || at.Y + error.Bounds.Height > scroll.Viewport.Height + 1)
                        throw new InvalidOperationException("Invalid Cargo input must bring the entire error into the page viewport.");
                    var action = window.FindControl<ListBox>("DailyRows")!.GetVisualDescendants().OfType<TextBlock>()
                        .Single(text => text.Text == "Pocket 4: onyx knight");
                    CheckTextFits(action, mustWrap: false);
                    Shot(window, P("daily-invalid-cargo"));
                }
            }
            if (set("chat-mail")) { await Section(window, "NavCommunication"); Shot(window, P("chat-mail")); }
            if (set("browser") || set("browser-opening") || set("browser-error") || set("browser-system"))
            {
                await Section(window, "NavBrowser"); await Pump(600);
                var browser = window.FindControl<BrowserView>("BrowserPanel")!;
                CheckBrowserToolbar(window, browser);
                Shot(window, P("browser"));
                if (w == 1280 && !dark)
                {
                    foreach (var state in new[] { "opening", "error", "system" })
                    {
                        browser.ShowStateForQa(state); await Pump(300); Shot(window, P("browser-" + state));
                    }
                    await CheckBrowserResize(window, browser);
                    if (only == "browser" && OperatingSystem.IsLinux() &&
                        BrowserModePolicy.Current() == BrowserMode.Embedded)
                        await CheckGtkBrowser(browser, store, offline);
                }
            }
            if (set("settings") || set("settings-session-log") || set("help") || set("settings-daily")
                || set("settings-combat") || set("settings-combat-farm"))
            {
                await Section(window, "NavSettings"); Shot(window, P("settings"));
                if (set("settings-session-log"))
                {
                    var qaLog = Priv<SessionLogViewModel>(window, "_log");
                    qaLog.RoleProvider = () => "Main"; qaLog.Purchase("Purchased 1 × hot wing at 1,200 Meat");
                    qaLog.Purchase("Purchased 1 × hot wing at 1,200 Meat");
                    qaLog.RoleProvider = () => "Mallbot"; qaLog.Error("Mall search failed: KoL did not answer.");
                    window.FindControl<Expander>("SessionLogExpander")!.IsExpanded = true;
                    await Pump(400); Shot(window, P("settings-session-log"));
                }
                if (set("help"))
                {
                    window.ShowShortcutHelpForQa(); await Pump(300); Shot(window, P("help"));
                    window.FindControl<Border>("ShortcutHelpOverlay")!.IsVisible = false;
                }
                if (set("settings-daily")) { await SeedSettingsDaily(window); Shot(window, P("settings-daily")); }
                if (set("settings-combat") || set("settings-combat-farm"))
                {
                    await SeedSettingsCombat(window, "CombatSection"); Shot(window, P("settings-combat"));
                    await SeedSettingsCombat(window, "CombatFarmCard"); Shot(window, P("settings-combat-farm"));
                    window.FindControl<Expander>("CombatExpander")!.IsExpanded = false;
                }
            }
            if (set("mall-session-log"))
            {
                window.FindControl<Expander>("SessionLogExpander")!.IsExpanded = true;
                await Section(window, "NavMall"); Shot(window, P("mall-session-log"));
                window.FindControl<Expander>("SessionLogExpander")!.IsExpanded = false;
            }

            if (w == 1280 && set("buy-dialog"))
            {
                var dialog = new MallPurchaseDialog(
                    new MallPurchasePromptContext("Mallbot", FixtureOffers()[2], 3, 20_000, 3_500));
                dialog.Show(window);
                await Pump(800);
                Shot(dialog, P("buy-dialog"));
                dialog.Close();
            }
            window.Close();
            await Pump(300);
        }
    }
    finally { try { tmp.Delete(true); } catch { } }
}

static void CheckPrimaryNavigation(MainWindow window)
{
    var buttons = new[] { "NavAdventure", "NavInventory", "NavMall", "NavDaily" }
        .Select(name => window.FindControl<Button>(name)!).ToArray();
    var first = buttons[0].TranslatePoint(new Point(), window);
    if (first is null || buttons.Any(button => button.TranslatePoint(new Point(), window) is not { } at ||
        Math.Abs(at.Y - first.Value.Y) > 1 || at.X + button.Bounds.Width > window.ClientSize.Width))
        throw new InvalidOperationException("The primary navigation must fit on one row.");
}

static void CheckTextFits(TextBlock text, bool mustWrap)
{
    var layout = text.TextLayout;
    if (!text.IsEffectivelyVisible || layout.Width > text.Bounds.Width + 1 || layout.Height > text.Bounds.Height + 1 ||
        layout.TextLines.Sum(line => line.Length) < text.Text?.Length || (mustWrap && layout.TextLines.Count < 2))
        throw new InvalidOperationException($"Text does not fit {text.Bounds.Size} in {layout.TextLines.Count} line(s) ({layout.Width}×{layout.Height}): {text.Text}");
}

static async Task CheckDailyOptions(MainWindow window, DesktopSettingsStore settings)
{
    var mode = window.FindControl<ComboBox>("DailyCargoMode")!;
    var pockets = window.FindControl<TextBox>("DailyCargoPockets")!;
    var chess = window.FindControl<CheckBox>("DailyPlayChess")!;
    if (pockets.IsEnabled) throw new InvalidOperationException("Cargo pockets must be disabled in automatic mode.");
    mode.SelectedIndex = 1;
    pockets.Text = "621,484";
    chess.IsChecked = true;
    await Pump(300);
    var saved = settings.Load();
    if (!pockets.IsEnabled || saved.DailyCargoMode != "list" || saved.DailyCargoPockets != "621,484" || !saved.DailyPlayChess)
        throw new InvalidOperationException("Daily options did not apply without running the routine.");
}

static async Task CheckGtkBrowser(BrowserView browser, InMemoryAccountStore store, NoNetwork offline)
{
    if (File.ReadLines("/proc/self/maps").Any(line => line.Contains("libwebkit2gtk", StringComparison.Ordinal)))
        throw new InvalidOperationException("WebKitGTK was loaded before the browser needed it.");

    var account = new Account(new AccountId(DesktopAccounts.IdOf(AccountRole.Main)), "Offline browser", 1, null, []);
    await store.SaveAsync(new AccountRecord(account, "PHPSESSID=offline", null, DateTimeOffset.UtcNow.AddHours(1)), default);
    offline.ServeBrowser = true;
    await browser.OpenAsync();
    await WaitForAsync(() => Priv<bool>(browser, "_navigated") && offline.BrowserLoads >= 1);

    var firstView = Priv<IEmbeddedBrowser>(browser, "_web");
    await browser.OpenAsync(forceRefresh: true);
    await WaitForAsync(() => offline.BrowserLoads >= 2);
    if (firstView.AllowNavigation("file:///offline") ||
        firstView.AllowNavigation("https://example.invalid/first") ||
        firstView.AllowNavigation("https://example.invalid/second"))
        throw new InvalidOperationException("An external navigation bypassed relay policy.");
    await WaitForAsync(() => Priv<Window?>(browser, "_externalDialog") is not null);
    var dialog = Priv<Window>(browser, "_externalDialog");
    if (dialog.GetVisualDescendants().OfType<Button>().Count(button => button.IsCancel && Equals(button.Content, "Stay here")) != 1)
        throw new InvalidOperationException("The external-link dialog needs a cancel action.");
    dialog.Close();
    await Pump(150);
    if (Priv<Window?>(browser, "_externalDialog") is not null)
        throw new InvalidOperationException("External navigations opened multiple prompts.");

    browser.StopForLogin();
    if (Priv<IEmbeddedBrowser?>(browser, "_web") is not null)
        throw new InvalidOperationException("Re-login left a native browser attached.");
    await browser.OpenAsync();
    await WaitForAsync(() => Priv<bool>(browser, "_navigated") && offline.BrowserLoads >= 3);
    if (ReferenceEquals(firstView, Priv<IEmbeddedBrowser>(browser, "_web")))
        throw new InvalidOperationException("Re-login reused the previous browser view.");
    Console.WriteLine("Browser lifecycle: deferred GTK, refreshed, single external prompt, recreated after re-login.");
}

static async Task WaitForAsync(Func<bool> condition)
{
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    while (!condition()) await Task.Delay(50, limit.Token);
}

static void CheckBrowserToolbar(MainWindow window, BrowserView browser)
{
    var expected = new[] { "◀", "▶", "⟳", "Open in system browser", "Main", "Adventure", "Campground", "Inventory" };
    var buttons = browser.GetVisualDescendants().OfType<Button>().ToArray();
    foreach (var label in expected)
    {
        var button = buttons.FirstOrDefault(b => Equals(b.Content, label))
            ?? throw new InvalidOperationException($"Browser toolbar button '{label}' not found.");
        if (!button.IsEffectivelyVisible || button.Bounds.Width <= 0 || button.Bounds.Height <= 0)
            throw new InvalidOperationException($"Browser toolbar button '{label}' is not visible.");
        var pos = button.TranslatePoint(new Point(), window);
        if (pos is not { } at || at.X < -1 || at.X + button.Bounds.Width > window.ClientSize.Width + 1)
            throw new InvalidOperationException($"Browser toolbar button '{label}' is clipped at {window.ClientSize.Width}px.");
    }
    var address = browser.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "BrowserAddressBox")
        ?? throw new InvalidOperationException("Browser address TextBox not found.");
    if (!address.IsEffectivelyVisible || address.Bounds.Width < 160)
        throw new InvalidOperationException($"Browser address bar width {address.Bounds.Width:0.#}px is smaller than 160px at {window.ClientSize.Width}px.");
}

static void CheckMoodLayout(MainWindow window, Expander expander)
{
    foreach (var name in new[] { "MaintainMoodCheck", "MoodAddButton", "MoodSaveButton", "MoodPreviewButton", "MoodApplyNowButton" })
    {
        var control = window.FindControl<Control>(name)
            ?? throw new InvalidOperationException($"Mood control '{name}' not found.");
        if (!control.IsEffectivelyVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
            throw new InvalidOperationException($"Mood control '{name}' is not visible.");
        var pos = control.TranslatePoint(new Point(), window);
        if (pos is not { } at || at.X < -1 || at.X + control.Bounds.Width > window.ClientSize.Width + 1)
            throw new InvalidOperationException($"Mood control '{name}' is clipped at {window.ClientSize.Width}px.");
    }
    var status = window.FindControl<TextBlock>("MoodStatusText")!;
    CheckTextFits(status, mustWrap: false);
    var rows = window.FindControl<ItemsControl>("MoodRowsControl")!;
    if (rows.ItemCount != 3)
        throw new InvalidOperationException($"Expected 3 seeded mood rows, found {rows.ItemCount}.");
    foreach (var button in rows.GetVisualDescendants().OfType<Button>())
    {
        if (!button.IsEffectivelyVisible)
            throw new InvalidOperationException("A mood row remove button is not visible.");
        var pos = button.TranslatePoint(new Point(), window);
        if (pos is not { } at || at.X + button.Bounds.Width > window.ClientSize.Width + 1)
            throw new InvalidOperationException($"A mood row remove button is clipped at {window.ClientSize.Width}px.");
    }
    if (!expander.IsEffectivelyVisible)
        throw new InvalidOperationException("MoodExpander is not visible.");
}

static async Task CheckBrowserResize(MainWindow window, BrowserView browser)
{
    var original = browser.Bounds.Height;
    window.Height -= 100;
    await Pump(150);
    var smaller = browser.Bounds.Height;
    var log = window.FindControl<Expander>("SessionLogExpander")!;
    log.IsExpanded = true;
    await Pump(150);
    if (smaller >= original || browser.Bounds.Height >= smaller)
        throw new InvalidOperationException("The browser did not resize with its window and log.");
    log.IsExpanded = false;
}

static void SeedCharpane(MainWindow w, bool withSkills = false)
{
    var now = DateTimeOffset.UtcNow;
    var status = new Status("QA Tester", 13, 2345678, 87, now)
    {
        Hp = 120, MaxHp = 200, Mp = 85, MaxMp = 150,
        Muscle = new StatValue(210, 150),
        Mysticality = new StatValue(185, 160),
        Moxie = new StatValue(140, 140),
        Fullness = new global::KoLibri.OrganState(5, 15), Inebriety = new global::KoLibri.OrganState(3, 19), Spleen = new global::KoLibri.OrganState(7, 15),
        FamiliarId = 9, FamiliarWeight = 20,
        Effects = [new(71, "Ode to Booze", 14), new(0, "Ur-Kel's Aria of Annoyance", 120), new(0, "Polka of Plenty", 1)]
    };
    var charpane = CharpaneState.FromStatus(status, "Main", now);
    if (withSkills)
    {
        typeof(Status).GetProperty("Skills", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(status,
            new[] { "Cannelloni Cocoon", "The Ode to Booze", "%fn, sing a song of my prowess" });
        typeof(MainWindow).GetMethod("ShowCharpane", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, [charpane, status]);
    }
    else w.FindControl<CharpaneView>("CharacterPane")!.Show(charpane);
}

static async Task Pump(int ms) => await Task.Delay(ms);

async Task Section(MainWindow w, string nav) { Click(w, nav); await Pump(700); }

static void Click(MainWindow w, string name)
    => w.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

void Shot(TopLevel t, string name)
{
    if (only is not null && !name.Contains(only, StringComparison.Ordinal)) return;
    Dispatcher.UIThread.RunJobs();
    var size = t.ClientSize;
    var scaling = 1.0;
    var bmp = new RenderTargetBitmap(new PixelSize((int)size.Width, (int)size.Height), new Vector(96 * scaling, 96 * scaling));
    bmp.Render(t);
    bmp.Save(Path.Combine(outDir, name + ".png"));
    Console.WriteLine(name);
}

static T Priv<T>(object o, string field) =>
    (T)o.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(o)!;

static List<MallOfferRow> FixtureOffers() =>
[
    Row(1, "Hot wing", 1200, 50), Row(2, "Hot wing", 1350, 12), Row(3, "Hot wing", 1499, 3),
    Row(4, "Hot wing", 2000, null)
];
static MallOfferRow Row(int rank, string item, long price, int? stock) => new()
{
    Rank = rank, ItemId = "471", ItemName = item, ShopId = (100 + rank).ToString(), ShopName = $"Fixture Shop {rank}",
    UnitPrice = price, Stock = stock, LimitKind = rank == 3 ? MallLimitKind.Limited : MallLimitKind.Unlimited,
    DailyLimit = rank == 3 ? 5 : null, PricegunMedian = 1300, CanBuy = true
};

static void SeedFixtures(MainWindow w)
{
    // Real KoLmafia ids and flags; the inventory classifies them from the catalog, so the flags here
    // only mirror the catalog: hot wing (food, t d), Sir Schlitz (booze), moxie weed (spleen),
    // tamarind gum (potion), seal-clubbing club, Knob Goblin harem veil (hat), action figure body (quest, q), meat paste.
    var items = new (string Id, string Name, int Qty, string[] Flags)[]
    {
        ("471", "hot wing", 12, new[] { "t", "d" }), ("3178", "3vi1 pr0n m4nic0tti", 2, new[] { "t", "d" }),
        ("41", "ice-cold Sir Schlitz", 3, new[] { "t", "d" }), ("682", "a little sump'm sump'm", 2, new[] { "t", "d" }),
        ("14", "moxie weed", 4, new[] { "t", "d" }), ("297", "tamarind-flavored chewing gum", 2, new[] { "t", "d" }),
        ("1", "seal-clubbing club", 1, new[] { "t", "d" }), ("306", "Knob Goblin harem veil", 1, new[] { "t", "d" }),
        ("63", "action figure body", 1, new[] { "q" }), ("25", "meat paste", 340, new[] { "t", "d" })
    };
    var inv = Priv<InventoryViewModel>(w, "_inventory");
    inv.ApplySnapshot(items.Select((i, n) => new DesktopInventoryItem
    {
        ItemId = i.Id, Name = i.Name, Quantity = i.Qty, AccessFlags = i.Flags,
        Uses = new[] { "Use", "Autosell" }, CheapestMallPrice = 100 * (n + 1)
    }).ToList(), DateTimeOffset.Now);
    inv.Organs = new KoLibri.Desktop.OrganState(3, 2, 5);
    inv.SelectedItem = inv.Items.First(i => i.Name == "hot wing");
    inv.ActionResult = "Ate 2 × hot wing; 10 left. " + inv.OrganSummary;
}

static void SeedGear(MainWindow w)
{
    var now = DateTimeOffset.UtcNow;
    var catalog = Priv<KoLmafiaCatalog?>(w, "_catalog");
    var status = new Status("QA Tester", 13, 2_345_678, 87, now)
    {
        Hp = 120, MaxHp = 200, Mp = 85, MaxMp = 150,
        Muscle = new StatValue(210, 150),
        Mysticality = new StatValue(185, 160),
        Moxie = new StatValue(140, 140),
        FamiliarId = 15,
        FamiliarName = "Sparkles",
        FamiliarWeight = 20
    };
    var equipment = new Equipment(new Dictionary<EquipSlot, ItemRef?>
    {
        [EquipSlot.Hat] = new ItemRef(306),
        [EquipSlot.Back] = null,
        [EquipSlot.Shirt] = null,
        [EquipSlot.Weapon] = new ItemRef(1),
        [EquipSlot.OffHand] = null,
        [EquipSlot.Pants] = new ItemRef(305),
        [EquipSlot.Accessory1] = null,
        [EquipSlot.Accessory2] = null,
        [EquipSlot.Accessory3] = null,
        [EquipSlot.Familiar] = null
    }, now);
    var inventory = new Inventory(
    [
        new InventoryItem(new ItemRef(2624), "bat hat", 1),
        new InventoryItem(new ItemRef(194), "Mr. Accessory", 1),
        new InventoryItem(new ItemRef(9345), "amulet coin", 1),
        new InventoryItem(new ItemRef(2385), "annoying pitchfork", 1)
    ], now);

    var equipmentRows = new EquipmentSlotRow[]
    {
        new("Hat", "Knob Goblin harem veil"),
        new("Weapon", "seal-clubbing club"),
        new("Off-hand", "—"),
        new("Back", "—"),
        new("Shirt", "—"),
        new("Pants", "Knob Goblin harem pants"),
        new("Accessory 1", "—"),
        new("Accessory 2", "—"),
        new("Accessory 3", "—"),
        new("Familiar equipment", "—"),
        new("Familiar", "Sparkles · Baby Gravy Fairy (20 lb)")
    };

    var familiars = new OwnedFamiliar[]
    {
        new(15, "Baby Gravy Fairy", "Sparkles", 20, null, null, IsActive: true),
        new(2, "Leprechaun", "Lucky", 18, 849, "Meat detector", IsActive: false),
        new(12, "Blood-Faced Volleyball", "Spike", 15, null, null, IsActive: false)
    };

    var outfits = new AvailableOutfit[]
    {
        new(-1, "Item Farm", IsCustom: true),
        new(-2, "Rollover Adv", IsCustom: true),
        new(4, "Knob Goblin Harem Girl Disguise", IsCustom: false),
        new(9, "Swashbuckling Getup", IsCustom: false)
    };

    ModifierMaximizerResult maxResult;
    if (catalog is not null)
    {
        maxResult = ModifierMaximizer.Maximize(catalog, status, equipment, inventory, ModifierGoal.ItemDrop);
        if (maxResult.Changes.Count == 0)
        {
            maxResult = new ModifierMaximizerResult(
                ModifierGoal.ItemDrop,
                ModifierMaximizer.GoalDisplayName(ModifierGoal.ItemDrop),
                0m, 25m, 25m,
                equipment.Slots,
                equipment.Slots,
                [new MaximizerSlotChange(EquipSlot.Hat, 306, "Knob Goblin harem veil", 2624, "bat hat", 0m, 5m, 5m)],
                [new MaximizerStep(MaximizerStepKind.Equip, EquipSlot.Hat, 2624, "bat hat")]);
        }
    }
    else
    {
        maxResult = new ModifierMaximizerResult(
            ModifierGoal.ItemDrop,
            ModifierMaximizer.GoalDisplayName(ModifierGoal.ItemDrop),
            0m, 5m, 5m,
            equipment.Slots,
            equipment.Slots,
            [new MaximizerSlotChange(EquipSlot.Hat, 306, "Knob Goblin harem veil", 2624, "bat hat", 0m, 5m, 5m)],
            [new MaximizerStep(MaximizerStepKind.Equip, EquipSlot.Hat, 2624, "bat hat")]);
    }

    w.SeedGearForQa(equipmentRows, familiars, outfits, inventory, maxResult);
}

async Task SeedCloverResults(MainWindow w)
{
    var search = w.FindControl<MallSearchView>("MallSearch")!;
    var model = new MallSearchViewModel(new FixtureBackend(FixtureOffers().Select((r, i) => r with { UnitPrice = 25_500 + i * 1_200 }).ToList()));
    model.PurchaseRequest = new AllowAll();
    model.CloverThreshold = () => 27_000;
    search.Attach(model, Priv<LiveMallViewModel>(w, "_mall"));
    await model.SearchCloverAsync();
}

static void SeedDaily(MainWindow w, bool stale)
{
    var daily = Priv<DailyBriefingViewModel>(w, "_daily");
    daily.Steps.Clear();
    if (!stale)
        foreach (var r in new[]
        {
            new DailyStepRow(DailyStepKind.Adventures, "Adventure target", "Knucklebones 1,621 / 100 · target reached", "done", "Plan", true),
            new DailyStepRow(DailyStepKind.LuckyEgg, "Eat Lucky Surprise Egg", "3 in the inventory (item 995)", "open", "Run", true),
            new DailyStepRow(DailyStepKind.FreeRests, "Free rests", "Up to 5 rests; stops at the first rest that costs adventures", "open", "Run", true),
            new DailyStepRow(DailyStepKind.Booze, "Booze", "No booze chosen. Pick them in Settings.", "blocked", "Run", false, "Choose booze in Settings first."),
            new DailyStepRow(DailyStepKind.Spleen, "Spleen", "Fixture spleen item × 1 · spleen 4", "skipped", "Run", false, "Skipped for today."),
            new DailyStepRow(DailyStepKind.CloverCheck, "Clover check", "No 11-leaf clovers in the inventory", "open", "Check", true),
        }) daily.Steps.Add(r);
    daily.Rows.Clear();
    if (!stale)
        foreach (var (surface, action, detail, state) in new[]
        {
            ("Toaster", "Use the cheap toaster", "One free toast per day.", "open"),
            ("VIP Lounge", "Deluxe Mr. Klaw (3x)", "3 of 3 free pulls left.", "open"),
            ("Cargo Shorts", "Empty one pocket", "Pick the first full pocket in this list: 621 (917 Meat), 484 (872 Meat)", "open"),
            ("Cargo #1", "Pocket 4: onyx knight", "1 × 25,000 = 25,000 Meat (Pricegun)", "chosen"),
            ("Cargo #2", "Pocket 621: 917 Meat", "917 × 1 = 917 Meat (fixed Meat)", "candidate"),
            ("Chess set", "Play one game (opt-in)", "Optional. A loss costs 10 adventures.", "skipped"),
        }) daily.Rows.Add(new DailyBriefingRow { Surface = surface, Description = action, Detail = detail, State = state });
    typeof(DailyBriefingViewModel).GetProperty(nameof(DailyBriefingViewModel.SessionStale))!.SetValue(daily, stale);
}

/// <summary>Opens "Combat rules and auto-combat" with a sample farm setup and scrolls <paramref name="anchor"/> to the top.</summary>
async Task SeedSettingsCombat(MainWindow w, string anchor)
{
    w.FindControl<Expander>("SessionLogExpander")!.IsExpanded = false;
    w.FindControl<Expander>("CombatExpander")!.IsExpanded = true;
    var combat = Priv<AutoCombatViewModel>(w, "_autoCombat");
    // Sample values through reflection, so the same QA code also shoots builds without the farm settings.
    foreach (var (name, value) in new (string, object)[]
    {
        ("HealBelowHpPercent", 50), ("HealStepsText", "rest, item:Doc Galaktik's Pungent Unguent"),
        ("UpkeepEffectText", "Polka of Plenty"), ("UpkeepMinTurns", 3), ("UpkeepStepText", "skill:The Polka of Plenty"),
        ("ChoiceOverridesText", "1060:2")
    })
        combat.GetType().GetProperty(name)?.SetValue(combat, value);
    await Pump(400);
    // Builds without the farm card: show the end of the section (abort rules and preview) instead.
    var target = w.FindControl<Control>(anchor) ?? w.FindControl<Control>("CombatAbortHp");
    if (target?.FindAncestorOfType<ScrollViewer>() is { } scroll && target.TranslatePoint(new Avalonia.Point(0, 0), (Visual)scroll.Content!) is { } at)
        scroll.Offset = new Avalonia.Vector(0, Math.Max(0, at.Y - 8));
    await Pump(500);
}

async Task SeedSettingsDaily(MainWindow w)
{
    var view = w.FindControl<ContentControl>("SettingsHost")!.Content as SettingsView;
    if (view?.DataContext is not SettingsViewModel model) return;
    model.Booze.Item = "1234"; model.Booze.Quantity = 2; model.Booze.Add.Execute(null);
    model.Spleen.Item = "5678"; model.Spleen.Add.Execute(null);
    await Pump(300);
    var header = view.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == "Daily");
    w.FindControl<Expander>("SessionLogExpander")!.IsExpanded = false;
    if (header?.FindAncestorOfType<ScrollViewer>() is { } scroll && header.TranslatePoint(new Avalonia.Point(0, 0), (Visual)scroll.Content!) is { } at)
        scroll.Offset = new Avalonia.Vector(0, Math.Max(0, at.Y - 8));
    await Pump(500);
}

async Task SeedMallResults(MainWindow w)
{
    var search = w.FindControl<MallSearchView>("MallSearch")!;
    var model = new MallSearchViewModel(new FixtureBackend(FixtureOffers()));
    model.PurchaseRequest = new AllowAll();
    search.Attach(model, Priv<LiveMallViewModel>(w, "_mall"));
    model.SearchText = "Hot wing";
    await model.SearchAsync();
}

async Task SeedOwnShop(MainWindow w)
{
    var search = w.FindControl<MallSearchView>("MallSearch")!;
    var own = Priv<LiveMallViewModel>(w, "_mall");
    var clover = new MallStoreRow
    {
        ItemId = "10881",
        ItemName = "11-leaf clover",
        Price = 28_500,
        Quantity = 12,
        PurchaseLimit = null,
        PriceText = "28,500 Meat",
        QuantityText = "12 pcs",
        LimitText = "—"
    };
    clover.ApplySuggestion(new RepriceSuggestion(
        10881, "11-leaf clover", 28_500, 12, 26_000, 56226, 8, 1, 26_500, 25_870, RepriceDirection.Down,
        "über dem Konkurrenz-Floor 26000: auf 25870 senken"));

    var limited = new MallStoreRow
    {
        ItemId = "989",
        ItemName = "tiny plastic bitchin' meatcar",
        Price = 17_999,
        Quantity = 73,
        PurchaseLimit = 1,
        PriceText = "17,999 Meat",
        QuantityText = "73 pcs",
        LimitText = "1 / day"
    };
    limited.DraftPriceText = "17500";

    var hoarding = new MallStoreRow
    {
        ItemId = "194",
        ItemName = "Mr. Accessory",
        Price = 999_999_999,
        Quantity = 2,
        PurchaseLimit = null,
        PriceText = "999,999,999 Meat",
        QuantityText = "2 pcs",
        LimitText = "—"
    };
    hoarding.ApplySuggestion(new RepriceSuggestion(
        194, "Mr. Accessory", 999_999_999, 2, 75_000_000, 56226, 4, 1, 76_000_000, null, RepriceDirection.Keep,
        "Hoarding-Schutz (>= 100,000,000 Meat): Preis 999,999,999 wird nicht automatisch gesenkt"));

    own.SeedRowsForQa([clover, limited, hoarding]);
    var expander = search.FindControl<Expander>("OwnShopExpander")!;
    expander.IsExpanded = true;
    await Pump(300);
    if (expander.FindAncestorOfType<ScrollViewer>() is { } scroll && expander.TranslatePoint(new Point(0, 0), (Visual)scroll.Content!) is { } at)
        scroll.Offset = new Vector(0, Math.Max(0, at.Y - 8));
}

/// <summary>Several buys in different states: refused, settled, unclear, sending and two still queued.</summary>
async Task SeedQueuedBuys(MainWindow w)
{
    var search = w.FindControl<MallSearchView>("MallSearch")!;
    var model = new MallSearchViewModel(new FixtureBackend(FixtureOffers()));
    var log = Priv<SessionLogViewModel>(w, "_log");
    var ledger = new MallSpendLedger();
    var queue = new MallBuyQueue("Mallbot", ledger, log, a => Avalonia.Threading.Dispatcher.UIThread.Post(a),
        verifyDelay: TimeSpan.FromMilliseconds(50), batchWait: TimeSpan.FromMilliseconds(50));
    model.PurchaseRequest = new MallPurchaseCoordinator("Mallbot", _ => Task.FromResult<DesktopMallPurchaseService?>(null),
        null!, log, ledger, queue: queue);
    search.Attach(model, Priv<LiveMallViewModel>(w, "_mall"));
    model.SearchText = "Hot wing";
    await model.SearchAsync();
    var options = new DesktopMallPurchaseOptions { MaxDailySpend = 500_000, MaxMeatPerPurchase = 250_000, MaxQuantityPerPurchase = 10 };
    var engine = new QaEngine();
    var rows = FixtureOffers();
    MallBuyOrder O(int i, int qty) => new(rows[i].ItemId, rows[i].ItemName, rows[i].ShopId, rows[i].ShopName, rows[i].UnitPrice, qty);
    queue.Enqueue(O(0, 1), engine, options);   // refused by KoL
    queue.Enqueue(O(1, 2), engine, options);   // delivered
    queue.Enqueue(O(2, 1), engine, options);   // never shows up: unclear
    queue.Enqueue(O(0, 3), engine, options);   // blocks: sending
    queue.Enqueue(O(1, 1), engine, options);   // queued
    queue.Enqueue(O(2, 2), engine, options);   // queued
    model.RefreshUnclear();
}

sealed class QaEngine : IMallBuyEngine
{
    private readonly Dictionary<string, int> _items = new();
    private int _sends;
    public Task<MallAccountReading> ReadAccountAsync(CancellationToken ct)
        => Task.FromResult(new MallAccountReading(1_000_000, new Dictionary<string, int>(_items), true));
    public async Task<DesktopMallPurchaseResult> SendAsync(MallBuyOrder order, CancellationToken ct)
    {
        var n = Interlocked.Increment(ref _sends);
        if (n == 1)
            return new DesktopMallPurchaseResult { Status = DesktopMallPurchaseStatus.Rejected, Message = "The shop no longer has the item at that price (sold or repriced)." };
        if (n == 4) await Task.Delay(Timeout.Infinite, ct);
        if (n == 2) _items[order.ItemId] = _items.GetValueOrDefault(order.ItemId) + order.Quantity;
        return new DesktopMallPurchaseResult { Status = DesktopMallPurchaseStatus.Sent, Confirmed = true, UnitPrice = order.ShownUnitPrice, Message = "ok" };
    }

    public async Task<DesktopMallPurchaseResult> SendAsync(MallBuyOrder order,
        Func<CancellationToken, ValueTask<GuardDecision>> beforeEachSend, CancellationToken ct)
    {
        var decision = await beforeEachSend(ct);
        return decision.Allowed ? await SendAsync(order, ct) : new DesktopMallPurchaseResult
        {
            Status = DesktopMallPurchaseStatus.NotSent,
            Message = decision.Reason ?? "Blocked before send."
        };
    }
}

sealed class AllowAll : IMallPurchaseRequest
{
    public bool CanRequest(MallOfferRow offer) => true;
    public Task RequestAsync(MallOfferRow offer, CancellationToken ct) => Task.CompletedTask;
}

sealed class FixtureBackend(List<MallOfferRow> rows) : IMallSearchBackend
{
    public Task<global::KoLibri.MallSearchResult> SearchAsync(string term, bool forceRefresh, CancellationToken ct)
    {
        var listings = rows.Select(r => new MallListing(int.Parse(r.ShopId), r.ShopName, 471, r.UnitPrice, r.Stock ?? 0, r.DailyLimit)
        { QuantityKnown = r.Stock is not null, LimitKnown = r.LimitKind != MallLimitKind.Unknown }).ToList();
        return Task.FromResult(new global::KoLibri.MallSearchResult(term,
            [new MallOffers(471, "Hot wing", listings, DateTimeOffset.Now)], DateTimeOffset.Now));
    }
    public Task<PricegunInfo> LoadPricegunAsync(string itemId, CancellationToken ct)
        => Task.FromResult(new PricegunInfo(1300, DateTimeOffset.Now, false));
}

/// <summary>Offline guard for the screenshots: every request fails before it leaves the process.</summary>
sealed class NoNetwork : HttpMessageHandler
{
    private int _browserLoads;
    public bool ServeBrowser { get; set; }
    public int BrowserLoads => Volatile.Read(ref _browserLoads);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath;
        if (ServeBrowser && request.Method == HttpMethod.Get && path is "/game.php" or "/main.php" or "/charpane.php" or "/adventure.php" or "/campground.php" or "/inventory.php")
        {
            if (path == "/game.php") Interlocked.Increment(ref _browserLoads);
            var html = path == "/game.php"
                ? """<html><frameset cols="200,*"><frame name="charpane" src="/charpane.php"><frame name="mainpane" src="/main.php"></frameset></html>"""
                : $"<html><body>Offline browser fixture ({path})</body></html>";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(html, System.Text.Encoding.UTF8, "text/html")
            });
        }
        throw new HttpRequestException("UiQa is offline; no request leaves the process.");
    }
}
