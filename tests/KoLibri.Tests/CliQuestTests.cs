using System.Globalization;
using System.Text.Json;
using Xunit;

namespace KoLibri.Tests;

/// <summary>`kolibri quest council|boss|tiles` against the fake KoL: previews send nothing, execute sends exactly the allowlisted requests.</summary>
[Collection("Cli")]
public sealed class CliQuestTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-cli-quest-").FullName;
    private readonly FakeKol _kol = new();
    private readonly MemoryAccountStore _store = MemoryAccountStore.WithMain();

    public CliQuestTests()
    {
        File.WriteAllText(Path.Combine(_state, "agent-mode.json"), """{"allowUnattended":true}""");
        KolibriCli.OptionsOverride = () => new KolibriOptions
        {
            HttpHandler = _kol, AccountStore = _store, StateDirectory = _state, DisableLimiterForTests = true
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
        return (code, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default, error.ToString());
    }

    private async Task<string> MintTokenAsync()
    {
        var (code, json, _) = await RunAsync("token", "mint");
        Assert.Equal(0, code);
        return json.GetProperty("token").GetString()!;
    }

    /// <summary>Requests that are not plain status reads (api.php, charsheet.php): what the quest command really sent.</summary>
    private string[] Sent() => _kol.Requests.Where(r => !r.Path.StartsWith("/api.php", StringComparison.Ordinal) && !r.Path.StartsWith("/charsheet.php", StringComparison.Ordinal))
        .Select(r => $"{r.Method} {r.Path}").ToArray();

    // ---- allowlist ----

    [Fact]
    public void The_allowlist_names_exactly_the_quest_requests()
    {
        var q = (params string[] pairs) =>
        {
            var d = new Dictionary<string, string>();
            for (var i = 0; i < pairs.Length; i += 2) d[pairs[i]] = pairs[i + 1];
            return d;
        };
        KolibriCli.QuestRequests.Ensure("council.php", q());
        KolibriCli.QuestRequests.Ensure("bigisland.php", q("action", "bossfight", "pwd", "x"));
        KolibriCli.QuestRequests.Ensure("cobbsknob.php", q("action", "throneroom"));
        KolibriCli.QuestRequests.Ensure("tiles.php", q());
        KolibriCli.QuestRequests.Ensure("tiles.php", q("action", "jump", "whichtile", "3"));

        Assert.Throws<InvalidOperationException>(() => KolibriCli.QuestRequests.Ensure("bigisland.php", q("action", "other")));
        Assert.Throws<InvalidOperationException>(() => KolibriCli.QuestRequests.Ensure("bigisland.php", q()));
        Assert.Throws<InvalidOperationException>(() => KolibriCli.QuestRequests.Ensure("tiles.php", q("action", "jump", "whichtile", "3", "evil", "1")));
        Assert.Throws<InvalidOperationException>(() => KolibriCli.QuestRequests.Ensure("council.php", q("action", "x")));
        Assert.Throws<InvalidOperationException>(() => KolibriCli.QuestRequests.Ensure("choice.php", q()));
        Assert.Throws<InvalidOperationException>(() => KolibriCli.QuestRequests.Ensure("cobbsknob.php", q("action", "throneroom", "pwd", "x")));
    }

    // ---- previews and refusals ----

    [Theory]
    [InlineData("council")]
    [InlineData("boss", "--kind", "island-war")]
    [InlineData("tiles")]
    public async Task Previews_send_nothing(params string[] quest)
    {
        var (code, json, error) = await RunAsync(["quest", .. quest, "--role", "mallbot"]);

        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.True(json.GetProperty("previewOnly").GetBoolean());
        Assert.False(json.GetProperty("executed").GetBoolean());
        Assert.Empty(_kol.Requests);
    }

    [Theory]
    [InlineData("boss")]
    [InlineData("boss", "--kind", "dragon")]
    [InlineData("tiles", "--bogus", "1")]
    [InlineData("council", "--role", "nobody")]
    public async Task Bad_usage_exits_2_before_any_request(params string[] quest)
    {
        var (code, _, _) = await RunAsync(["quest", .. quest, "--execute", "--approval-token", "whatever"]);
        Assert.Equal(2, code);
        Assert.Empty(_kol.Requests);
    }

    [Theory]
    [InlineData("council")]
    [InlineData("tiles")]
    public async Task Execute_without_a_valid_token_sends_nothing(string command)
    {
        var (code, _, error) = await RunAsync("quest", command, "--execute");
        Assert.Equal(2, code);
        Assert.Contains("--approval-token", error);

        var (code2, _, error2) = await RunAsync("quest", command, "--execute", "--approval-token", "wrong");
        Assert.Equal(2, code2);
        Assert.Contains("approval token", error2);
        Assert.Empty(_kol.Requests);
    }

    // ---- council ----

    [Fact]
    public async Task Council_execute_visits_council_php_once_and_reports_text_and_items()
    {
        var token = await MintTokenAsync();
        _kol.On("GET council.php", """<html><head><title>Council of Loathing</title></head><body><p>Good work, adventurer!</p><p>You acquire an item: <b>bridge troll badge</b></p><p>You acquire <b>fancy hat</b> (3)</p></body></html>""");

        var (code, json, _) = await RunAsync("quest", "council", "--role", "main", "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Equal(["GET /council.php"], Sent());
        Assert.Contains("Good work, adventurer!", json.GetProperty("text").GetString());
        var acquired = json.GetProperty("acquired").EnumerateArray().ToArray();
        Assert.Equal(2, acquired.Length);
        Assert.Equal("bridge troll badge", acquired[0].GetProperty("name").GetString());
        Assert.Equal(1, acquired[0].GetProperty("quantity").GetInt32());
        Assert.Equal(3, acquired[1].GetProperty("quantity").GetInt32());
    }

    // ---- bosses ----

    private const string Won = "<html><body><!--WINWINWIN--><p>You win the fight!</p><p>You acquire an item: <b>Wartorn Medal</b></p></body></html>";
    private const string Lost = "<html><body><!--LOSELOSELOSE--><p>You lose.</p></body></html>";

    [Fact]
    public async Task Island_war_boss_already_won_on_the_first_page_is_reported_won_with_one_request()
    {
        var token = await MintTokenAsync();
        _kol.On("GET bigisland.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php")).On("GET fight.php", Won);

        var (code, json, _) = await RunAsync("quest", "boss", "--role", "main", "--kind", "island-war", "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Equal("Won", json.GetProperty("outcome").GetString());
        Assert.Equal(["GET /bigisland.php?action=bossfight&pwd=0123456789abcdef", "GET /fight.php"], Sent());
        Assert.Equal("Wartorn Medal", json.GetProperty("acquired")[0].GetProperty("name").GetString());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task A_lost_boss_fight_exits_3()
    {
        var token = await MintTokenAsync();
        _kol.On("GET bigisland.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php")).On("GET fight.php", Lost);

        var (code, json, _) = await RunAsync("quest", "boss", "--kind", "island-war", "--execute", "--approval-token", token);

        Assert.Equal(3, code);
        Assert.Equal("Lost", json.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task An_open_boss_fight_is_fought_to_the_end_with_the_fight_action()
    {
        var token = await MintTokenAsync();
        _kol.On("GET bigisland.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php"))
            .On("GET main.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php"))
            .On("GET fight.php", ActionTests.FightRound1)
            .On("POST fight.php", ActionTests.FightWon);

        var (code, json, _) = await RunAsync("quest", "boss", "--kind", "island-war", "--fight-action", "attack", "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Equal("Won", json.GetProperty("outcome").GetString());
        Assert.Equal(1, _kol.Count("POST", "fight.php"));
        Assert.Equal(1, json.GetProperty("rounds").GetArrayLength());
    }

    [Fact]
    public async Task A_boss_fight_that_stays_open_names_the_command_to_finish_it()
    {
        var token = await MintTokenAsync();
        _kol.On("GET bigisland.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php"))
            .On("GET main.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php"))
            .On("GET fight.php", ActionTests.FightRound1)
            .On("POST fight.php", ActionTests.FightRound1);

        var (code, json, _) = await RunAsync("quest", "boss", "--kind", "island-war", "--max-fight-rounds", "2", "--execute", "--approval-token", token);

        Assert.Equal(4, code);
        Assert.Equal("Open", json.GetProperty("outcome").GetString());
        Assert.True(json.GetProperty("openFight").GetBoolean());
        Assert.Contains("adventure fight", json.GetProperty("nextCommand").GetString());
        Assert.Equal(2, _kol.Count("POST", "fight.php"));
    }

    private void Wearing(string equipment, string effects = "{}")
        => _kol.On("GET api.php?what=status", (_, _) => FakeKol.Html(_kol.StatusJson()
            .Replace("\"equipment\":{\"hat\":\"3\",\"weapon\":\"0\"}", $"\"equipment\":{equipment}", StringComparison.Ordinal)
            .Replace("\"effects\":{}", $"\"effects\":{effects}", StringComparison.Ordinal)));

    [Fact]
    public async Task Goblin_king_preview_checks_outfit_and_perfume_and_sends_no_action()
    {
        var (_, none, _) = await RunAsync("quest", "boss", "--kind", "goblin-king");
        var missing = none.GetProperty("prerequisites");
        Assert.False(missing.GetProperty("ready").GetBoolean());
        Assert.Contains("Neither the Knob Goblin Harem Girl Disguise", missing.GetProperty("warnings")[0].GetString());

        Wearing("""{"hat":"306","pants":"305"}""");
        var (_, noPerfume, _) = await RunAsync("quest", "boss", "--kind", "goblin-king");
        var harem = noPerfume.GetProperty("prerequisites");
        Assert.Equal("Knob Goblin Harem Girl Disguise", harem.GetProperty("outfit").GetString());
        Assert.False(harem.GetProperty("perfumeActive").GetBoolean());
        Assert.Contains("Perfume", harem.GetProperty("warnings")[0].GetString());

        Wearing("""{"hat":"306","pants":"305"}""", """{"abc":["Knob Goblin Perfume",20]}""");
        var (code, ready, _) = await RunAsync("quest", "boss", "--kind", "goblin-king");
        Assert.Equal(0, code);
        Assert.True(ready.GetProperty("prerequisites").GetProperty("ready").GetBoolean());
        Assert.Empty(Sent());                                                           // only status reads
    }

    [Fact]
    public async Task Goblin_king_without_an_outfit_is_refused_before_the_request()
    {
        var token = await MintTokenAsync();
        var (code, json, _) = await RunAsync("quest", "boss", "--kind", "goblin-king", "--execute", "--approval-token", token);

        Assert.Equal(3, code);
        Assert.Equal("Refused", json.GetProperty("outcome").GetString());
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task Goblin_king_with_the_elite_guard_uniform_enters_the_throne_room_without_a_pwd()
    {
        var token = await MintTokenAsync();
        Wearing("""{"hat":"308","weapon":"310","pants":"309"}""");
        _kol.On("GET cobbsknob.php", (_, _) => FakeKol.Redirect("https://www.kingdomofloathing.com/fight.php")).On("GET fight.php", Won);

        var (code, json, _) = await RunAsync("quest", "boss", "--kind", "goblin-king", "--execute", "--approval-token", token);

        Assert.Equal(0, code);
        Assert.Equal("Won", json.GetProperty("outcome").GetString());
        Assert.Equal(["GET /cobbsknob.php?action=throneroom", "GET /fight.php"], Sent());
    }

    [Fact]
    public async Task A_boss_request_that_starts_nothing_is_not_a_win()
    {
        var token = await MintTokenAsync();
        _kol.On("GET bigisland.php", "<html><body><p>The battlefield is quiet.</p></body></html>");

        var (code, json, _) = await RunAsync("quest", "boss", "--kind", "island-war", "--execute", "--approval-token", token);

        Assert.Equal(3, code);
        Assert.Equal("NoFight", json.GetProperty("outcome").GetString());
        Assert.Contains("battlefield is quiet", json.GetProperty("text").GetString());
    }

    // ---- tiles ----

    private const string Letters = "BANANAS";

    /// <summary>A 7x9 board; the row <paramref name="active"/> has class 'cell', the others 'cell greyed' (greyed ones without a link).</summary>
    private static string TilesPage(int active, int[]? columns = null)
    {
        var html = new System.Text.StringBuilder("<html><body><table class='tiles'>");
        for (var row = 0; row < 7; row++)
        {
            html.Append("<tr>");
            var target = Letters[6 - row];
            var targetColumn = columns?[row] ?? (row * 2 + 1) % 9;
            for (var column = 0; column < 9; column++)
            {
                var letter = column == targetColumn ? target : "QZWXYVU"[(row + column) % 7];
                var tile = $"<img src='tile.gif' alt='Tile labeled \"{letter}\"' title='Tile labeled \"{letter}\"'>";
                html.Append(row == active
                    ? $"<td class='cell'><a href='tiles.php?action=jump&whichtile={column}'>{tile}</a></td>"
                    : $"<td class='cell greyed'>{tile}</td>");
            }
            html.Append("</tr>\n");
        }
        return html.Append("</table></body></html>").ToString();
    }

    [Fact]
    public void The_board_parser_reads_letters_and_the_active_row_and_picks_the_letter_bottom_to_top()
    {
        var board = KolibriCli.ParseTiles(TilesPage(active: 6));
        Assert.NotNull(board);
        Assert.Equal(6, board!.ActiveRow);
        Assert.Equal(7, board.Rows.Length);
        Assert.All(board.Rows, r => Assert.Equal(9, r.Length));
        var next = KolibriCli.NextTile(board);
        Assert.Equal((6, 'B', (6 * 2 + 1) % 9), next);

        var top = KolibriCli.NextTile(KolibriCli.ParseTiles(TilesPage(active: 0))!);
        Assert.Equal('S', top!.Value.Letter);

        Assert.Null(KolibriCli.ParseTiles("<html><body>no tiles</body></html>"));
        Assert.Null(KolibriCli.ParseTiles(TilesPage(active: 6).Replace("cell greyed", "cell")));      // more than one active row
    }

    [Fact]
    public async Task The_solver_clicks_the_right_columns_bottom_to_top_and_ends_on_choice_125()
    {
        var token = await MintTokenAsync();
        var columns = new[] { 0, 8, 4, 1, 7, 2, 5 };                     // per row, top to bottom
        var pages = new Queue<string>(Enumerable.Range(0, 7).Select(i => TilesPage(6 - i, columns)));
        pages.Enqueue("""<html><body><b>No Visible Means of Support</b><form action="choice.php"><input type="hidden" name="whichchoice" value="125"></form></body></html>""");
        _kol.On("GET tiles.php", (_, _) => FakeKol.Html(pages.Dequeue()));

        var (code, json, error) = await RunAsync("quest", "tiles", "--role", "main", "--execute", "--approval-token", token);

        Assert.True(code == 0, error + json);
        Assert.Equal("Solved", json.GetProperty("outcome").GetString());
        Assert.Equal(7, json.GetProperty("jumps").GetInt32());
        Assert.Equal(
            new[] { "GET /tiles.php" }.Concat(Enumerable.Range(0, 7).Select(i => $"GET /tiles.php?action=jump&whichtile={columns[6 - i]}")),
            Sent());
        var letters = json.GetProperty("clicks").EnumerateArray().Select(c => c.GetProperty("letter").GetString());
        Assert.Equal("BANANAS".Select(c => c.ToString()), letters);
        Assert.Contains("choice submit --role main --choice 125 --option 3", json.GetProperty("nextCommand").GetString());
    }

    [Fact]
    public async Task The_solver_stops_at_once_on_squish()
    {
        var token = await MintTokenAsync();
        var pages = new Queue<string>([TilesPage(6), TilesPage(5), "<html><body><b>Squish!</b> You are flattened.</body></html>", TilesPage(4)]);
        _kol.On("GET tiles.php", (_, _) => FakeKol.Html(pages.Dequeue()));

        var (code, json, _) = await RunAsync("quest", "tiles", "--execute", "--approval-token", token);

        Assert.Equal(3, code);
        Assert.Equal("Squish", json.GetProperty("outcome").GetString());
        Assert.Equal(2, json.GetProperty("jumps").GetInt32());
        Assert.Equal(3, Sent().Length);                                    // the page and two jumps; the third jump never happens
        Assert.Single(pages);
    }

    [Fact]
    public async Task A_page_that_is_not_the_board_stops_without_clicking()
    {
        var token = await MintTokenAsync();
        _kol.On("GET tiles.php", "<html><body><p>You are not at the tiles.</p></body></html>");

        var (code, json, _) = await RunAsync("quest", "tiles", "--execute", "--approval-token", token);

        Assert.Equal(4, code);
        Assert.Equal("Unparsed", json.GetProperty("outcome").GetString());
        Assert.Equal(["GET /tiles.php"], Sent());
    }

    [Fact]
    public async Task Quest_help_is_listed()
    {
        var (code, _, _) = await RunAsync("quest", "--help");
        Assert.Equal(0, code);
        Assert.Empty(_kol.Requests);
    }
}
