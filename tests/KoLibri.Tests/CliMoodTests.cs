using System.Text.Json;
using KoLibri.Extras;
using Xunit;

namespace KoLibri.Tests;

[Collection("Cli")]
public sealed class CliMoodTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-cli-mood-").FullName;
    private readonly FakeKol _kol = new();
    private MemoryAccountStore _store = MemoryAccountStore.WithMain();

    public CliMoodTests()
    {
        File.WriteAllText(Path.Combine(_state, "agent-mode.json"), """{"allowUnattended":true}""");
        KolibriCli.OptionsOverride = () => new KolibriOptions
        {
            HttpHandler = _kol,
            AccountStore = _store,
            StateDirectory = _state,
            DataDirectory = RepoData(),
            DisableLimiterForTests = true
        };
        AgentGuard.TokenRootOverride = Path.Combine(_state, "token");
    }

    public void Dispose()
    {
        KolibriCli.OptionsOverride = null;
        AgentGuard.TokenRootOverride = null;
        AgentGuard.ConfirmOverride = null;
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

    private static async Task<(int Code, JsonElement Json, string Error)> RunCli(Func<string, string?> env, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var (oldOut, oldErr) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try { code = await KolibriCli.RunAsync(args, env); }
        finally { Console.SetOut(oldOut); Console.SetError(oldErr); }
        var text = output.ToString().Trim();
        return (code, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default, error.ToString());
    }

    private static Task<(int Code, JsonElement Json, string Error)> RunCli(params string[] args)
        => RunCli(_ => null, args);

    private async Task<string> MintTokenAsync()
    {
        var (code, json, _) = await RunCli("token", "mint");
        Assert.Equal(0, code);
        return json.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Mood_list_add_remove_clear_are_local_with_zero_http_requests_and_reject_rest()
    {
        var (c1, j1, _) = await RunCli("mood", "list", "--role", "main");
        Assert.Equal(0, c1);
        Assert.Equal(0, j1.GetProperty("entries").GetArrayLength());

        var (cRest, _, errRest) = await RunCli("mood", "add", "--role", "main", "--effect", "Polka of Plenty", "--step", "rest");
        Assert.Equal(2, cRest);
        Assert.Contains("Resting is not allowed", errRest);

        var (cAdd, jAdd, _) = await RunCli("mood", "add", "--role", "main", "--effect", "Polka of Plenty", "--min-turns", "7", "--step", "skill:The Polka of Plenty");
        Assert.Equal(0, cAdd);
        Assert.Equal(63, jAdd.GetProperty("entry").GetProperty("effectId").GetInt32());
        Assert.Equal(6006, jAdd.GetProperty("entry").GetProperty("id").GetInt32());

        var (cAdd2, jAdd2, _) = await RunCli("mood", "add", "--role", "main", "--effect", "Empathy", "--min-turns", "10", "--action", "cast Empathy of the Newt");
        Assert.Equal(0, cAdd2);
        Assert.Equal(2, jAdd2.GetProperty("entries").GetArrayLength());

        var (cRm, jRm, _) = await RunCli("mood", "remove", "--role", "main", "--effect", "Polka of Plenty");
        Assert.Equal(0, cRm);
        Assert.True(jRm.GetProperty("removed").GetBoolean());
        Assert.Equal(1, jRm.GetProperty("entries").GetArrayLength());

        var (cClr, jClr, _) = await RunCli("mood", "clear", "--role", "main");
        Assert.Equal(0, cClr);
        Assert.True(jClr.GetProperty("cleared").GetBoolean());
        Assert.Equal(0, jClr.GetProperty("entries").GetArrayLength());

        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Mood_apply_preview_sends_zero_posts_and_no_login_post_when_session_is_expired()
    {
        MoodStore.ForAccount(_state, "main").Save(new MoodProfile("default",
            [new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006)]));

        var (code, json, _) = await RunCli("mood", "apply", "--role", "main");
        Assert.Equal(0, code);
        Assert.True(json.GetProperty("previewOnly").GetBoolean());
        Assert.False(json.GetProperty("executed").GetBoolean());
        Assert.Equal("needs-cast", json.GetProperty("entries")[0].GetProperty("verdict").GetString());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");

        // Expired session with stored password must NOT POST login.php on preview!
        _kol.Requests.Clear();
        _store = new MemoryAccountStore();
        await _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("main"), "Tester", 1001, null, Array.Empty<string>()),
            "PHPSESSID=expired", "secret-pass", DateTimeOffset.UtcNow.AddHours(-1)), default);
        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Redirect("/login.php"));

        var (expCode, _, _) = await RunCli("mood", "apply", "--role", "main");
        Assert.NotEqual(0, expCode);
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Mood_apply_execute_casts_and_returns_0_or_3_and_respects_agent_guard()
    {
        MoodStore.ForAccount(_state, "main").Save(new MoodProfile("default",
            [new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006)]));

        // Agent guard blocks --execute with Exit 3 when allowUnattended is absent
        File.Delete(Path.Combine(_state, "agent-mode.json"));
        AgentGuard.ConfirmOverride = _ => null;
        try
        {
            var (guardCode, _, guardErr) = await RunCli(
                k => k == "KOLIBRI_AGENT" ? "1" : null,
                "mood", "apply", "--role", "main", "--execute");
            Assert.Equal(3, guardCode);
            Assert.Contains("Agent mode", guardErr);
            Assert.Empty(_kol.Requests);
        }
        finally
        {
            AgentGuard.ConfirmOverride = null;
        }

        // Re-enable unattended for execute test
        File.WriteAllText(Path.Combine(_state, "agent-mode.json"), """{"allowUnattended":true}""");
        var buffed = false;
        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(buffed
            ? _kol.StatusJson().Replace("\"effects\":{}", "\"effects\":{\"e0\":[\"Polka of Plenty\",5]}")
            : _kol.StatusJson()));
        _kol.On("POST runskillz.php", (_, _) =>
        {
            buffed = true;
            return FakeKol.Html("<html><body>You acquire an effect: Polka of Plenty</body></html>");
        });

        var (okCode, okJson, _) = await RunCli("mood", "apply", "--role", "main", "--execute");
        Assert.Equal(0, okCode);
        Assert.True(okJson.GetProperty("executed").GetBoolean());
        Assert.True(okJson.GetProperty("satisfied").GetBoolean());
        Assert.Equal(1, okJson.GetProperty("steps").GetArrayLength());

        // When buff cannot be cast (0 MP) -> Exit 3
        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(_kol.StatusJson().Replace("\"mp\":40", "\"mp\":0")));
        var (failCode, failJson, _) = await RunCli("mood", "apply", "--role", "main", "--execute");
        Assert.Equal(3, failCode);
        Assert.False(failJson.GetProperty("satisfied").GetBoolean());
        Assert.Contains("Not enough MP", failJson.GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task Adventure_run_mood_preview_execute_and_positional_ambiguity()
    {
        MoodStore.ForAccount(_state, "main").Save(new MoodProfile("farm",
            [new MoodEntry(63, "Polka of Plenty", 5, MoodStepKind.Cast, 6006)]));

        // Ambiguous positional: --mood 113 without --location/--adventure -> Exit 2, 0 HTTP requests
        var (ambCode, _, ambErr) = await RunCli("adventure", "run", "--mood", "113");
        Assert.Equal(2, ambCode);
        Assert.Contains("Ambiguous", ambErr);
        Assert.Empty(_kol.Requests);

        // Explicit --location allows --mood farm -> normalized to --mood-profile farm, preview uses 0 HTTP requests
        var (prevCode, prevJson, _) = await RunCli("adventure", "run", "--location", "113", "--mood", "farm");
        Assert.Equal(0, prevCode);
        Assert.True(prevJson.GetProperty("previewOnly").GetBoolean());
        Assert.Equal("farm", prevJson.GetProperty("mood").GetProperty("profile").GetString());
        Assert.Equal(1, prevJson.GetProperty("mood").GetProperty("entries").GetArrayLength());
        Assert.Empty(_kol.Requests);

        // Execute with --mood-profile farm maintains buff before adventuring
        var buffed = false;
        _kol.StatusAdventures = 10;
        _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(buffed
            ? _kol.StatusJson().Replace("\"effects\":{}", "\"effects\":{\"e0\":[\"Polka of Plenty\",5]}")
            : _kol.StatusJson()));
        _kol.On("POST runskillz.php", (_, _) =>
        {
            buffed = true;
            return FakeKol.Html("<html><body>You acquire an effect: Polka of Plenty</body></html>");
        });
        _kol.On("POST adventure.php", (_, _) =>
        {
            _kol.StatusAdventures--;
            return FakeKol.Html("<html><body><b>A Quiet Room</b><p>You rest a moment.</p></body></html>");
        });

        var token = await MintTokenAsync();
        var (execCode, execJson, _) = await RunCli(
            "adventure", "run", "--location", "113", "--max-turns", "1", "--mood", "farm",
            "--execute", "--approval-token", token);
        Assert.Equal(0, execCode);
        Assert.True(execJson.GetProperty("executed").GetBoolean());
        Assert.Equal("farm", execJson.GetProperty("mood").GetProperty("profile").GetString());
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("runskillz.php"));
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("adventure.php"));
    }

    [Fact]
    public async Task Mood_remove_rejects_ambiguous_effect_name_even_when_present_in_profile_until_numeric_id_given()
    {
        // #597 is one of 6 "A Little Bit Evil" effects in the catalog
        var (addCode, addJson, _) = await RunCli(
            "mood", "add", "--role", "main", "--effect", "597", "--min-turns", "5", "--step", "item:seal eyeball");
        Assert.Equal(0, addCode);
        Assert.Equal(597, addJson.GetProperty("entry").GetProperty("effectId").GetInt32());
        Assert.Equal("A Little Bit Evil", addJson.GetProperty("entry").GetProperty("effectName").GetString());

        var (ambCode, _, ambErr) = await RunCli(
            "mood", "remove", "--role", "main", "--effect", "A Little Bit Evil");
        Assert.Equal(2, ambCode);
        Assert.Contains("Ambiguous", ambErr);
        Assert.Contains("597", ambErr);

        // Entry #597 is still intact
        var (listCode, listJson, _) = await RunCli("mood", "list", "--role", "main");
        Assert.Equal(0, listCode);
        Assert.Equal(1, listJson.GetProperty("entries").GetArrayLength());

        // Removing by numeric ID succeeds
        var (rmCode, rmJson, _) = await RunCli("mood", "remove", "--role", "main", "--effect", "597");
        Assert.Equal(0, rmCode);
        Assert.True(rmJson.GetProperty("removed").GetBoolean());
        Assert.Equal(0, rmJson.GetProperty("entries").GetArrayLength());
    }
}
