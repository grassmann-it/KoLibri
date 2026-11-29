using KoLibri.Extras;
using Xunit;

namespace KoLibri.Tests;

public sealed class MoodsTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-moods-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_state, recursive: true); } catch { }
    }

    private static string RepoData()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "external", "kolmafia-data");
            if (File.Exists(Path.Combine(path, "skills.jsonl"))) return path;
        }
        throw new InvalidOperationException("external/kolmafia-data not found");
    }

    private KolibriClient CreateClient(FakeKol kol, IAccountStore? store = null)
        => KolibriClient.Create(new KolibriOptions
        {
            HttpHandler = kol,
            AccountStore = store ?? MemoryAccountStore.WithMain(),
            StateDirectory = _state,
            DataDirectory = RepoData(),
            DisableLimiterForTests = true
        });

    // ------------------------------------------------------------------ MoodStore

    [Fact]
    public void MoodStore_round_trips_atomically_and_isolates_accounts()
    {
        var main = MoodStore.ForAccount(_state, "main");
        var mallbot = MoodStore.ForAccount(_state, "mallbot");
        Assert.NotEqual(main.FilePath, mallbot.FilePath);
        Assert.Empty(main.GetProfile("default").Entries);

        var profile = new MoodProfile("default",
        [
            new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006, 1),
            new MoodEntry(50, "Empathy", 10, MoodStepKind.Cast, 2009, 2)
        ]);
        main.Save(profile);

        Assert.True(File.Exists(main.FilePath));
        Assert.False(File.Exists(main.FilePath + ".tmp"));
        Assert.Empty(mallbot.GetProfile("default").Entries);

        var loaded = main.GetProfile("default");
        Assert.Equal("default", loaded.Name);
        Assert.Equal(2, loaded.Entries.Count);
        Assert.Equal(63, loaded.Entries[0].EffectId);
        Assert.Equal(2, loaded.Entries[1].Times);

        Assert.True(main.Remove("default", 63));
        Assert.Single(main.GetProfile("default").Entries);
        Assert.False(main.Remove("default", 63));

        Assert.True(main.Clear("default"));
        Assert.Empty(main.GetProfile("default").Entries);
        Assert.False(main.Clear("default"));
    }

    [Fact]
    public void MoodStore_corrupt_json_throws_MoodStoreException_and_never_overwrites()
    {
        var store = MoodStore.ForAccount(_state, "main");
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        const string corrupt = "{not valid json!!!";
        File.WriteAllText(store.FilePath, corrupt);

        Assert.Throws<MoodStoreException>(() => store.Load());
        Assert.Throws<MoodStoreException>(() => store.GetProfile("default"));
        Assert.Throws<MoodStoreException>(() => store.Save(new MoodProfile("default", [new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006)])));
        Assert.Throws<MoodStoreException>(() => store.Remove("default", 63));
        Assert.Throws<MoodStoreException>(() => store.Clear("default"));

        Assert.Equal(corrupt, File.ReadAllText(store.FilePath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("Main")]
    [InlineData("has space")]
    [InlineData("a_very_long_identifier_over_32_characters")]
    public void MoodStore_rejects_invalid_account_and_profile_identifiers(string bad)
    {
        Assert.Throws<ArgumentException>(() => MoodStore.ForAccount(_state, bad));
        var store = MoodStore.ForAccount(_state, "main");
        Assert.Throws<ArgumentException>(() => store.GetProfile(bad));
        Assert.Throws<ArgumentException>(() => store.Save(new MoodProfile(bad, Array.Empty<MoodEntry>())));
    }

    // ------------------------------------------------------------------ MoodCompiler

    [Fact]
    public async Task MoodCompiler_casts_or_uses_below_min_and_skips_at_or_above_min_including_zero_id_name_match()
    {
        await using var client = CreateClient(new FakeKol());
        var profile = new MoodProfile("default",
        [
            new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006, 1),
            new MoodEntry(999, "Custom Buff", 4, MoodStepKind.UseItem, 231, 1)
        ]);
        var policy = MoodCompiler.ToRecoveryPolicy(profile, client.Data);

        // Missing Polka -> Cast 6006
        var lowStatus = new Status("Tester", 10, 1000, 50, DateTimeOffset.UtcNow) { Hp = 100, MaxHp = 100, Mp = 50, MaxMp = 50 };
        var step1 = policy.Next(new RecoveryContext(lowStatus, null, Array.Empty<RecoveryStep>()));
        Assert.Equal(RecoveryStep.Cast(6006, 1), step1);

        // Polka active with Id == 0 (name match!) >= 5 turns -> skips Polka, asks inventory for item 231
        var nameMatched = lowStatus with { Effects = [new ActiveEffect(0, "Polka of Plenty", 7)] };
        var step2 = policy.Next(new RecoveryContext(nameMatched, null, Array.Empty<RecoveryStep>()));
        Assert.Equal(RecoveryStep.NeedsInventory, step2);

        // With inventory having item 231 -> UseItem 231
        var inv = new Inventory([new InventoryItem(231, "Doc Galaktik's Pungent Unguent", 2)], DateTimeOffset.UtcNow);
        var step3 = policy.Next(new RecoveryContext(nameMatched, inv, Array.Empty<RecoveryStep>()));
        Assert.Equal(RecoveryStep.UseItem(231), step3);

        // Both active >= min -> None
        var bothOk = nameMatched with { Effects = [new ActiveEffect(0, "Polka of Plenty", 7), new ActiveEffect(999, "Custom Buff", 4)] };
        var step4 = policy.Next(new RecoveryContext(bothOk, inv, Array.Empty<RecoveryStep>()));
        Assert.Equal(RecoveryStep.None, step4);
    }

    [Fact]
    public async Task MoodCompiler_stops_on_low_mp_or_missing_item_and_rejects_duplicates()
    {
        await using var client = CreateClient(new FakeKol());
        var castProfile = new MoodProfile("default",
            [new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006, 1)]);
        var castPolicy = MoodCompiler.ToRecoveryPolicy(castProfile, client.Data);
        var noMpStatus = new Status("Tester", 10, 1000, 50, DateTimeOffset.UtcNow) { Hp = 100, MaxHp = 100, Mp = 0, MaxMp = 50 };
        var mpStop = castPolicy.Next(new RecoveryContext(noMpStatus, null, Array.Empty<RecoveryStep>()));
        Assert.Equal(RecoveryStepKind.Stop, mpStop.Kind);
        Assert.Contains("Not enough MP", mpStop.Reason);

        var itemProfile = new MoodProfile("default",
            [new MoodEntry(999, "Custom Buff", 5, MoodStepKind.UseItem, 231, 2)]);
        var itemPolicy = MoodCompiler.ToRecoveryPolicy(itemProfile, client.Data);
        var lowInv = new Inventory([new InventoryItem(231, "Doc Galaktik's Pungent Unguent", 1)], DateTimeOffset.UtcNow);
        var itemStop = itemPolicy.Next(new RecoveryContext(noMpStatus, lowInv, Array.Empty<RecoveryStep>()));
        Assert.Equal(RecoveryStepKind.Stop, itemStop.Kind);
        Assert.Contains("Not enough", itemStop.Reason);

        var dupId = new MoodProfile("default",
        [
            new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006),
            new MoodEntry(63, "Other Name", 5, MoodStepKind.Cast, 2009)
        ]);
        Assert.Throws<ArgumentException>(() => MoodCompiler.ToRecoveryPolicy(dupId, client.Data));

        var dupName = new MoodProfile("default",
        [
            new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006),
            new MoodEntry(64, "polka of plenty", 5, MoodStepKind.Cast, 2009)
        ]);
        Assert.Throws<ArgumentException>(() => MoodCompiler.ToRecoveryPolicy(dupName, client.Data));

        Assert.Equal(5, MoodCompiler.StepsPerTurn(castProfile));
        var bigProfile = new MoodProfile("big", Enumerable.Range(1, 6)
            .Select(i => new MoodEntry(i, $"Effect {i}", 5, MoodStepKind.Cast, 6006)).ToArray());
        Assert.Equal(8, MoodCompiler.StepsPerTurn(bigProfile));
    }

    // ------------------------------------------------------------------ MoodExecutor

    [Fact]
    public async Task MoodExecutor_PreviewAsync_sends_zero_posts_and_computes_verdicts()
    {
        var kol = new FakeKol();
        kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(
            kol.StatusJson()
               .Replace("\"mp\":40", "\"mp\":3")
               .Replace("\"effects\":{}", "\"effects\":{\"e0\":[\"Polka of Plenty\",10]}")));
        kol.On("GET api.php?what=inventory", (_, _) => FakeKol.Html("""{"231":"0"}"""));

        await using var client = CreateClient(kol);
        await using var session = await client.OpenAsync("main");
        var profile = new MoodProfile("default",
        [
            new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006),
            new MoodEntry(50, "Empathy", 5, MoodStepKind.Cast, 2009),
            new MoodEntry(999, "Unguent Buff", 5, MoodStepKind.UseItem, 231)
        ]);

        var previews = await MoodExecutor.PreviewAsync(session, profile);
        Assert.DoesNotContain(kol.Requests, r => r.Method == "POST");
        Assert.Equal(["ok", "no-mp", "no-item"], previews.Select(p => p.Verdict).ToArray());
        Assert.Equal(10, previews[0].CurrentTurns);
    }

    [Fact]
    public async Task MoodExecutor_ApplyNowAsync_casts_until_satisfied_and_stops_when_no_progress()
    {
        var kol = new FakeKol();
        var turns = 0;
        kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(turns == 0
            ? kol.StatusJson()
            : kol.StatusJson().Replace("\"effects\":{}", $$""" "effects":{"e0":["Polka of Plenty",{{turns}}]} """)));
        kol.On("POST runskillz.php", (_, _) =>
        {
            turns += 5;
            return FakeKol.Html("<html><body>You acquire an effect: <b>Polka of Plenty</b> (duration: 5 Adventures)</body></html>");
        });

        await using var client = CreateClient(kol);
        await using var session = await client.OpenAsync("main");
        var profile = new MoodProfile("default",
            [new MoodEntry(63, "Polka of Plenty", 10, MoodStepKind.Cast, 6006)]);

        var ok = await MoodExecutor.ApplyNowAsync(session, profile, maxSteps: 10);
        Assert.True(ok.Satisfied);
        Assert.Null(ok.StopReason);
        Assert.Equal(2, ok.Steps.Count);

        // No progress stops immediately after 1 step
        var stuckKol = new FakeKol();
        stuckKol.On("POST runskillz.php", (_, _) => FakeKol.Html("<html><body>You acquire an effect: <b>Polka of Plenty</b></body></html>"));
        await using var stuckClient = CreateClient(stuckKol);
        await using var stuckSession = await stuckClient.OpenAsync("main");
        var stopped = await MoodExecutor.ApplyNowAsync(stuckSession, profile, maxSteps: 10);
        Assert.False(stopped.Satisfied);
        Assert.Contains("did not increase effect turns", stopped.StopReason);
        Assert.Single(stopped.Steps);
    }

    [Fact]
    public async Task MoodExecutor_ApplyNowAsync_stops_before_post_on_low_mp_missing_item_and_respects_maxSteps()
    {
        var lowMpKol = new FakeKol();
        lowMpKol.On("GET api.php?what=status", (_, _) => FakeKol.Html(lowMpKol.StatusJson().Replace("\"mp\":40", "\"mp\":0")));
        await using var lowMpClient = CreateClient(lowMpKol);
        await using var lowMpSession = await lowMpClient.OpenAsync("main");
        var castProfile = new MoodProfile("default", [new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006)]);
        var lowMpRes = await MoodExecutor.ApplyNowAsync(lowMpSession, castProfile);
        Assert.False(lowMpRes.Satisfied);
        Assert.Contains("Not enough MP", lowMpRes.StopReason);
        Assert.DoesNotContain(lowMpKol.Requests, r => r.Method == "POST");

        var noItemKol = new FakeKol();
        noItemKol.On("GET api.php?what=inventory", (_, _) => FakeKol.Html("{}"));
        await using var noItemClient = CreateClient(noItemKol);
        await using var noItemSession = await noItemClient.OpenAsync("main");
        var itemProfile = new MoodProfile("default", [new MoodEntry(999, "Custom Buff", 5, MoodStepKind.UseItem, 231)]);
        var noItemRes = await MoodExecutor.ApplyNowAsync(noItemSession, itemProfile);
        Assert.False(noItemRes.Satisfied);
        Assert.Contains("Not enough", noItemRes.StopReason);
        Assert.DoesNotContain(noItemKol.Requests, r => r.Method == "POST");

        // Cap at maxSteps = 1
        var capKol = new FakeKol();
        var capTurns = 0;
        capKol.On("GET api.php?what=status", (_, _) => FakeKol.Html(capTurns == 0
            ? capKol.StatusJson()
            : capKol.StatusJson().Replace("\"effects\":{}", $$""" "effects":{"e0":["Polka of Plenty",{{capTurns}}]} """)));
        capKol.On("POST runskillz.php", (_, _) =>
        {
            capTurns += 2;
            return FakeKol.Html("<html><body>You acquire an effect: <b>Polka of Plenty</b></body></html>");
        });
        await using var capClient = CreateClient(capKol);
        await using var capSession = await capClient.OpenAsync("main");
        var capped = await MoodExecutor.ApplyNowAsync(capSession, new MoodProfile("default",
            [new MoodEntry(63, "Polka of Plenty", 10, MoodStepKind.Cast, 6006)]), maxSteps: 1);
        Assert.False(capped.Satisfied);
        Assert.Single(capped.Steps);
        Assert.Contains("Reached max mood steps (1)", capped.StopReason);
    }

    [Fact]
    public void MoodParser_rejects_rest_and_ambiguous_names()
    {
        var catalog = new KoLmafiaCatalog(
            Monsters: [],
            Items:
            [
                new MafiaItemRecord { Id = "10", Name = "Dup Potion" },
                new MafiaItemRecord { Id = "11", Name = "Dup Potion" }
            ],
            Skills:
            [
                new MafiaSkillRecord { Id = 20, Name = "Dup Skill" },
                new MafiaSkillRecord { Id = 21, Name = "Dup Skill" }
            ],
            Adventures: [],
            Zones: [],
            Effects:
            [
                new MafiaEffectRecord { Id = 30, Name = "Dup Effect" },
                new MafiaEffectRecord { Id = 31, Name = "Dup Effect" }
            ],
            Modifiers: [],
            Concoctions: [],
            MonsterParts: [],
            Restores: [],
            LoadedAt: DateTimeOffset.UtcNow,
            SourcePath: "test");

        Assert.Throws<ArgumentException>(() => MoodParser.ParseStep("rest", catalog));
        Assert.Throws<ArgumentException>(() => MoodParser.ParseStep("rest 1", catalog));
        var effEx = Assert.Throws<ArgumentException>(() => MoodParser.ResolveEffect("Dup Effect", catalog));
        Assert.Contains("Ambiguous", effEx.Message);
        var itemEx = Assert.Throws<ArgumentException>(() => MoodParser.ParseStep("item:Dup Potion", catalog));
        Assert.Contains("Ambiguous", itemEx.Message);
        var skillEx = Assert.Throws<ArgumentException>(() => MoodParser.ParseStep("cast Dup Skill", catalog));
        Assert.Contains("Ambiguous", skillEx.Message);
    }
}
