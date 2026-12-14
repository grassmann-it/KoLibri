using System.Text.Json;
using Xunit;

namespace KoLibri.Tests;

[Collection("Cli")]
public sealed class CliGearTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-cli-gear-").FullName;
    private readonly FakeKol _kol = new();
    private MemoryAccountStore _store = MemoryAccountStore.WithMain(password: "secret-pw");

    public CliGearTests()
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
        try { Directory.Delete(_state, recursive: true); } catch (IOException) { }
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

    private const string TerrariumHtml = """
        <html><body>
        <b>Current Familiar:</b><table><tr>
          <td><img onClick='fam(15)'></td>
          <td><b>Sparkles</b>, the 20-pound Baby Gravy Fairy (<a href="familiar.php?action=putback&pwd=abc">put back in terrarium</a>)</td>
          <td><b>amulet coin</b> (<a href="familiar.php?action=unequip&famid=15&pwd=abc">unequip</a>)</td>
        </tr></table>
        <table>
          <tr class="famrow">
            <td><img onClick='fam(2)'></td>
            <td><b>Lucky</b>, the 18-pound Leprechaun</td>
            <td><a href="familiar.php?action=newfam&newfam=2&pwd=abc">take with you</a></td>
          </tr>
        </table></body></html>
        """;

    private const string OutfitsHtml = """
        <html><body><select name="whichoutfit">
          <option value="0">(select)</option>
          <option value="-1">Item Farm</option>
          <option value="4">Knob Goblin Harem Girl Disguise</option>
        </select></body></html>
        """;

    [Fact]
    public async Task Equip_and_unequip_preview_send_zero_requests_and_execute_posts_inv_equip()
    {
        // Preview by name ("bat hat" = #2624)
        var (pCode, pJson, pErr) = await RunAsync("equip", "--role", "main", "--item", "bat hat");
        Assert.Equal(0, pCode);
        Assert.Equal(string.Empty, pErr);
        Assert.True(pJson.GetProperty("previewOnly").GetBoolean());
        Assert.False(pJson.GetProperty("executed").GetBoolean());
        Assert.Equal(2624, pJson.GetProperty("itemId").GetInt32());
        Assert.Equal("Hat", pJson.GetProperty("slot").GetString());
        Assert.Empty(_kol.Requests);

        // Preview unequip
        var (uCode, uJson, _) = await RunAsync("equip", "--role", "main", "--unequip", "offhand");
        Assert.Equal(0, uCode);
        Assert.True(uJson.GetProperty("previewOnly").GetBoolean());
        Assert.Equal("OffHand", uJson.GetProperty("slot").GetString());
        Assert.Empty(_kol.Requests);

        // Execute equip by ID (status reflects equipped hat #2624, then unequipped #0)
        var wornHat = "3";
        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(
            $$"""{"name":"Tester","playerid":"1001","level":7,"meat":10000,"adventures":50,"hp":100,"maxhp":100,"mp":40,"maxmp":50,"pwd":"0123456789abcdef","familiar":"0","equipment":{"hat":"{{wornHat}}","weapon":"0"},"effects":{} }"""));
        _kol.On("POST inv_equip.php", (_, form) =>
        {
            if (form.Contains("action=equip") && form.Contains("whichitem=2624"))
            {
                wornHat = "2624";
                return FakeKol.Html("<html><body>You equip an item: bat hat.</body></html>");
            }
            if (form.Contains("action=unequip") && form.Contains("type=hat"))
            {
                wornHat = "0";
                return FakeKol.Html("<html><body>Item unequipped.</body></html>");
            }
            return FakeKol.Html("");
        });
        var (eCode, eJson, eErr) = await RunAsync("equip", "--role", "main", "--item", "2624", "--execute");
        Assert.Equal(0, eCode);
        Assert.Equal(string.Empty, eErr);
        Assert.True(eJson.GetProperty("executed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, eJson.GetProperty("problem").ValueKind);
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("inv_equip.php") && r.Form.Contains("whichitem=2624"));

        // Execute unequip
        var (ueCode, ueJson, _) = await RunAsync("equip", "--role", "main", "--unequip", "hat", "--execute");
        Assert.Equal(0, ueCode);
        Assert.True(ueJson.GetProperty("executed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, ueJson.GetProperty("problem").ValueKind);
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("inv_equip.php") && r.Form.Contains("action=unequip") && r.Form.Contains("type=hat"));
    }

    [Fact]
    public async Task Outfit_list_wear_custom_and_save_respect_read_only_preview_and_execute()
    {
        _kol.On("GET inventory.php", OutfitsHtml);
        _kol.On("POST inv_equip.php", "<html><body>You put on an outfit.</body></html>")
            .On("POST inv_equip.php", "<html><body>Your custom outfit has been saved.</body></html>");

        // --list is read-only
        var (lCode, lJson, lErr) = await RunAsync("outfit", "--role", "main", "--list");
        Assert.Equal(0, lCode);
        Assert.Equal(string.Empty, lErr);
        Assert.True(lJson.GetProperty("readOnly").GetBoolean());
        Assert.Equal(2, lJson.GetProperty("outfits").GetArrayLength());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");

        // --wear custom negative ID preview (0 POSTs)
        var (wpCode, wpJson, _) = await RunAsync("outfit", "--role", "main", "--wear", "-1");
        Assert.Equal(0, wpCode);
        Assert.True(wpJson.GetProperty("previewOnly").GetBoolean());
        Assert.Equal(-1, wpJson.GetProperty("outfitId").GetInt32());
        Assert.True(wpJson.GetProperty("isCustom").GetBoolean());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");

        // --wear by name execute
        var (weCode, weJson, _) = await RunAsync("outfit", "--role", "main", "--wear", "Item Farm", "--execute");
        Assert.Equal(0, weCode);
        Assert.True(weJson.GetProperty("executed").GetBoolean());
        Assert.Equal(-1, weJson.GetProperty("outfitId").GetInt32());
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Form.Contains("whichoutfit=-1"));

        // --save preview sends no new POST
        var postsBefore = _kol.Requests.Count(r => r.Method == "POST");
        var (spCode, spJson, _) = await RunAsync("outfit", "--role", "main", "--save", "Meat Run");
        Assert.Equal(0, spCode);
        Assert.True(spJson.GetProperty("previewOnly").GetBoolean());
        Assert.Equal(postsBefore, _kol.Requests.Count(r => r.Method == "POST"));

        // --save execute sends customoutfit POST
        var (seCode, seJson, _) = await RunAsync("outfit", "--role", "main", "--save", "Meat Run", "--execute");
        Assert.Equal(0, seCode);
        Assert.True(seJson.GetProperty("executed").GetBoolean());
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Form.Contains("action=customoutfit") && r.Form.Contains("outfitname=Meat+Run"));
    }

    [Fact]
    public async Task Familiar_list_use_equip_unequip_and_use_item_work_with_preview_and_execute()
    {
        var famEquip = "0";
        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(
            $$"""{"name":"Tester","playerid":"1001","level":13,"meat":5000,"adventures":40,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"pwd":"0123456789abcdef","familiar":"15","equipment":{"familiarequip":"{{famEquip}}"},"effects":{} }"""));
        _kol.On("GET familiar.php", TerrariumHtml);
        _kol.On("POST familiar.php", (_, _) => FakeKol.Html("<html><body>You take Lucky with you.</body></html>"))
            .On("POST familiar.php", (_, _) => { famEquip = "9824"; return FakeKol.Html("<html><body>You equip Sparkles with the amulet coin.</body></html>"); })
            .On("POST familiar.php", (_, _) => { famEquip = "0"; return FakeKol.Html("<html><body>Item unequipped.</body></html>"); });
        _kol.On("POST inv_use.php", "<html><body>You use the seal tooth.</body></html>");

        // familiar --list
        var (lCode, lJson, _) = await RunAsync("familiar", "--role", "main", "--list");
        Assert.Equal(0, lCode);
        Assert.True(lJson.GetProperty("readOnly").GetBoolean());
        Assert.Equal(2, lJson.GetProperty("familiars").GetArrayLength());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");

        // familiar --use by name preview -> 0 POSTs
        var (upCode, upJson, _) = await RunAsync("familiar", "--role", "main", "--use", "Leprechaun");
        Assert.Equal(0, upCode);
        Assert.True(upJson.GetProperty("previewOnly").GetBoolean());
        Assert.Equal(2, upJson.GetProperty("familiarId").GetInt32());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");

        // familiar --use --execute
        var (ueCode, _, _) = await RunAsync("familiar", "--role", "main", "--use", "2", "--execute");
        Assert.Equal(0, ueCode);
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("familiar.php") && r.Form.Contains("newfam=2"));

        // familiar --equip --execute
        var (feCode, _, _) = await RunAsync("familiar", "--role", "main", "--equip", "amulet coin", "--execute");
        Assert.Equal(0, feCode);
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("familiar.php") && r.Form.Contains("action=equip") && r.Form.Contains("whichfam=15"));

        // familiar --unequip --execute
        var (fuCode, _, _) = await RunAsync("familiar", "--role", "main", "--unequip", "--execute");
        Assert.Equal(0, fuCode);
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("familiar.php") && r.Form.Contains("action=unequip") && r.Form.Contains("famid=15"));

        // use preview & execute (set fresh inventory queue right before use so before=2, after=1)
        var postsBeforeUse = _kol.Requests.Count(r => r.Method == "POST");
        var (usePCode, usePJson, _) = await RunAsync("use", "--role", "main", "--item", "seal tooth", "--qty", "1");
        Assert.Equal(0, usePCode);
        Assert.True(usePJson.GetProperty("previewOnly").GetBoolean());
        Assert.Equal(2, usePJson.GetProperty("itemId").GetInt32());
        Assert.Equal(postsBeforeUse, _kol.Requests.Count(r => r.Method == "POST"));

        _kol.On("GET api.php?what=inventory", """{"2":2}""")
            .On("GET api.php?what=inventory", """{"2":1}""");
        var (useECode, useEJson, _) = await RunAsync("use", "--role", "main", "--item", "2", "--qty", "1", "--execute");
        Assert.Equal(0, useECode);
        Assert.True(useEJson.GetProperty("executed").GetBoolean());
        Assert.Equal(1, useEJson.GetProperty("used").GetInt32());
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("inv_use.php") && r.Form.Contains("whichitem=2"));
    }

    [Fact]
    public async Task Maximize_preview_is_strictly_read_only_and_execute_applies_ordered_steps()
    {
        // Current: no hat; Inventory: bat hat (#2624, Item Drop: +5, Mox: 75). Character base Mox = 100.
        var wornHat = "0";
        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(
            $$"""{"name":"Tester","playerid":"1001","level":13,"meat":5000,"adventures":40,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"muscle":"120","rawmuscle":"10000","mysticality":"120","rawmysticality":"10000","moxie":"120","rawmoxie":"10000","pwd":"0123456789abcdef","familiar":"0","equipment":{"hat":"{{wornHat}}"},"effects":{},"skills":[]}"""));
        _kol.On("GET api.php?what=inventory", """{"2624":1}""");
        _kol.On("POST inv_equip.php", (_, _) => { wornHat = "2624"; return FakeKol.Html("<html><body>You equip an item: bat hat.</body></html>"); });

        var (pCode, pJson, pErr) = await RunAsync("maximize", "--role", "main", "--goal", "+item");
        Assert.Equal(0, pCode);
        Assert.Equal(string.Empty, pErr);
        Assert.True(pJson.GetProperty("previewOnly").GetBoolean());
        Assert.True(pJson.GetProperty("readOnly").GetBoolean());
        Assert.Equal(5, pJson.GetProperty("totalDelta").GetDecimal());
        Assert.Single(pJson.GetProperty("steps").EnumerateArray());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");

        var (eCode, eJson, eErr) = await RunAsync("maximize", "--role", "main", "--goal", "+item", "--execute");
        Assert.Equal(0, eCode);
        Assert.Equal(string.Empty, eErr);
        Assert.True(eJson.GetProperty("executed").GetBoolean());
        Assert.True(eJson.GetProperty("complete").GetBoolean());
        Assert.Equal(1, eJson.GetProperty("completedSteps").GetInt32());
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("inv_equip.php") && r.Form.Contains("whichitem=2624"));
    }

    [Fact]
    public async Task Read_only_list_and_maximize_preview_never_send_silent_login_post_when_session_expired()
    {
        const string loginHtml = "<html><body><form action=\"login.php\"><input name=\"loginname\"></form></body></html>";
        _kol.On("GET inventory.php", loginHtml);
        _kol.On("GET familiar.php", loginHtml);
        _kol.On("GET api.php?what=status", loginHtml);

        var (c1, _, _) = await RunAsync("outfit", "--role", "main", "--list");
        var (c2, _, _) = await RunAsync("familiar", "--role", "main", "--list");
        var (c3, _, _) = await RunAsync("maximize", "--role", "main", "--goal", "+item");

        Assert.NotEqual(0, c1);
        Assert.NotEqual(0, c2);
        Assert.NotEqual(0, c3);
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Equip_rejects_incompatible_slot_in_both_preview_and_execute_with_zero_posts()
    {
        var (c1, _, e1) = await RunAsync("equip", "--role", "main", "--item", "bat hat", "--slot", "pants");
        Assert.NotEqual(0, c1);
        Assert.Contains("cannot be equipped in slot Pants", e1);

        var (c2, _, e2) = await RunAsync("equip", "--role", "main", "--item", "bat hat", "--slot", "pants", "--execute");
        Assert.NotEqual(0, c2);
        Assert.Contains("cannot be equipped in slot Pants", e2);

        var (c3, _, e3) = await RunAsync("equip", "--role", "main", "--item", "seal-clubbing club", "--slot", "offhand");
        Assert.NotEqual(0, c3);
        Assert.Contains("cannot be equipped in slot OffHand", e3);

        var (c4, _, e4) = await RunAsync("equip", "--role", "main", "--item", "seal-clubbing club", "--slot", "offhand", "--execute");
        Assert.NotEqual(0, c4);
        Assert.Contains("cannot be equipped in slot OffHand", e4);

        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Ambiguous_item_name_fire_flower_is_rejected_listing_candidate_ids()
    {
        var (c1, _, e1) = await RunAsync("equip", "--role", "main", "--item", "fire flower");
        Assert.NotEqual(0, c1);
        Assert.Contains("2426", e1);
        Assert.Contains("10462", e1);

        var (c2, _, e2) = await RunAsync("use", "--role", "main", "--item", "fire flower");
        Assert.NotEqual(0, c2);
        Assert.Contains("2426", e2);
        Assert.Contains("10462", e2);

        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Maximize_execute_outputs_structured_json_and_exit_3_on_mid_sequence_exception_or_empty_body()
    {
        // Step 1: bat hat (#2624, Hat, Item Drop +5, Mox 75); Step 2: chiptune guitar (#4649, Mini-Hipster #136, Item Drop +25).
        var wornHat = "0";
        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(
            $$"""{"name":"Tester","playerid":"1001","level":13,"meat":5000,"adventures":40,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"muscle":"120","rawmuscle":"10000","mysticality":"120","rawmysticality":"10000","moxie":"120","rawmoxie":"10000","pwd":"0123456789abcdef","familiar":"136","equipment":{"hat":"{{wornHat}}"},"effects":{},"skills":[]}"""));
        _kol.On("GET api.php?what=inventory", """{"2624":1,"4649":1}""");

        // Case 1: Empty HTTP-200 body on Step 1 must stop immediately with Unclear and exit 3 (never run Step 2).
        _kol.On("POST inv_equip.php", "");
        var (uCode, uJson, _) = await RunAsync("maximize", "--role", "main", "--goal", "+item", "--execute");
        Assert.Equal(3, uCode);
        Assert.False(uJson.GetProperty("complete").GetBoolean());
        Assert.Equal(0, uJson.GetProperty("completedSteps").GetInt32());
        Assert.Equal("Unclear", uJson.GetProperty("results")[0].GetProperty("status").GetString());
        Assert.Single(uJson.GetProperty("results").EnumerateArray());

        // Case 2: Step 1 (Hat -> bat hat) succeeds; Step 2 (Familiar -> chiptune guitar) throws mid-sequence -> structured JSON + exit 3.
        _kol.On("POST inv_equip.php", (_, _) => { wornHat = "2624"; return FakeKol.Html("<html><body>You equip an item: bat hat.</body></html>"); });
        _kol.On("POST familiar.php", (_, _) => throw new HttpRequestException("simulated network drop"));

        var (code, json, _) = await RunAsync("maximize", "--role", "main", "--goal", "+item", "--execute");
        Assert.Equal(3, code);
        Assert.True(json.GetProperty("executed").GetBoolean());
        Assert.False(json.GetProperty("complete").GetBoolean());
        Assert.Equal(1, json.GetProperty("completedSteps").GetInt32());
        Assert.Equal(2, json.GetProperty("totalSteps").GetInt32());
        Assert.Contains("simulated network drop", json.GetProperty("stoppedReason").GetString());
        var results = json.GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());
        Assert.Equal("Done", results[0].GetProperty("status").GetString());
        Assert.Equal("Error", results[1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Equip_rejects_unknown_numeric_item_id_with_explicit_slot_without_posting()
    {
        var (pCode, _, pErr) = await RunAsync("equip", "--role", "main", "--item", "999999", "--slot", "pants");
        Assert.NotEqual(0, pCode);
        Assert.Contains("catalog", pErr, StringComparison.OrdinalIgnoreCase);

        var (eCode, _, eErr) = await RunAsync("equip", "--role", "main", "--item", "999999", "--slot", "pants", "--execute");
        Assert.NotEqual(0, eCode);
        Assert.Contains("catalog", eErr, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_kol.Requests);
    }

    private const string ShrineChoice781Html = """
        <html><body><b>An Overgrown Shrine (Northwest)</b>
        <form action="choice.php" method="post">
          <input type="hidden" name="whichchoice" value="781">
          <input type="hidden" name="option" value="6">
          <input class="button" type="submit" value="Step away from the altar">
        </form></body></html>
        """;

    [Theory]
    [InlineData("redirect")]
    [InlineData("choice-body")]
    [InlineData("stale-status")]
    public async Task Equip_fails_and_names_open_choice_781_instead_of_reporting_success(string mode)
    {
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":13,"meat":5000,"adventures":40,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"pwd":"0123456789abcdef","familiar":"0","equipment":{"weapon":"10","acc1":"199"},"effects":{}}""");
        _kol.On("GET main.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/choice.php"));
        _kol.On("GET choice.php", ShrineChoice781Html);
        _kol.On("POST inv_equip.php", (_, _) => mode switch
        {
            "redirect" => FakeKol.Redirect("https://www.kingdomofloathing.com/choice.php"),
            "choice-body" => FakeKol.Html(ShrineChoice781Html),
            _ => FakeKol.Html("<html><body>You equip an item: half-size scalpel.</body></html>")
        });

        var (code, json, _) = await RunAsync("equip", "--role", "main", "--item", "half-size scalpel", "--execute");
        Assert.NotEqual(0, code);
        Assert.Equal("Weapon", json.GetProperty("slot").GetString());
        Assert.Equal("Rejected", json.GetProperty("status").GetString());
        var problem = json.GetProperty("problem").GetString();
        Assert.NotNull(problem);
        Assert.Contains("choice adventure is open (781); finish it first", problem, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("stale-status")]
    public async Task Equip_fails_and_names_open_fight_when_fight_is_active(string mode)
    {
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":13,"meat":5000,"adventures":40,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"pwd":"0123456789abcdef","familiar":"0","equipment":{"weapon":"10"},"effects":{}}""");
        _kol.On("GET main.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php"));
        _kol.On("POST inv_equip.php", (_, _) => mode == "redirect"
            ? FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php")
            : FakeKol.Html("<html><body>Nothing changed.</body></html>"));

        var (code, json, _) = await RunAsync("equip", "--role", "main", "--item", "half-size scalpel", "--execute");
        Assert.NotEqual(0, code);
        var problem = json.GetProperty("problem").GetString();
        Assert.NotNull(problem);
        Assert.Contains("fight is open; finish it first", problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Equip_fails_with_clear_problem_when_slot_still_holds_old_item_and_no_encounter_is_open()
    {
        _kol.On("GET api.php?what=status",
            """{"name":"Tester","playerid":"1001","level":13,"meat":5000,"adventures":40,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"pwd":"0123456789abcdef","familiar":"0","equipment":{"weapon":"10"},"effects":{}}""");
        _kol.On("GET main.php", "<html><body>Welcome to the Kingdom of Loathing.</body></html>");
        _kol.On("POST inv_equip.php", "<html><body>You equip an item: half-size scalpel.</body></html>");

        var (code, json, _) = await RunAsync("equip", "--role", "main", "--item", "half-size scalpel", "--execute");
        Assert.NotEqual(0, code);
        Assert.Equal("Unclear", json.GetProperty("status").GetString());
        var problem = json.GetProperty("problem").GetString();
        Assert.NotNull(problem);
        Assert.Contains("not equipped in Weapon", problem, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#10", problem);
    }

    [Fact]
    public async Task Equip_accessory_without_slot_uses_free_accessory_slots_and_preview_sends_nothing()
    {
        // Preview without --execute sends zero requests.
        var (pCode, pJson, _) = await RunAsync("equip", "--role", "main", "--item", "badass belt");
        Assert.Equal(0, pCode);
        Assert.True(pJson.GetProperty("previewOnly").GetBoolean());
        Assert.Empty(_kol.Requests);

        string acc1 = "0", acc2 = "0", acc3 = "0";
        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(
            $$"""{"name":"Tester","playerid":"1001","level":13,"meat":5000,"adventures":40,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"pwd":"0123456789abcdef","familiar":"0","equipment":{"acc1":"{{acc1}}","acc2":"{{acc2}}","acc3":"{{acc3}}"},"effects":{} }"""));
        _kol.On("POST inv_equip.php", (_, form) =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(form);
            var item = q["whichitem"] ?? "0";
            switch (q["slot"])
            {
                case "1": acc1 = item; break;
                case "2": acc2 = item; break;
                case "3": acc3 = item; break;
            }
            return FakeKol.Html("<html><body>You equip an item.</body></html>");
        });

        // 1st accessory -> Accessory1
        var (c1, j1, _) = await RunAsync("equip", "--role", "main", "--item", "badass belt", "--execute");
        Assert.Equal(0, c1);
        Assert.Equal("Accessory1", j1.GetProperty("slot").GetString());
        Assert.Equal("677", acc1);

        // 2nd accessory without --slot -> Accessory2 (does not overwrite Accessory1!)
        var (c2, j2, _) = await RunAsync("equip", "--role", "main", "--item", "baconstone ring", "--execute");
        Assert.Equal(0, c2);
        Assert.Equal("Accessory2", j2.GetProperty("slot").GetString());
        Assert.Equal("677", acc1);
        Assert.Equal("718", acc2);

        // 3rd accessory without --slot -> Accessory3
        var (c3, j3, _) = await RunAsync("equip", "--role", "main", "--item", "batskin belt", "--execute");
        Assert.Equal(0, c3);
        Assert.Equal("Accessory3", j3.GetProperty("slot").GetString());
        Assert.Equal("191", acc3);

        // Explicit --slot acc1 replaces Accessory1
        var (c4, j4, _) = await RunAsync("equip", "--role", "main", "--item", "shiny ring", "--slot", "acc1", "--execute");
        Assert.Equal(0, c4);
        Assert.Equal("Accessory1", j4.GetProperty("slot").GetString());
        Assert.Equal("199", acc1);
        Assert.Equal("718", acc2);
        Assert.Equal("191", acc3);
    }
}
