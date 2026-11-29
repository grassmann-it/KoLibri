using KoLibri.Desktop;
using KoLibri.Extras;
using Xunit;

namespace KoLibri.Tests.Desktop;

public sealed class DesktopMoodTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-desktop-mood-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_state, recursive: true); } catch { }
    }

    private static KoLmafiaCatalog LoadCatalog() => new MafiaDataLoader().Load(AdventureKit.CatalogDirectory);

    [Fact]
    public void MoodEditor_saves_rejects_rest_and_switches_accounts_on_role_change()
    {
        var catalog = LoadCatalog();
        var vm = new MoodEditorViewModel(_state, catalog);
        vm.LoadForRole(AccountRole.Main);
        Assert.Empty(vm.Rows);

        vm.AddRow("Polka of Plenty", 5, "rest");
        Assert.False(vm.Save());
        Assert.True(vm.HasError);
        Assert.Contains("Resting is not allowed", vm.StatusMessage);

        vm.Rows[0].StepText = "skill:The Polka of Plenty";
        Assert.True(vm.Save());
        Assert.False(vm.HasError);

        // Switching to Mallbot loads an isolated moods.json
        vm.LoadForRole(AccountRole.Mallbot);
        Assert.Empty(vm.Rows);
        vm.AddRow("Empathy", 10, "cast Empathy of the Newt");
        Assert.True(vm.Save());

        // Switching back to Main restores Main's mood
        vm.LoadForRole(AccountRole.Main);
        Assert.Single(vm.Rows);
        Assert.Equal("Polka of Plenty", vm.Rows[0].EffectText);
        Assert.Equal("5", vm.Rows[0].MinTurnsText);

        // Switching to Mallbot again restores Mallbot's mood
        vm.LoadForRole(AccountRole.Mallbot);
        Assert.Single(vm.Rows);
        Assert.Equal("Empathy", vm.Rows[0].EffectText);
        Assert.Equal("10", vm.Rows[0].MinTurnsText);
    }

    [Fact]
    public void MoodEditor_Preview_evaluates_offline_against_cached_status_and_inventory()
    {
        var catalog = LoadCatalog();
        var vm = new MoodEditorViewModel(_state, catalog);
        vm.LoadForRole(AccountRole.Main);
        vm.AddRow("Polka of Plenty", 5, "skill:The Polka of Plenty");
        vm.AddRow("Empathy", 5, "cast Empathy of the Newt");

        var noStatus = vm.Preview(null, null);
        Assert.NotNull(noStatus);
        Assert.Empty(noStatus!);
        Assert.Contains("No cached character status", vm.StatusMessage);

        var status = new Status("Tester", 10, 1000, 50, DateTimeOffset.UtcNow)
        {
            Hp = 100, MaxHp = 100, Mp = 5, MaxMp = 50,
            Effects = [new ActiveEffect(63, "Polka of Plenty", 12)]
        };
        var previews = vm.Preview(status, null);
        Assert.NotNull(previews);
        Assert.Equal(2, previews!.Count);
        Assert.Equal("ok", previews[0].Verdict);
        Assert.Equal("no-mp", previews[1].Verdict);
        Assert.Equal("ok (12t)", vm.Rows[0].PreviewStatus);
        Assert.Equal("no MP (0t)", vm.Rows[1].PreviewStatus);
    }

    [Fact]
    public void MoodEditor_preserves_load_error_until_file_repaired_and_never_starts_unbuffed()
    {
        var catalog = LoadCatalog();
        var store = MoodStore.ForAccount(_state, "main");
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, "{corrupt json");

        var vm = new MoodEditorViewModel(_state, catalog);
        vm.LoadForRole(AccountRole.Main);
        Assert.True(vm.HasLoadError);
        Assert.True(vm.HasError);
        Assert.Contains("invalid JSON", vm.StatusMessage);

        // Preview must NOT overwrite the load error with "Mood is empty"
        var status = new Status("Tester", 10, 1000, 50, DateTimeOffset.UtcNow) { Hp = 100, MaxHp = 100, Mp = 50, MaxMp = 50 };
        Assert.Null(vm.Preview(status, null));
        Assert.True(vm.HasLoadError);
        Assert.DoesNotContain("Mood is empty", vm.StatusMessage);
        Assert.Contains("invalid JSON", vm.StatusMessage);

        // Adding a row does NOT clear HasLoadError while moods.json on disk is still corrupt -> Maintain mood refuses!
        vm.AddRow("Polka of Plenty", 5, "skill:The Polka of Plenty");
        Assert.True(vm.HasLoadError);
        Assert.False(vm.TryBuildProfile(out _, out var buildErr));
        Assert.Contains("invalid JSON", buildErr);
        Assert.False(vm.Save()); // MoodStore never overwrites a corrupt file

        // Once the corrupt file is removed/repaired, Save succeeds and clears HasLoadError
        File.Delete(store.FilePath);
        Assert.True(vm.Save());
        Assert.False(vm.HasLoadError);
        Assert.False(vm.HasError);
        Assert.True(vm.TryBuildProfile(out var built, out _));
        Assert.Single(built!.Entries);
    }

    [Fact]
    public void MoodEditor_disambiguates_effect_597_on_load_and_validates_Name_plus_Id_on_save_and_preview()
    {
        var catalog = LoadCatalog();
        var store = MoodStore.ForAccount(_state, "main");
        store.Save(new MoodProfile("default",
            [new MoodEntry(597, "A Little Bit Evil", 10, MoodStepKind.UseItem, 231, 1)]));

        var vm = new MoodEditorViewModel(_state, catalog);
        vm.LoadForRole(AccountRole.Main);
        Assert.Single(vm.Rows);
        Assert.Equal("A Little Bit Evil (#597)", vm.Rows[0].EffectText);
        Assert.Equal(597, vm.Rows[0].LoadedEffectId);

        // Unchanged Preview, TryBuildProfile, and Save preserve EffectId == 597 and EffectName == "A Little Bit Evil"
        var status = new Status("Tester", 10, 1000, 50, DateTimeOffset.UtcNow)
        {
            Hp = 100, MaxHp = 100, Mp = 50, MaxMp = 50,
            Effects = [new ActiveEffect(597, "A Little Bit Evil", 12)]
        };
        var previews = vm.Preview(status, null);
        Assert.NotNull(previews);
        Assert.Equal("ok", previews!.Single().Verdict);
        Assert.True(vm.Save());
        var reloaded = store.GetProfile("default").Entries.Single();
        Assert.Equal(597, reloaded.EffectId);
        Assert.Equal("A Little Bit Evil", reloaded.EffectName);

        // Mismatched Name + (#ID) is rejected!
        vm.Rows[0].EffectText = "Polka of Plenty (#597)";
        Assert.False(vm.TryBuildProfile(out _, out var mismatchErr));
        Assert.Contains("does not match effect #597", mismatchErr);
    }

    [Fact]
    public async Task Desktop_mutual_locks_block_adventure_during_mood_apply_and_open_choice_and_cancel_logs_no_error()
    {
        // 1. Adventure start buttons are blocked while _moodApplying is true
        var loc = AdventureKit.Browser().Locations.First(l => l.Snarfblat > 0);
        var startProblem = MainWindow.ResolveStartProblem(
            loc, loginProblem: null, hasPane: true, isIdle: true, hasActiveSession: false, isMoodApplying: true);
        Assert.NotNull(startProblem);
        Assert.Contains("mood apply", startProblem, StringComparison.OrdinalIgnoreCase);

        // 2. Mood apply is blocked when an open choice is shown in Decisions even with RunId == null
        var tokenDir = Path.Combine(_state, "tokens");
        var kol = new FakeKol();
        await using var client = KolibriClient.Create(new KolibriOptions
        {
            HttpHandler = kol,
            AccountStore = MemoryAccountStore.WithMain(),
            StateDirectory = _state,
            DataDirectory = AdventureKit.CatalogDirectory,
            DisableLimiterForTests = true
        });
        await using var kolSession = await client.OpenAsync("main");
        var encounterSession = new EncounterBrowserSessionViewModel(
            (_, _) => Task.FromResult<KolibriSession?>(kolSession),
            new ApprovalTokenStore(Path.Combine(tokenDir, "main.json")),
            AccountRole.Main);
        Assert.False(encounterSession.IsSessionActive); // RunId is null!

        encounterSession.Decisions.Show(new NeedsDecisionInfo
        {
            RunId = string.Empty,
            ChoiceId = "1003",
            Title = "Open Choice Outside Run",
            Options = [new ChoiceOptionInfo(1, "Leave")]
        });
        Assert.True(encounterSession.Decisions.IsVisible);

        var applyProblem = MainWindow.ResolveMoodApplyProblem(
            loginProblem: null, isIdle: true, session: encounterSession, isMoodApplying: false);
        Assert.Equal("Resolve the open encounter before applying mood.", applyProblem);

        // 3. CancelMoodApply (localCancelToken cancelled on role switch / re-login) does NOT throw or log an error
        var log = new SessionLogViewModel(post: a => a());
        var catalog = LoadCatalog();
        var editor = new MoodEditorViewModel(_state, catalog, client.Data);
        using var busyCts = new CancellationTokenSource();
        using var localCts = new CancellationTokenSource();

        var castEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var profile = new MoodProfile("default", [new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006)]);
        var applyTask = Task.Run(async () =>
        {
            try
            {
                await MainWindow.RunMoodApplyBodyAsync(
                    AccountRole.Main,
                    () => AccountRole.Mallbot, // simulated role switch
                    profile,
                    busyCts.Token,
                    localCts.Token,
                    async token =>
                    {
                        castEntered.TrySetResult();
                        await Task.Delay(Timeout.Infinite, token);
                        return kolSession;
                    },
                    editor,
                    _ => { });
            }
            catch (Exception ex)
            {
                log.Error($"Applying mood failed: {ex.Message}");
            }
        });

        await castEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        localCts.Cancel();
        await applyTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, log.ErrorCount);
    }
}
