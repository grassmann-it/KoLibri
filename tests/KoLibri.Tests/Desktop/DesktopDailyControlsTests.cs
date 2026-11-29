using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using KoLibri.Daily;
using KoLibri.Desktop;
using Xunit;

namespace KoLibri.Tests.Desktop;

public sealed partial class DesktopDailyControlsTests
{
    private static readonly Lazy<Task> AvaloniaReady = new(StartAvalonia);

    private sealed class X11Fact : FactAttribute
    {
        public X11Fact()
        {
            if (Environment.GetEnvironmentVariable("KOLIBRI_RUN_X11_REPLAY") != "1")
                Skip = "Run under Xvfb with KOLIBRI_RUN_X11_REPLAY=1.";
        }
    }

    [X11Fact]
    public Task Daily_controls_validate_cargo_autosave_and_adventure_buttons_follow_the_selected_session()
        => RunOnAvaloniaAsync(CheckAsync);

    [X11Fact]
    public Task Daily_chess_and_cargo_controls_replan_the_loaded_briefing_without_http()
        => RunOnAvaloniaAsync(CheckDailyItemReplanAsync);

    private static async Task RunOnAvaloniaAsync(Func<Task> check)
    {
        await AvaloniaReady.Value.WaitAsync(TimeSpan.FromSeconds(20));
        await Dispatcher.UIThread.InvokeAsync(check).WaitAsync(TimeSpan.FromMinutes(2));
    }

    private static Task StartAvalonia()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            try
            {
                AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
                Dispatcher.UIThread.Post(completion.SetResult);
                Dispatcher.UIThread.MainLoop(CancellationToken.None);
            }
            catch (Exception exception) { completion.TrySetException(exception); }
        }) { IsBackground = true };
        uiThread.Start();
        return completion.Task;
    }

    private static async Task CheckDailyItemReplanAsync()
    {
        using var root = new TemporarySidebarDirectory();
        CargoPocketState.Save(Path.Combine(root.Path, "cargo-pockets.json"), "main", KolDay.Of(DateTimeOffset.UtcNow),
            new HashSet<int> { 621 }); // This pocket holds a fixed amount of Meat.
        var kol = new FakeKol { StatusAdventures = DailyItems.ChessAdventuresNeeded }
            .On("GET api.php?what=inventory", $$"""
                {"{{DailyItems.Ids.CargoCultistShorts}}":1,"{{DailyItems.Ids.FancyChessSet}}":1,"{{DailyRun.Ids.WorthlessTrinket}}":1}
                """);
        var handler = new SidebarStatusHandler(kol);
        var (window, accounts) = SidebarWindow(handler, root.Path);
        await using var accountLease = accounts;
        try
        {
            await WaitForSidebarAsync(() => window.FindControl<TextBlock>("SidebarName")!.Text == "Tester");
            await ((IShellHost)window).NavigateToAsync("Daily");
            var list = window.FindControl<ListBox>("DailyRows")!;
            IEnumerable<DailyBriefingRow> Rows() => list.ItemsSource!.Cast<DailyBriefingRow>();
            DailyBriefingRow Row(string surface) => Assert.Single(Rows(), row => row.Surface == surface);
            static bool IsRanking(DailyBriefingRow row) => row.Surface == "Cargo value" || row.Surface.StartsWith("Cargo #", StringComparison.Ordinal);
            var cargo = window.FindControl<ComboBox>("DailyCargoMode")!;
            var summary = window.FindControl<TextBlock>("DailySummaryText")!;
            Assert.Equal(0, cargo.SelectedIndex); // By value
            Assert.Equal("skipped", Row("Chess set").State);
            Assert.Equal("open", Row("Cargo Shorts").State);
            Assert.Contains(Rows(), row => row.State == "chosen" && row.Description.StartsWith("Pocket 621:", StringComparison.Ordinal));
            Assert.StartsWith("1 open", summary.Text);
            var requests = kol.Requests.Count;
            var statusRequests = Volatile.Read(ref handler.StatusRequests);

            window.FindControl<CheckBox>("DailyPlayChess")!.IsChecked = true;
            Assert.Equal("open", Row("Chess set").State);
            Assert.StartsWith("2 open", summary.Text);
            cargo.SelectedIndex = 2; // Off
            Assert.Equal("skipped", Row("Cargo Shorts").State);
            Assert.DoesNotContain(Rows(), IsRanking);
            Assert.StartsWith("1 open", summary.Text);
            window.FindControl<NumericUpDown>("DailyHermitClovers")!.Value = 1;
            Assert.Equal("open", Row("Hermit").State);
            Assert.Equal("open", Row("Chess set").State);
            Assert.DoesNotContain(Rows(), IsRanking);
            Assert.StartsWith("2 open", summary.Text);
            Assert.Equal(requests, kol.Requests.Count);
            Assert.Equal(statusRequests, Volatile.Read(ref handler.StatusRequests));
        }
        finally { window.Close(); }
    }

    private static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("kolibri-daily-controls-");
        try
        {
            var kol = new FakeKol().On("GET api.php?what=inventory", """{"43":1}""");
            var accountsStore = DesktopKit.Store(AccountRole.Main);
            var expired = DesktopKit.Store(AccountRole.Mallbot, expired: true);
            await accountsStore.SaveAsync(expired.Records["mallbot"], default);
            var accounts = DesktopKit.Accounts(kol, accountsStore, autoReconnect: () => false);
            var settings = new DesktopSettingsStore(Path.Combine(root.FullName, "s.json"));
            settings.Save(new DesktopSettings { DefaultAccount = "Main", ReloginAutomatically = false });
            var window = new MainWindow(null, root.FullName, accounts, settings);
            window.Show();
            try
            {
                window.FindControl<Button>("NavDaily")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var hermit = window.FindControl<NumericUpDown>("DailyHermitClovers")!;
                var topUp = window.FindControl<CheckBox>("DailyBaconTopUp")!;
                var price = window.FindControl<NumericUpDown>("DailyBaconMaxPrice")!;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!hermit.IsEffectivelyVisible) await Task.Delay(20, timeout.Token);

                Assert.Equal(0, hermit.Value);
                Assert.True(topUp.IsChecked == false);
                Assert.Equal(1500, price.Value);
                Assert.True(topUp.IsEffectivelyVisible && price.IsEffectivelyVisible);
                Assert.True(window.FindControl<Button>("DailyRunButton")!.IsEffectivelyVisible);

                var briefing = window.FindControl<ListBox>("DailyRows")!;
                DailyBriefingRow? Row(string surface) => briefing.ItemsSource?.Cast<DailyBriefingRow>().SingleOrDefault(row => row.Surface == surface);
                await WaitUntil(() => Row("Hermit")?.State == "skipped");
                Assert.Equal("skipped", Row("Internet Meme Shop")?.State);
                var requests = kol.Requests.Count;
                hermit.Value = 1;
                topUp.IsChecked = true;
                Assert.Equal("open", Row("Hermit")?.State);
                Assert.Equal("open", Row("Internet Meme Shop")?.State);
                hermit.Value = 0;
                topUp.IsChecked = false;
                Assert.Equal("skipped", Row("Hermit")?.State);
                Assert.Equal("skipped", Row("Internet Meme Shop")?.State);
                Assert.Equal(requests, kol.Requests.Count);

                var mode = window.FindControl<ComboBox>("DailyCargoMode")!;
                var pockets = window.FindControl<TextBox>("DailyCargoPockets")!;
                var error = window.FindControl<TextBlock>("DailyItemError")!;
                mode.SelectedIndex = 1;
                pockets.Text = "621,484";
                await WaitUntil(() => settings.Load().DailyCargoPockets == "621,484" && !error.IsVisible);
                pockets.Text = "abc";
                await WaitUntil(() => error.IsVisible && error.Text?.Contains("valid pocket numbers") == true);
                Assert.Equal("621,484", settings.Load().DailyCargoPockets);
                mode.SelectedIndex = 0;
                await WaitUntil(() => settings.Load().DailyCargoMode == "auto" && !error.IsVisible);
                Assert.Equal("621,484", settings.Load().DailyCargoPockets);
                mode.SelectedIndex = 1;
                pockets.Text = "484";
                await WaitUntil(() => settings.Load().DailyCargoPockets == "484" && !error.IsVisible);
                Assert.Equal("list", settings.Load().DailyCargoMode);

                window.FindControl<Button>("NavAdventure")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var adventure = window.FindControl<AdventuresView>("AdventurePanel")!;
                var once = window.FindControl<Button>("EncounterStartButton")!;
                var batch = window.FindControl<Button>("EncounterBatchStart")!;
                Assert.True(adventure.Picker!.Select("adventure=439:The Skeleton Store"));
                await WaitUntil(() => once.IsEffectivelyVisible && once.IsEnabled && batch.IsEnabled);
                var turns = window.FindControl<NumericUpDown>("EncounterBatchTurns")!;
                var label = window.FindControl<TextBlock>("EncounterBatchStartLabel")!;
                Assert.Equal(100, turns.Value);
                Assert.Equal("Run 100 turns at The Skeleton Store", label.Text);
                turns.Value = 7;
                Assert.Equal("Run 7 turns at The Skeleton Store", label.Text);
                turns.Text = "";
                Assert.False(batch.IsEnabled);
                Assert.True(once.IsEnabled);
                turns.Text = "9";
                Assert.True(batch.IsEnabled);
                Assert.Equal("Run 9 turns at The Skeleton Store", label.Text);
                Assert.True(adventure.Picker.Select("clan_gym=MUSCLE:Pump Up Muscle"));
                Assert.Contains("special route", ToolTip.GetTip(batch)?.ToString());
                Assert.False(once.IsEnabled);
                Assert.True(adventure.Picker.Select("adventure=439:The Skeleton Store"));

                var role = window.FindControl<ComboBox>("AccountRoleSelector")!;
                role.SelectedIndex = 1;
                await WaitUntil(() => ToolTip.GetTip(once)?.ToString()?.Contains("expired") == true);
                Assert.False(once.IsEnabled);
                Assert.False(batch.IsEnabled);

                role.SelectedIndex = 0;
                Assert.True(adventure.Picker.Select("adventure=439:The Skeleton Store"));
                await WaitUntil(() => once.IsEnabled && batch.IsEnabled);
                await accounts.LogoutAsync(AccountRole.Main);
                await WaitUntil(() => ToolTip.GetTip(batch)?.ToString()?.Contains("Sign in as Main") == true);
                Assert.False(once.IsEnabled);
                Assert.False(batch.IsEnabled);
                Assert.Equal(0, kol.Count("GET", "adventure.php"));

                async Task WaitUntil(Func<bool> condition)
                {
                    while (!condition()) await Task.Delay(20, timeout.Token);
                }
            }
            finally { window.Close(); }
        }
        finally { root.Delete(recursive: true); }
    }
}
