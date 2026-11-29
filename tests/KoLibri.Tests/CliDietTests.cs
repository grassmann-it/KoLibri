using System.Net;
using System.Text.Json;
using Xunit;

namespace KoLibri.Tests;

[Collection("Cli")]
public sealed class CliDietTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-cli-diet-").FullName;
    private readonly FakeKol _kol = new();
    private MemoryAccountStore _store = MemoryAccountStore.WithMain();

    public CliDietTests()
    {
        File.WriteAllText(Path.Combine(_state, "agent-mode.json"), """{"allowUnattended":true}""");
        KolibriCli.OptionsOverride = () => new KolibriOptions
        {
            HttpHandler = _kol,
            AccountStore = _store,
            StateDirectory = _state,
            Limiter = new LimiterOptions { ReadInterval = TimeSpan.FromMilliseconds(200), MaxPerSecond = 5 },
            DisableLimiterForTests = true
        };
        AgentGuard.TokenRootOverride = Path.Combine(_state, "token");
    }

    public void Dispose()
    {
        KolibriCli.OptionsOverride = null;
        AgentGuard.TokenRootOverride = null;
    }

    private static async Task<(int Code, JsonElement Json, string Error)> RunAsync(params string[] args)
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
        return (code, json, error.ToString());
    }

    [Fact]
    public async Task Status_reports_main_stats_and_organ_capacities()
    {
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":13,"meat":5000,"adventures":42,"hp":120,"maxhp":200,"mp":80,"maxmp":120,"muscle":"210","rawmuscle":"22500","mysticality":"185","rawmysticality":"25600","moxie":"140","rawmoxie":"19600","full":3,"fullnessmax":20,"drunk":4,"drunkmax":19,"spleen":5,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{"hat":"3"},"effects":{},"skills":[]}""");

        var (code, json, error) = await RunAsync("status", "--role", "main", "--refresh");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        Assert.Equal(210, json.GetProperty("muscle").GetProperty("buffed").GetInt32());
        Assert.Equal(150, json.GetProperty("muscle").GetProperty("base").GetInt32());
        Assert.Equal(185, json.GetProperty("mysticality").GetProperty("buffed").GetInt32());
        Assert.Equal(160, json.GetProperty("mysticality").GetProperty("base").GetInt32());
        Assert.Equal(140, json.GetProperty("moxie").GetProperty("buffed").GetInt32());
        Assert.Equal(140, json.GetProperty("moxie").GetProperty("base").GetInt32());

        Assert.Equal(3, json.GetProperty("fullness").GetInt32());
        Assert.Equal(20, json.GetProperty("fullnessLimit").GetInt32());
        Assert.Equal(17, json.GetProperty("fullnessRemaining").GetInt32());

        var organs = json.GetProperty("organs");
        Assert.Equal(3, organs.GetProperty("fullness").GetProperty("current").GetInt32());
        Assert.Equal(20, organs.GetProperty("fullness").GetProperty("limit").GetInt32());
        Assert.Equal(17, organs.GetProperty("fullness").GetProperty("remaining").GetInt32());
        Assert.Equal(15, organs.GetProperty("inebriety").GetProperty("remaining").GetInt32());
        Assert.Equal(10, organs.GetProperty("spleen").GetProperty("remaining").GetInt32());
        Assert.DoesNotContain(_kol.Requests, r => r.Method != "GET");
    }

    [Fact]
    public async Task Diet_preview_ranks_consumables_respects_level_and_capacity_and_warns_without_ode_or_milk()
    {
        // Level 7: can eat #10862 (lvl 1, 1 full, 4 adv/full), #3178 (lvl 3, 4 full, 3.375 adv/full), #471 (lvl 1, 1 full, 1 adv/full)
        //          can drink #682 (lvl 4, 4 drunk, 3.0 adv/drunk), #41 (lvl 1, 1 drunk, 1.0 adv/drunk)
        //          cannot chew #1154 (lvl 13, 5 spleen, 4.5 adv/spleen) -> meetsLevel = false, excluded from plan
        // Remaining fullness = 5 (full=10, max=15) -> 1 × #10862 (1 full) + 1 × #3178 (4 full) = 5 full, 17.5 adv
        // Remaining inebriety = 4 (drunk=10, max=14) -> 1 × #682 (4 drunk) = 12.0 adv
        // Inventory also has 2 × milk of magnesium (#1650).
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":7,"meat":5000,"adventures":42,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"full":10,"fullnessmax":15,"drunk":10,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":{},"skills":[]}""");
        _kol.On("GET api.php?what=inventory",
            """{"471":5,"3178":3,"10862":1,"682":2,"41":4,"1154":2,"1650":2,"2":1}""");

        var (code, json, error) = await RunAsync("diet", "preview", "--role", "main", "--refresh");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        Assert.True(json.GetProperty("readOnly").GetBoolean());
        Assert.True(json.GetProperty("previewOnly").GetBoolean());
        Assert.DoesNotContain(_kol.Requests, r => r.Method != "GET");

        var items = json.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(6, items.Length);
        // Sorted by adventuresPerOrgan desc: #1154 (4.5), #10862 (4.0), #3178 (3.38), #682 (3.0), #471 (1.0), #41 (1.0)
        Assert.Equal(new[] { 1154, 10862, 3178, 682, 471, 41 },
            items.Select(i => i.GetProperty("itemId").GetInt32()).ToArray());
        Assert.False(items[0].GetProperty("meetsLevel").GetBoolean());
        Assert.True(items[1].GetProperty("meetsLevel").GetBoolean());

        var plan = json.GetProperty("suggestedPlan").EnumerateArray().ToArray();
        Assert.Equal(new[] { 10862, 3178, 682 }, plan.Select(p => p.GetProperty("itemId").GetInt32()).ToArray());
        Assert.All(plan, p => Assert.Equal(1, p.GetProperty("quantity").GetInt32()));
        Assert.Equal(29.5, json.GetProperty("projectedAdventures").GetDouble(), 2);

        var warnings = json.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToArray();
        Assert.Contains(warnings, w => w.Contains("Ode to Booze", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(warnings, w => w.Contains("Got Milk", StringComparison.OrdinalIgnoreCase) && w.Contains("2 × milk of magnesium", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Diet_preview_filters_by_kind_and_is_quiet_when_ode_and_got_milk_are_active()
    {
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":15,"meat":5000,"adventures":42,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"full":0,"fullnessmax":15,"drunk":0,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":{"1":["Ode to Booze","15"],"2":["Got Milk","10"]},"skills":[]}""");
        _kol.On("GET api.php?what=inventory",
            """{"471":5,"10862":2,"682":2,"41":4,"1154":1}""");

        var (codeAll, jsonAll, _) = await RunAsync("diet", "preview", "--role", "main", "--refresh");
        Assert.Equal(0, codeAll);
        Assert.Empty(jsonAll.GetProperty("warnings").EnumerateArray());
        Assert.True(jsonAll.GetProperty("activeEffects").GetProperty("odeToBooze").GetBoolean());
        Assert.True(jsonAll.GetProperty("activeEffects").GetProperty("gotMilk").GetBoolean());

        var (codeDrink, jsonDrink, _) = await RunAsync("diet", "preview", "--role", "main", "--kind", "drink", "--top", "1");
        Assert.Equal(0, codeDrink);
        var drinkItems = jsonDrink.GetProperty("items").EnumerateArray().ToArray();
        Assert.Single(drinkItems);
        Assert.Equal(682, drinkItems[0].GetProperty("itemId").GetInt32());
        Assert.Equal("drink", drinkItems[0].GetProperty("kind").GetString());
        Assert.DoesNotContain(_kol.Requests, r => r.Method != "GET");
    }

    [Fact]
    public async Task Diet_preview_never_posts_login_when_cookie_is_missing_even_with_saved_password()
    {
        _store = new MemoryAccountStore();
        await _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("main"), "Tester", 1001, null, Array.Empty<string>()),
            CookieHeader: null,
            Password: "secret-password",
            ExpiresAt: null), CancellationToken.None);

        var (code, _, error) = await RunAsync("diet", "preview", "--role", "main");

        Assert.NotEqual(0, code);
        Assert.NotEmpty(error);
        Assert.Equal(0, _kol.Requests.Count(r => r.Method == "POST"));
        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Diet_preview_never_posts_login_when_cookie_is_rejected_with_401()
    {
        _store = MemoryAccountStore.WithMain(password: "secret-password");
        _kol.On("GET api.php?what=status", (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var (code, _, error) = await RunAsync("diet", "preview", "--role", "main", "--refresh");

        Assert.NotEqual(0, code);
        Assert.NotEmpty(error);
        Assert.Equal(0, _kol.Requests.Count(r => r.Method == "POST"));
    }

    [Fact]
    public async Task Diet_preview_respects_all_organs_for_multi_organ_drunki_bear_and_never_overfills_liver()
    {
        // #5482 red drunki-bear costs 4 fullness AND 4 inebriety.
        // At 0/15 fullness and 13/14 inebriety (1 drunk remaining), drunki-bear must NOT be planned.
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":10,"meat":5000,"adventures":42,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"full":0,"fullnessmax":15,"drunk":13,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":{},"skills":[]}""");
        _kol.On("GET api.php?what=inventory",
            """{"5482":2,"471":2}""");

        var (code, json, error) = await RunAsync("diet", "preview", "--role", "main", "--refresh");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        var plan = json.GetProperty("suggestedPlan").EnumerateArray().ToArray();
        Assert.DoesNotContain(plan, p => p.GetProperty("itemId").GetInt32() == 5482);
        Assert.Contains(plan, p => p.GetProperty("itemId").GetInt32() == 471);

        // Now with 0/15 fullness and 8/14 inebriety (6 drunk remaining):
        // At most 1 drunki-bear fits (takes 4 fullness and 4 inebriety, leaving 2 inebriety),
        // so #682 (4 inebriety) must NOT be planned afterwards.
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":10,"meat":5000,"adventures":42,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"full":0,"fullnessmax":15,"drunk":8,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":{},"skills":[]}""");
        _kol.On("GET api.php?what=inventory",
            """{"5482":3,"682":2}""");

        var (code2, json2, _) = await RunAsync("diet", "preview", "--role", "main", "--refresh");
        Assert.Equal(0, code2);
        var plan2 = json2.GetProperty("suggestedPlan").EnumerateArray().ToArray();
        var bearStep = Assert.Single(plan2);
        Assert.Equal(5482, bearStep.GetProperty("itemId").GetInt32());
        Assert.Equal(1, bearStep.GetProperty("quantity").GetInt32());

        // When liver limit is unknown, drunki-bear must NOT be blindly planned even if fullness is 0/15.
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":10,"meat":5000,"adventures":42,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"full":0,"fullnessmax":15,"drunk":0,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":{},"skills":[]}""");
        _kol.On("GET api.php?what=inventory",
            """{"5482":1}""");

        var (code3, json3, _) = await RunAsync("diet", "preview", "--role", "main", "--refresh");
        Assert.Equal(0, code3);
        Assert.Empty(json3.GetProperty("suggestedPlan").EnumerateArray());
    }

    [Fact]
    public async Task Diet_preview_does_not_plan_food_when_current_fullness_is_missing_or_limit_unknown_or_exceeded()
    {
        // Missing "full" despite "fullnessmax": 15 -> remaining must be null and no food planned.
        // Exceeded drunk (16 / 14) -> remaining 0, no drink planned.
        // Missing spleenmax -> remaining null, no spleen planned.
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":15,"meat":5000,"adventures":42,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"fullnessmax":15,"drunk":16,"drunkmax":14,"spleen":0,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":{},"skills":[]}""");
        _kol.On("GET api.php?what=inventory",
            """{"10862":3,"682":2,"1154":2}""");

        var (code, json, error) = await RunAsync("diet", "preview", "--role", "main", "--refresh");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        var organs = json.GetProperty("organs");
        Assert.Equal(JsonValueKind.Null, organs.GetProperty("fullness").GetProperty("limit").ValueKind);
        Assert.Equal(JsonValueKind.Null, organs.GetProperty("fullness").GetProperty("remaining").ValueKind);
        Assert.Equal(0, organs.GetProperty("inebriety").GetProperty("remaining").GetInt32());
        Assert.Equal(JsonValueKind.Null, organs.GetProperty("spleen").GetProperty("remaining").ValueKind);
        Assert.Empty(json.GetProperty("suggestedPlan").EnumerateArray());
    }

    [Theory]
    [InlineData("--kind", "help")]
    [InlineData("--top", "help")]
    public async Task Diet_preview_rejects_help_as_option_value_with_exit_2(string option, string value)
    {
        var (code, _, error) = await RunAsync("diet", "preview", option, value);

        Assert.Equal(2, code);
        Assert.NotEmpty(error);
        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Diet_preview_does_not_suppress_warnings_for_expired_zero_turn_effects_but_recognizes_untimed_effects()
    {
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":15,"meat":5000,"adventures":42,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"full":0,"fullnessmax":15,"drunk":0,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":{"1":["Ode to Booze","0"],"2":["Got Milk","0"]},"skills":[]}""");
        _kol.On("GET api.php?what=inventory",
            """{"10862":1,"682":1}""");

        var (codeExpired, jsonExpired, _) = await RunAsync("diet", "preview", "--role", "main", "--refresh");
        Assert.Equal(0, codeExpired);
        Assert.False(jsonExpired.GetProperty("activeEffects").GetProperty("odeToBooze").GetBoolean());
        Assert.False(jsonExpired.GetProperty("activeEffects").GetProperty("gotMilk").GetBoolean());
        var expiredWarnings = jsonExpired.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToArray();
        Assert.Contains(expiredWarnings, w => w.Contains("Ode to Booze", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(expiredWarnings, w => w.Contains("Got Milk", StringComparison.OrdinalIgnoreCase));

        // Untimed active effects array is preserved and suppresses warnings.
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":15,"meat":5000,"adventures":42,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"full":0,"fullnessmax":15,"drunk":0,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":["Ode to Booze","Got Milk"],"skills":[]}""");

        var (codeUntimed, jsonUntimed, _) = await RunAsync("diet", "preview", "--role", "main", "--refresh");
        Assert.Equal(0, codeUntimed);
        Assert.True(jsonUntimed.GetProperty("activeEffects").GetProperty("odeToBooze").GetBoolean());
        Assert.True(jsonUntimed.GetProperty("activeEffects").GetProperty("gotMilk").GetBoolean());
        Assert.Empty(jsonUntimed.GetProperty("warnings").EnumerateArray());
    }
}
