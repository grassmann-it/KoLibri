using System.Globalization;
using System.Text.Json;
using Xunit;

namespace KoLibri.Tests;

/// <summary>`adventure run` farm flags (P2-W5): parsers, refusals before a request, the continue command and the farm recipe against the fake KoL.</summary>
[Collection("Cli")]
public sealed class CliAdventureFarmTests : IDisposable
{
    private const int Knucklebone = 12051;
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-cli-farm-").FullName;
    private readonly FakeKol _kol = new();
    private readonly MemoryAccountStore _store = MemoryAccountStore.WithMain();

    public CliAdventureFarmTests()
    {
        KolibriCli.OptionsOverride = () => new KolibriOptions
        {
            HttpHandler = _kol,
            AccountStore = _store,
            StateDirectory = _state,
            DataDirectory = RepoData(),
            DisableLimiterForTests = true
        };
        AgentGuard.TokenRootOverride = Path.Combine(_state, "token");
        KoLibri.Cli.UnknownPageArchive.DirectoryOverride = Path.Combine(_state, "unknown-pages");
    }

    public void Dispose()
    {
        KolibriCli.OptionsOverride = null;
        AgentGuard.TokenRootOverride = null;
        KoLibri.Cli.UnknownPageArchive.DirectoryOverride = null;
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

    private GameData Data()
    {
        var client = KolibriClient.Create(new KolibriOptions
        {
            HttpHandler = new FakeKol(), AccountStore = MemoryAccountStore.WithMain(), StateDirectory = _state, DataDirectory = RepoData(), DisableLimiterForTests = true
        });
        return client.Data;
    }

    private static async Task<(int Code, JsonElement Json, string Error)> Run(params string[] args)
        => await Capture(() => KolibriCli.AdventureCommandAsync(args));

    private static async Task<(int Code, JsonElement Json, string Error)> Capture(Func<Task<int>> command)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var (oldOut, oldErr) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try { code = await command(); }
        finally { Console.SetOut(oldOut); Console.SetError(oldErr); }
        var text = output.ToString().Trim();
        return (code, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default, error.ToString());
    }

    private async Task<string> MintTokenAsync()
    {
        var output = new StringWriter();
        var old = Console.Out;
        Console.SetOut(output);
        try { Assert.Equal(0, await KolibriCli.RunAsync(new[] { "token", "mint" }, _ => null)); }
        finally { Console.SetOut(old); }
        return JsonDocument.Parse(output.ToString()).RootElement.GetProperty("token").GetString()!;
    }

    // ---- parsers ----

    [Fact]
    public void Names_resolve_to_ids_through_the_game_data()
    {
        var data = Data();
        var stops = KolibriCli.BuildFarmStops(new[] { "--stop-item", "knucklebone:200", "--stop-monster", "Skeleton", "--stop-title", "^Out of", "--stop-on-turtle" }, data);
        Assert.Equal(StopConditionKind.ItemCountAtLeast, stops[0].Kind);
        Assert.Equal(Knucklebone, stops[0].Id);
        Assert.Equal(200, stops[0].Value);
        Assert.Equal(new[] { StopConditionKind.ItemCountAtLeast, StopConditionKind.MonsterSeen, StopConditionKind.EncounterTitle, StopConditionKind.TurtleEncounter },
            stops.Select(s => s.Kind));
        Assert.Equal(Knucklebone, KolibriCli.BuildFarmStops(new[] { "--stop-item", $"{Knucklebone}:5" }, data)[0].Id);

        var (percent, steps) = KolibriCli.ParseRecoverSpec("40:rest,item:knucklebone,skill:7", data, "--recover-hp");
        Assert.Equal(40, percent);
        Assert.Equal(RecoveryStepKind.Rest, steps[0].Kind);
        Assert.Equal(Knucklebone, steps[1].Id);
        Assert.Equal(RecoveryStepKind.Cast, steps[2].Kind);
        Assert.Equal(7, steps[2].Id);
    }

    [Theory]
    [InlineData("--stop-item", "knucklebone")]
    [InlineData("--stop-item", "no such item at all:5")]
    [InlineData("--stop-item", "knucklebone:0")]
    [InlineData("--stop-title", "([unclosed")]
    [InlineData("--recover-hp", "rest")]
    [InlineData("--recover-hp", "0:rest")]
    [InlineData("--recover-hp", "150:rest")]
    [InlineData("--recover-hp", "40:dance")]
    [InlineData("--recover-mp", "40:skill:No Such Skill Anywhere")]
    [InlineData("--upkeep", "63:20")]
    [InlineData("--upkeep", "Polka of Plenty:20:rest")]
    [InlineData("--upkeep", "63:0:rest")]
    public void Invalid_flags_are_refused(string flag, string value)
    {
        var args = new[] { flag, value };
        var data = Data();
        Assert.Throws<ArgumentException>(() =>
        {
            KolibriCli.BuildFarmStops(args, data);
            KolibriCli.BuildRecovery(args, data);
        });
    }

    [Fact]
    public void Rules_and_fight_action_exclude_each_other_and_unknown_names_fail()
    {
        var data = Data();
        Assert.Throws<ArgumentException>(() => KolibriCli.BuildRulesStrategy(new[] { "--combat-rules", "attack", "--fight-action", "attack" }, data));
        Assert.Throws<ArgumentException>(() => KolibriCli.BuildRulesStrategy(new[] { "--combat-rules", "skill \"No Such Skill Anywhere\"" }, data));
        Assert.Throws<ArgumentException>(() => KolibriCli.BuildRulesStrategy(new[] { "--combat-rules-file", Path.Combine(_state, "missing.txt") }, data));
        Assert.Null(KolibriCli.BuildRulesStrategy(new[] { "--fight-action", "attack" }, data));
        var file = Path.Combine(_state, "rules.txt");
        File.WriteAllText(file, "attack");
        Assert.NotNull(KolibriCli.BuildRulesStrategy(new[] { "--combat-rules-file", file }, data));
    }

    [Fact]
    public void Upkeep_and_both_recoveries_combine()
    {
        var data = Data();
        Assert.Same(RecoveryPolicies.None, KolibriCli.BuildRecovery(Array.Empty<string>(), data));
        Assert.NotSame(RecoveryPolicies.None, KolibriCli.BuildRecovery(new[] { "--recover-hp", "40:rest", "--upkeep", "63:20:rest" }, data));
    }

    [Fact]
    public void Continue_command_carries_every_farm_flag()
    {
        var args = new[]
        {
            "run", "--location", "439", "--combat-rules", "if monster \"Skeleton\" then attack", "--recover-hp", "40:rest", "--recover-mp", "20:rest",
            "--upkeep", "63:20:rest", "--upkeep", "64:10:rest", "--stop-item", "knucklebone:200", "--stop-monster", "Skeleton", "--stop-title", "^Out of",
            "--stop-on-turtle", "--no-choice-defaults", "--max-turns", "50"
        };
        var command = KolibriCli.BuildContinueCommand(args, "439", KoLibri.Cli.AccountRole.Main, 439);
        foreach (var expected in new[]
        {
            "--combat-rules \"if monster \\\"Skeleton\\\" then attack\"", "--recover-hp 40:rest", "--recover-mp 20:rest", "--upkeep 63:20:rest", "--upkeep 64:10:rest",
            "--stop-item knucklebone:200", "--stop-monster Skeleton", "--stop-title \"^Out of\"", "--stop-on-turtle", "--no-choice-defaults", "--max-turns 50"
        })
            Assert.Contains(expected, command);
    }

    // ---- commands: nothing is sent on a bad flag ----

    [Theory]
    [InlineData("--recover-hp", "banana")]
    [InlineData("--stop-item", "knucklebone")]
    [InlineData("--combat-rules", "skill \"No Such Skill Anywhere\"")]
    public async Task A_bad_flag_sends_nothing(string flag, string value)
    {
        var token = await MintTokenAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => Run("run", "--location", "439", flag, value, "--execute", "--approval-token", token));
        Assert.Empty(_kol.Requests);
    }

    [Theory]
    [InlineData("run-preview", "--execute", "--approval-token", "unused")]
    [InlineData("bounded-preview", "--execute", "--approval-token", "unused")]
    [InlineData("run", "--max-turn", "10", "--execute")]
    [InlineData("run", "--max-turns", "abc", "--execute")]
    [InlineData("run", "--fight-action", "skill:1005", "--fight-action", "attack")]
    [InlineData("run", "--snarfblat", "nope")]
    [InlineData("run", "--recover-hp", "rest")]
    [InlineData("run", "--combat-rules", "skill \"No Such Skill Anywhere\"")]
    [InlineData("run", "--stop-item", "knucklebone")]
    public async Task Invalid_run_arguments_exit_2_before_any_request(string subcommand, params string[] options)
    {
        var (code, _, error) = await Capture(() => KolibriCli.RunAsync(["adventure", subcommand, "--location", "439", .. options], _ => null));
        Assert.Equal(2, code);
        Assert.Contains(options[0], error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_kol.Requests);
    }

    // ---- the documented farm recipe ----

    private sealed class Farm
    {
        public int Hp = 100, Adventures = 50, Calls, Bones, Rests;
        public readonly List<string> Choices = new();
        private const string Fight = """<html><body><span id="monname" monsterid="123">skeleton</span><form action="fight.php" method="post"><input type="hidden" name="onturn" value="1"><button name="action" value="attack">Attack</button></form></body></html>""";
        private const string Choice = """<html><body><b>Temporarily Out of Skeletons</b><form action="choice.php" method="post"><input type="hidden" name="whichchoice" value="1060"><input type="hidden" name="pwd" value="0123456789abcdef"><input type="submit" name="option" value="1"> <input type="submit" name="option" value="2"></form></body></html>""";

        public Farm(FakeKol kol, int damage = 70, int restCost = 0, bool skeletonStore = true, string monster = "skeleton")
        {
            kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(string.Create(CultureInfo.InvariantCulture,
                $$"""{"name":"Tester","playerid":"1001","level":7,"meat":10000,"adventures":{{Adventures}},"hp":{{Hp}},"maxhp":100,"mp":40,"maxmp":50,"full":0,"fullnessmax":15,"drunk":0,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{"hat":"3","weapon":"0"},"effects":{} }""")));
            kol.On("GET api.php?what=inventory", (_, _) => FakeKol.Html(Bones > 0 ? $"{{\"{Knucklebone}\":{Bones}}}" : "{}"));
            kol.On("POST adventure.php", (_, _) => FakeKol.Redirect(++Calls == 2 && skeletonStore
                ? "https://www.kingdomofloathing.com/choice.php" : "https://www.kingdomofloathing.com/fight.php"));
            kol.On("GET fight.php", (_, _) => FakeKol.Html(Fight.Replace(">skeleton<", $">{monster}<", StringComparison.Ordinal)));
            kol.On("GET choice.php", (_, _) => FakeKol.Html(Choice));
            kol.On("POST fight.php", (_, _) =>
            {
                Adventures--; Hp -= damage; Bones++;
                return FakeKol.Html("<html><body><!--WINWINWIN--><p>You win the fight!</p><p>You acquire an item: <b>knucklebone</b></p></body></html>");
            });
            kol.On("POST choice.php", (_, form) =>
            {
                Adventures--; Choices.Add(form);
                return FakeKol.Html("<html><body><b>Bone Store</b><p>You leave.</p></body></html>");
            });
            kol.On("GET campground.php", restCost == 0
                ? "<a href=campground.php?action=rest><img src=/otherimages/campground/rest1_free.gif></a>"
                : "<a href=campground.php?action=rest><img src=/otherimages/campground/rest1.gif></a>");
            kol.On("POST campground.php", (_, _) =>
            {
                Hp = 100; Rests++; Adventures -= restCost;
                return FakeKol.Html("<html><body>You rest and feel much better.</body></html>");
            });
        }
    }

    [Theory]
    [InlineData(0, 0, 2, "Complete")]
    [InlineData(1, 0, 0, "Recovery")]
    [InlineData(1, 1, 1, "Recovery")]
    public async Task Recovery_runs_before_the_hp_floor_and_respects_the_paid_budget_across_turns(
        int restCost, int budget, int expectedRests, string expectedStop)
    {
        var token = await MintTokenAsync();
        _ = new Farm(_kol, damage: 85, restCost: restCost, skeletonStore: false);

        var (code, json, error) = await Run("run", "--location", "439", "--max-turns", "3", "--recover-hp", "40:rest",
            "--max-recovery-adventures", budget.ToString(CultureInfo.InvariantCulture), "--execute", "--approval-token", token);

        Assert.True(code == 0, error + json);
        Assert.Equal(expectedStop, json.GetProperty("stopReason").GetString());
        Assert.Equal(restCost * expectedRests, json.GetProperty("recoveryAdventuresSpent").GetInt32());
        Assert.Equal(expectedRests, _kol.Count("POST", "campground.php"));
        Assert.Equal(expectedRests + 1, _kol.Count("POST", "adventure.php"));
        if (expectedStop == "Recovery")
            Assert.Contains("MaxRecoveryAdventures budget is used up", json.GetProperty("detail").GetString());
        var firstPosts = expectedRests == 0 ? new[] { "/adventure.php", "/fight.php" }
            : new[] { "/adventure.php", "/fight.php", "/campground.php", "/adventure.php", "/fight.php" };
        Assert.Equal(firstPosts, _kol.Requests.Where(r => r.Method == "POST").Take(5).Select(r => r.Path.Split('?')[0]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Turtle_stops_before_the_first_fight_action_only_when_requested(bool stop, bool rules)
    {
        var token = await MintTokenAsync();
        _ = new Farm(_kol, monster: "snapping turtle");
        var args = new List<string> { "run", "--location", "439", "--execute", "--approval-token", token };
        if (stop) args.Add("--stop-on-turtle");
        if (rules) args.AddRange(["--combat-rules", "attack"]);

        var (code, json, _) = await Run(args.ToArray());

        Assert.Equal(stop ? 4 : 0, code);
        Assert.Equal(stop ? "TurtleEncounter" : "Complete", json.GetProperty("stopReason").GetString());
        Assert.Equal(stop ? JsonValueKind.Object : JsonValueKind.Null, json.GetProperty("openFight").ValueKind);
        Assert.Equal(1, _kol.Count("POST", "adventure.php"));
        Assert.Equal(stop ? 0 : 1, _kol.Count("POST", "fight.php"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_invisible_choice_policy_option_never_falls_back_to_the_built_in_option(bool cliOverride)
    {
        var token = await MintTokenAsync();
        _ = new Farm(_kol, damage: 0);
        var (policyCode, policy, _) = await Capture(() => KolibriCli.RunAsync(["choice", "policy", "set", "--choice", "1060", "--option", "5"], _ => null));
        Assert.Equal(0, policyCode);
        Assert.Equal(Path.Combine(_state, "choice-policy.json"), policy.GetProperty("path").GetString());
        var args = new List<string> { "run", "--location", "439", "--max-turns", "2", "--execute", "--approval-token", token };
        if (cliOverride) args.AddRange(["--choice-action", "1060:1"]);

        var (code, json, _) = await Run(args.ToArray());

        Assert.Equal(cliOverride ? 0 : 4, code);
        Assert.Equal(cliOverride ? "Complete" : "NeedsDecision", json.GetProperty("stopReason").GetString());
        Assert.Equal(2, _kol.Count("POST", "adventure.php"));
        var choices = _kol.Requests.Where(r => r.Method == "POST" && r.Path == "/choice.php").ToArray();
        if (cliOverride) Assert.Contains("option=1", Assert.Single(choices).Form);
        else Assert.Empty(choices);
    }

    [Fact]
    public async Task Farm_recipe_heals_resolves_1060_and_stops_at_the_item_count()
    {
        var token = await MintTokenAsync();
        var farm = new Farm(_kol);

        var (code, json, error) = await Run("run", "--location", "439", "--max-turns", "50", "--combat-rules", "attack", "--recover-hp", "40:rest",
            "--stop-item", "knucklebone:3", "--execute", "--approval-token", token);

        Assert.True(code == 0, error + json);
        Assert.Equal("ConditionsSatisfied", json.GetProperty("stopReason").GetString());
        // fight, choice 1060, fight, fight (3rd bone); the 5th pass only notices the goal (the library checks stops after recovery) and spends no
        // adventure. turnsDone counts the adventures really spent (RunResult.TurnsSpent), not the passes: four, as the counter shows (50 -> 46).
        Assert.Equal(4, json.GetProperty("turnsDone").GetInt32());
        Assert.Equal(46, farm.Adventures);
        Assert.Equal(3, farm.Bones);
        Assert.Single(farm.Choices);
        Assert.Contains("whichchoice=1060", farm.Choices[0]);
        Assert.Contains("option=2", farm.Choices[0]);
        Assert.True(farm.Rests >= 1);                                    // HP fell to 30, below 40 %
        Assert.True(json.GetProperty("recoverySteps").GetArrayLength() >= 1);
        Assert.Equal("Rest", json.GetProperty("recoverySteps")[0].GetProperty("kind").GetString());
        Assert.Equal(1, json.GetProperty("autoChoices").GetArrayLength());
        Assert.Equal("BuiltIn", json.GetProperty("autoChoices")[0].GetProperty("source").GetString());
        Assert.Equal("Temporarily Out of Skeletons", json.GetProperty("autoChoices")[0].GetProperty("title").GetString());
        // The output names the stops and the recovery the run used (live 2026-11-27 it printed "conditions": []).
        var condition = Assert.Single(json.GetProperty("conditions").EnumerateArray());
        Assert.Equal("ItemCountAtLeast", condition.GetProperty("kind").GetString());
        Assert.Equal(Knucklebone, condition.GetProperty("itemId").GetInt32());
        Assert.Equal("knucklebone", condition.GetProperty("item").GetString());
        Assert.Equal(3, condition.GetProperty("count").GetInt32());
        var hp = json.GetProperty("recoveryPolicy").GetProperty("hp");
        Assert.Equal(40, hp.GetProperty("belowPercent").GetInt32());
        Assert.Equal("Rest", hp.GetProperty("steps")[0].GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Monster_flag_names_its_stop_reason()
    {
        var token = await MintTokenAsync();
        _ = new Farm(_kol);

        var (code, json, _) = await Run("run", "--location", "439", "--max-turns", "5", "--stop-monster", "skeleton", "--recover-hp", "40:rest",
            "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Equal("MonsterSeen", json.GetProperty("stopReason").GetString());
        Assert.Equal(1, json.GetProperty("turnsDone").GetInt32());
        var condition = Assert.Single(json.GetProperty("conditions").EnumerateArray());
        Assert.Equal("MonsterSeen", condition.GetProperty("kind").GetString());
        Assert.Equal("skeleton", condition.GetProperty("monster").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("recoveryPolicy").GetProperty("mp").ValueKind);
    }

    [Fact]
    public async Task Run_help_documents_the_farm_recipe()
    {
        var (code, _, _) = await Run("--help");
        Assert.Equal(0, code);
        var output = new StringWriter();
        var old = Console.Out;
        Console.SetOut(output);
        try { await KolibriCli.AdventureCommandAsync(new[] { "--help" }); }
        finally { Console.SetOut(old); }
        foreach (var text in new[] { "--combat-rules", "--recover-hp", "--stop-item", "--stall-turns", "--stop-when-item-stalls", "--stop-on-turtle", "--no-choice-defaults", "--max-turns 50 --combat-rules \"attack\" --recover-hp 40:rest --stop-item knucklebone:200" })
            Assert.Contains(text, output.ToString());
    }

    [Fact]
    public void Item_stall_flags_parse_validate_and_survive_continue_command()
    {
        var data = Data();
        var explicitStall = KolibriCli.BuildFarmStops(["--stop-when-item-stalls", "knucklebone:15"], data);
        var s = Assert.Single(explicitStall);
        Assert.Equal(StopConditionKind.ItemStalled, s.Kind);
        Assert.Equal(Knucklebone, s.Id);
        Assert.Equal(15, s.Value);

        var paired = KolibriCli.BuildFarmStops(["--stop-item", "12051:914", "--stall-turns", "12"], data);
        Assert.Equal(2, paired.Count);
        Assert.Equal(StopConditionKind.ItemCountAtLeast, paired[0].Kind);
        Assert.Equal(StopConditionKind.ItemStalled, paired[1].Kind);
        Assert.Equal(Knucklebone, paired[1].Id);
        Assert.Equal(12, paired[1].Value);

        Assert.Throws<ArgumentException>(() => KolibriCli.BuildFarmStops(["--stop-when-item-stalls", "knucklebone"], data));
        Assert.Throws<ArgumentException>(() => KolibriCli.BuildFarmStops(["--stop-when-item-stalls", "knucklebone:0"], data));
        Assert.Throws<ArgumentException>(() => KolibriCli.BuildFarmStops(["--stall-turns", "5"], data));
        Assert.Throws<ArgumentException>(() => KolibriCli.BuildFarmStops(["--stop-item", "12051:914", "--stall-turns", "0"], data));

        var cmd = KolibriCli.BuildContinueCommand(
            ["run", "--location", "439", "--stop-item", "12051:914", "--stall-turns", "15", "--stop-when-item-stalls", "knucklebone:10"],
            "439", KoLibri.Cli.AccountRole.Main, 439);
        Assert.Contains("--stall-turns 15", cmd);
        Assert.Contains("--stop-when-item-stalls knucklebone:10", cmd);
    }

    private sealed class StallFarm
    {
        public int Adventures = 50, Calls, Bones;
        private readonly Func<int, bool> _dropsOnTurn;
        private const string Fight = """<html><body><span id="monname" monsterid="123">skeleton</span><form action="fight.php" method="post"><input type="hidden" name="onturn" value="1"><button name="action" value="attack">Attack</button></form></body></html>""";

        public StallFarm(FakeKol kol, int initialBones, Func<int, bool> dropsOnTurn)
        {
            Bones = initialBones;
            _dropsOnTurn = dropsOnTurn;
            kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(string.Create(CultureInfo.InvariantCulture,
                $$"""{"name":"Tester","playerid":"1001","level":7,"meat":10000,"adventures":{{Adventures}},"hp":100,"maxhp":100,"mp":40,"maxmp":50,"full":0,"fullnessmax":15,"drunk":0,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{"hat":"3","weapon":"0"},"effects":{} }""")));
            kol.On("GET api.php?what=inventory", (_, _) => FakeKol.Html(Bones > 0 ? $"{{\"{Knucklebone}\":{Bones}}}" : "{}"));
            kol.On("POST adventure.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php"));
            kol.On("GET fight.php", (_, _) => FakeKol.Html(Fight));
            kol.On("POST fight.php", (_, _) =>
            {
                Calls++;
                Adventures--;
                if (_dropsOnTurn(Calls))
                {
                    Bones++;
                    return FakeKol.Html("<html><body><!--WINWINWIN--><p>You win the fight!</p><p>You acquire an item: <b>knucklebone</b></p></body></html>");
                }
                return FakeKol.Html("<html><body><!--WINWINWIN--><p>You win the fight!</p></body></html>");
            });
        }
    }

    [Fact]
    public async Task Constant_item_count_stops_after_n_turns_with_item_stalled_and_exit_0()
    {
        var token = await MintTokenAsync();
        var farm = new StallFarm(_kol, initialBones: 912, dropsOnTurn: _ => false);

        var (code, json, error) = await Run("run", "--location", "439", "--max-turns", "10",
            "--stop-item", "12051:914", "--stall-turns", "3", "--execute", "--approval-token", token);

        Assert.True(code == 0, error + json);
        Assert.Equal("ItemStalled", json.GetProperty("stopReason").GetString());
        Assert.Equal(3, json.GetProperty("turnsDone").GetInt32());
        Assert.Equal(47, farm.Adventures);
        Assert.Equal(3, _kol.Count("POST", "adventure.php"));
        var detail = json.GetProperty("detail").GetString()!;
        Assert.Contains("12051", detail);
        Assert.Contains("912", detail);
        Assert.Contains("3 turns", detail);
    }

    [Fact]
    public async Task Rising_item_count_resets_stall_counter_and_does_not_stop_early()
    {
        var token = await MintTokenAsync();
        // Drops on turns 2, 4, 6 -> never 3 consecutive turns without a gain.
        var farm = new StallFarm(_kol, initialBones: 814, dropsOnTurn: turn => turn % 2 == 0);

        var (code, json, error) = await Run("run", "--location", "439", "--max-turns", "6",
            "--stop-when-item-stalls", "knucklebone:3", "--execute", "--approval-token", token);

        Assert.True(code == 0, error + json);
        Assert.Equal("Complete", json.GetProperty("stopReason").GetString());
        Assert.Equal(6, json.GetProperty("turnsDone").GetInt32());
        Assert.Equal(817, farm.Bones);
    }

    [Fact]
    public async Task Item_hits_daily_cap_mid_run_then_stalls_and_stops_via_library_run_async()
    {
        // Direct library RunAsync: drops on turns 1 and 2 (910 -> 912), then daily cap reached -> stalls for 3 turns and stops at turn 5.
        _ = new StallFarm(_kol, initialBones: 910, dropsOnTurn: turn => turn <= 2);
        await using var client = KolibriClient.Create(new KolibriOptions
        {
            HttpHandler = _kol,
            AccountStore = _store,
            StateDirectory = _state,
            DataDirectory = RepoData(),
            DisableLimiterForTests = true
        });
        await using var session = await client.OpenAsync("main");

        var result = await session.Adventure.RunAsync(new RunRequest(439, 15)
        {
            StopWhen = [StopCondition.ItemCountAtLeast(Knucklebone, 914), StopCondition.ItemStalled(Knucklebone, 3)]
        });

        Assert.Equal(RunStopReason.Condition, result.StopReason);
        Assert.Equal(5, result.TurnsSpent);
        Assert.NotNull(result.Detail);
        Assert.StartsWith("Item stalled:", result.Detail);
        Assert.Contains("912", result.Detail);
        Assert.Contains("3 turns", result.Detail);
    }
}
