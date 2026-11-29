using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KoLibri.Desktop;
using Xunit;

namespace KoLibri.Tests.Desktop;

public sealed partial class DesktopDailyControlsTests
{
    [X11Fact]
    public Task Sidebar_sign_in_tracks_authentication_for_the_adventure_window()
        => RunOnAvaloniaAsync(CheckSidebarAuthAsync);

    [X11Fact]
    public Task Cancel_end_run_and_close_interrupt_the_final_adventure_or_character_status_read()
        => RunOnAvaloniaAsync(CheckFinalStatusCancellationAsync);

    private static async Task CheckSidebarAuthAsync()
    {
        using var root = new TemporarySidebarDirectory();
        var kol = new FakeKol();
        var handler = new SidebarStatusHandler(kol) { StatusResponse = StatusTimeout };
        var (window, accounts) = SidebarWindow(handler, root.Path);
        await using var accountLease = accounts;
        try
        {
            var signIn = window.FindControl<Button>("SignInButton")!;
            var message = window.FindControl<TextBlock>("SidebarMessage")!;
            var host = (IShellHost)window;

            // A saved cookie has yet to be confirmed when the first read times out.
            await WaitForSidebarAsync(() => message.Text == "The request was cancelled.");
            Assert.True(signIn.IsVisible);
            await host.NavigateToAsync("Communication");

            async Task ConfirmAsync()
            {
                handler.StatusResponse = null;
                await host.RefreshStatusAsync(forceRefresh: true);
                Assert.Equal("Tester", window.FindControl<TextBlock>("SidebarName")!.Text);
                Assert.False(signIn.IsVisible);
            }

            await ConfirmAsync();
            handler.StatusResponse = StatusTimeout;
            await host.RefreshStatusAsync(forceRefresh: true);
            Assert.True(message.IsVisible);
            Assert.False(signIn.IsVisible);

            handler.StatusResponse = () => FakeKol.Html("", HttpStatusCode.NotFound);
            await host.RefreshStatusAsync(forceRefresh: true);
            Assert.True(signIn.IsVisible);

            foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
            {
                await ConfirmAsync();
                handler.StatusResponse = () => FakeKol.Html("", status);
                await host.RefreshStatusAsync(forceRefresh: true);
                Assert.True(signIn.IsVisible);

                // An ordinary refresh must also see the rejection, even though the cache was just filled.
                await host.RefreshStatusAsync(forceRefresh: false);
                Assert.True(signIn.IsVisible);
            }

            await ConfirmAsync();
            handler.StatusResponse = () => FakeKol.Redirect("login.php");
            await host.RefreshStatusAsync(forceRefresh: true);
            Assert.True(signIn.IsVisible);
            Assert.Contains("session has expired", message.Text);
            Assert.Equal(0, kol.Count("POST", "login.php"));
        }
        finally { window.Close(); }
    }

    private static async Task CheckFinalStatusCancellationAsync()
    {
        using var root = new TemporarySidebarDirectory();
        var kol = new FakeKol().On("POST campground.php", "You rest in your tent.")
            .On("POST adventure.php", AdventureKit.ChoiceDone);
        var handler = new SidebarStatusHandler(kol);
        EncounterBrowserPane? pane = null;
        var (window, accounts) = SidebarWindow(handler, root.Path,
            (desktopAccounts, report) => pane = new EncounterBrowserPane(desktopAccounts, report));
        await using var accountLease = accounts;
        try
        {
            await WaitForSidebarAsync(() => window.FindControl<TextBlock>("SidebarName")!.Text == "Tester");
            var cancel = window.FindControl<Button>("CancelRefreshButton")!;
            var roles = window.FindControl<ComboBox>("AccountRoleSelector")!;
            var status = window.FindControl<TextBlock>("StatusText")!;
            var restRead = new BlockedStatus();
            EventHandler<AvaloniaPropertyChangedEventArgs> afterRest = (_, args) =>
            {
                if (args.Property == TextBlock.TextProperty && status.Text?.StartsWith("Rest confirmed:", StringComparison.Ordinal) == true)
                    handler.NextBlock = restRead;
            };
            status.PropertyChanged += afterRest;
            window.RestCharacterClick(null, new RoutedEventArgs());
            await Task.WhenAny(restRead.Reached.Task, Task.Delay(TimeSpan.FromSeconds(20)));
            Assert.True(restRead.Reached.Task.IsCompleted, $"The final status read did not start. Status text was '{status.Text}'.");
            status.PropertyChanged -= afterRest;
            Assert.Equal(1, kol.Count("POST", "campground.php"));
            Assert.True(cancel.IsVisible);
            Assert.False(roles.IsEnabled);
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await restRead.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForSidebarAsync(() => !cancel.IsVisible && roles.IsEnabled, timeoutSeconds: 3);
            Assert.Equal("Character pane refresh cancelled.", status.Text);

            var encounter = Assert.IsType<EncounterBrowserPane>(pane);
            var location = Assert.Single(encounter.Browser!.Locations, row => row.Snarfblat == 543);
            var refresh = encounter.RefreshSidebarAfterOperationAsync!;
            var end = window.FindControl<Button>("EncounterEndButton")!;
            var changes = 0;
            encounter.OperationChanged += () => changes++;

            foreach (var close in new[] { false, true })
            {
                var finalRead = new BlockedStatus();
                encounter.RefreshSidebarAfterOperationAsync = token =>
                {
                    handler.NextBlock = finalRead;
                    return refresh(token);
                };
                encounter.ApplyApprovalToken("fixture");
                var operation = encounter.StartAdventureAsync(location).AsTask();
                await finalRead.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.True(encounter.IsOperating);
                Assert.Equal(close ? 2 : 1, kol.Count("POST", "adventure.php"));
                var before = changes;

                if (close) window.Close(); // The real closing handler disposes the encounter pane.
                else
                {
                    Assert.True(end.IsEnabled);
                    end.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }

                await finalRead.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await operation.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.False(encounter.IsOperating);
                Assert.Equal(before + (close ? 0 : 1), changes);
                if (!close) Assert.False(end.IsEnabled);
            }
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    private static (MainWindow Window, DesktopAccounts Accounts) SidebarWindow(SidebarStatusHandler handler, string root,
        Func<DesktopAccounts, Action<string>, EncounterBrowserPane>? createPane = null)
    {
        var settings = new DesktopSettingsStore(Path.Combine(root, "settings.json"));
        settings.Save(new DesktopSettings { DefaultAccount = "Main", ReloginAutomatically = false });
        var accounts = new DesktopAccounts(new KolibriOptions
        {
            HttpHandler = handler,
            AccountStore = DesktopKit.Store(AccountRole.Main),
            StateDirectory = root,
            DataDirectory = AdventureKit.CatalogDirectory,
            AutoReconnect = () => false,
            DisableLimiterForTests = true
        });
        var window = new MainWindow(createPane is null ? null : report => createPane(accounts, report), root, accounts, settings);
        window.Show();
        return (window, accounts);
    }

    private static HttpResponseMessage StatusTimeout() => throw new TaskCanceledException("Status timed out.", new TimeoutException());

    private static async Task WaitForSidebarAsync(Func<bool> condition, int timeoutSeconds = 15)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private sealed class BlockedStatus
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class TemporarySidebarDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("kolibri-sidebar-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class SidebarStatusHandler(FakeKol kol) : DelegatingHandler(kol)
    {
        public volatile Func<HttpResponseMessage>? StatusResponse;
        public BlockedStatus? NextBlock;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri is { AbsolutePath: "/api.php" } uri
                && System.Web.HttpUtility.ParseQueryString(uri.Query)["what"] == "status")
            {
                if (Interlocked.Exchange(ref NextBlock, null) is { } block)
                {
                    block.Reached.SetResult();
                    try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        block.Cancelled.SetResult();
                        throw;
                    }
                }
                if (StatusResponse is { } respond) return respond();
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
