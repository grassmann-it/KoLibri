using System.Globalization;
using System.Text.Json;
using Xunit;

namespace KoLibri.Tests;

/// <summary>
/// Quest-CLI hardening (live 2026-12-12): free turtle choices (329, 942) are clicked through without tripping the counter rule,
/// an idle location is no "Complete", and choice documents carry the page text.
/// </summary>
[Collection("Cli")]
public sealed class CliAdventureHardeningTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-cli-hardening-").FullName;
    private readonly FakeKol _kol = new();
    private readonly MemoryAccountStore _store = MemoryAccountStore.WithMain();

    public CliAdventureHardeningTests()
    {
        File.WriteAllText(Path.Combine(_state, "agent-mode.json"), """{"allowUnattended":true}""");
        KolibriCli.OptionsOverride = () => new KolibriOptions
        {
            HttpHandler = _kol, AccountStore = _store, StateDirectory = _state, DisableLimiterForTests = true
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
        var (code, json, _) = await Capture(() => KolibriCli.RunAsync(["token", "mint"], _ => null));
        Assert.Equal(0, code);
        return json.GetProperty("token").GetString()!;
    }

    private Task<(int Code, JsonElement Json, string Error)> Run(params string[] args) => Capture(() => KolibriCli.AdventureCommandAsync(args));

    private const string Fight = """<html><body><span id="monname" monsterid="123">skeleton</span><form action="fight.php" method="post"><input type="hidden" name="onturn" value="1"><button name="action" value="attack">Attack</button></form></body></html>""";

    private static string ChoicePage(int id, string title, string text)
        => $"""<html><head><script>var pwd="0123456789abcdef0123456789abcdef";</script></head><body><b>{title}</b><p>{text}</p><form action="choice.php" method="post"><input type="hidden" name="whichchoice" value="{id}"><input type="hidden" name="pwd" value="0123456789abcdef"><input type="submit" name="option" value="1"> <input type="submit" name="option" value="2"></form></body></html>""";

    /// <summary>Adventure sequence by call number: F = fight (costs a turn when it ends), C = the given choice (no turn), N = idle page.</summary>
    private sealed class Script
    {
        public int Adventures = 50, Calls;

        public Script(FakeKol kol, string sequence, string? choicePage = null, string? idlePage = null)
        {
            kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(string.Create(CultureInfo.InvariantCulture,
                $$"""{"name":"Tester","playerid":"1001","level":7,"meat":10000,"adventures":{{Adventures}},"hp":100,"maxhp":100,"mp":40,"maxmp":50,"full":0,"fullnessmax":15,"drunk":0,"drunkmax":14,"spleen":0,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{"hat":"3","weapon":"0"},"effects":{} }""")));
            kol.On("POST adventure.php", (_, _) =>
            {
                var step = sequence[Math.Min(Calls++, sequence.Length - 1)];
                return step switch
                {
                    'F' => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php"),
                    'C' => FakeKol.Redirect("https://www.kingdomofloathing.com/choice.php"),
                    _ => FakeKol.Html(idlePage ?? "<html><head><title>Island War Battlefield</title></head><body><p>There is nobody left to fight here.</p></body></html>")
                };
            });
            kol.On("GET fight.php", (_, _) => FakeKol.Html(Fight));
            kol.On("GET choice.php", (_, _) => FakeKol.Html(choicePage ?? ChoicePage(942, "Even Tamer Than Usual", "Tame it!")));
            kol.On("POST fight.php", (_, _) =>
            {
                Adventures--;
                return FakeKol.Html("<html><body><!--WINWINWIN--><p>You win the fight!</p></body></html>");
            });
            kol.On("POST choice.php", (_, _) => FakeKol.Html("<html><body><b>Tamed</b><p>It is now a friend.</p></body></html>"));
        }
    }

    [Theory]
    [InlineData(942, "Even Tamer Than Usual")]
    [InlineData(329, "Don't Be Alarmed, Now")]
    public async Task A_free_turtle_choice_between_two_fights_is_clicked_through_and_the_run_completes(int choiceId, string title)
    {
        var token = await MintTokenAsync();
        var script = new Script(_kol, "FCFF", ChoicePage(choiceId, title, "A turtle."));

        var (code, json, error) = await Run("run", "--location", "439", "--max-turns", "3", "--execute", "--approval-token", token);

        Assert.True(code == 0, error + json);
        Assert.Equal("Complete", json.GetProperty("stopReason").GetString());
        Assert.Equal(3, json.GetProperty("turnsDone").GetInt32());                  // the free choice is no turn
        Assert.Equal(47, script.Adventures);
        Assert.Equal(4, _kol.Count("POST", "adventure.php"));
        var auto = Assert.Single(json.GetProperty("autoChoices").EnumerateArray());
        Assert.Equal(choiceId.ToString(CultureInfo.InvariantCulture), auto.GetProperty("choiceId").GetString());
        Assert.Equal(1, auto.GetProperty("option").GetInt32());
        Assert.Equal("BuiltIn", auto.GetProperty("source").GetString());
        Assert.Contains(_kol.Requests, r => r.Method == "POST" && r.Path == "/choice.php" && r.Form.Contains("option=1"));
    }

    [Fact]
    public async Task Stop_on_turtle_still_stops_at_the_free_turtle_choice()
    {
        var token = await MintTokenAsync();
        _ = new Script(_kol, "FCFF", ChoicePage(942, "Even Tamer Than Usual", "Tame it!"));

        var (code, json, _) = await Run("run", "--location", "439", "--max-turns", "3", "--stop-on-turtle", "--execute", "--approval-token", token);

        Assert.Equal(4, code);
        Assert.Equal("NeedsDecision", json.GetProperty("stopReason").GetString());
        Assert.Equal("942", json.GetProperty("needsDecision").GetProperty("choiceId").GetString());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST" && r.Path == "/choice.php");
    }

    [Fact]
    public async Task An_idle_page_without_a_turn_stops_with_no_progress_instead_of_complete()
    {
        var token = await MintTokenAsync();
        var script = new Script(_kol, "N");

        var (code, json, _) = await Run("run", "--location", "132", "--max-turns", "5", "--execute", "--approval-token", token);

        Assert.Equal(4, code);
        Assert.Equal("NoProgress", json.GetProperty("stopReason").GetString());
        Assert.Equal(0, json.GetProperty("turnsDone").GetInt32());
        Assert.Equal(50, script.Adventures);
        Assert.Equal(1, _kol.Count("POST", "adventure.php"));                           // no endless loop
        var detail = json.GetProperty("detail").GetString()!;
        Assert.Contains("Island War Battlefield", detail);
        Assert.Contains("nobody left to fight", detail);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("openFight").ValueKind);
    }

    [Fact]
    public async Task No_progress_after_real_turns_keeps_the_real_turns_in_the_count()
    {
        var token = await MintTokenAsync();
        _ = new Script(_kol, "FFN");

        var (code, json, _) = await Run("run", "--location", "132", "--max-turns", "5", "--execute", "--approval-token", token);

        Assert.Equal(4, code);
        Assert.Equal("NoProgress", json.GetProperty("stopReason").GetString());
        Assert.Equal(2, json.GetProperty("turnsDone").GetInt32());
        Assert.Equal(3, _kol.Count("POST", "adventure.php"));
    }

    [Fact]
    public async Task Needs_decision_carries_the_plain_page_text_without_scripts_or_the_session_hash()
    {
        var token = await MintTokenAsync();
        _ = new Script(_kol, "C", ChoicePage(580, "Hidden Heart", "The door shows a <b>lightning-tailed</b> guy &amp; more."));

        var (code, json, _) = await Run("run", "--location", "280", "--execute", "--approval-token", token);

        Assert.Equal(4, code);
        var text = json.GetProperty("needsDecision").GetProperty("text").GetString()!;
        Assert.Contains("lightning-tailed guy & more.", text);
        Assert.DoesNotContain("<", text);
        Assert.DoesNotContain("pwd", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0123456789abcdef", text);
    }

    [Fact]
    public async Task Choice_pending_and_submit_carry_the_page_text()
    {
        var token = await MintTokenAsync();
        var submitted = false;
        _kol.On("GET main.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/choice.php"))
            .On("GET choice.php", (_, _) => FakeKol.Html(submitted
                ? ChoicePage(584, "Unconfusing Buttons", "Four buttons.")
                : ChoicePage(580, "Hidden Heart", "The door shows a lightning-tailed guy.")))
            .On("POST choice.php", (_, _) => { submitted = true; return FakeKol.Redirect("https://www.kingdomofloathing.com/choice.php"); });

        var (code, json, _) = await Capture(() => KolibriCli.RunAsync(["choice", "pending", "--role", "main"], _ => null));
        Assert.Equal(4, code);
        var result = json.GetProperty("result");
        Assert.Contains("lightning-tailed guy", result.GetProperty("text").GetString());
        Assert.Equal("Hidden Heart", result.GetProperty("title").GetString());

        var (submitCode, submit, _) = await Capture(() => KolibriCli.RunAsync(
            ["choice", "submit", "--role", "main", "--choice", "580", "--option", "2", "--execute", "--approval-token", token], _ => null));
        Assert.Equal(0, submitCode);
        var next = submit.GetProperty("next");
        Assert.Equal("584", next.GetProperty("choiceId").GetString());
        Assert.Contains("Four buttons.", next.GetProperty("text").GetString());
    }

    [Fact]
    public void Plain_text_strips_markup_decodes_entities_hides_the_hash_and_truncates()
    {
        var html = "<html><head><style>b{color:red}</style><script>var x = 1;</script></head><body><b>Door</b><br>Tom &amp; Jerry<!-- c --> pwd=0123456789abcdef0123456789abcdef <p>" + new string('x', 3000) + "</p></body></html>";
        var text = PageText.Plain(html, 100);
        Assert.StartsWith("Door Tom & Jerry", text);
        Assert.DoesNotContain("0123456789abcdef", text);
        Assert.DoesNotContain("color", text);
        Assert.EndsWith("…", text);
        Assert.True(text.Length <= 100);
        Assert.Equal("", PageText.Plain(null));
    }
}
