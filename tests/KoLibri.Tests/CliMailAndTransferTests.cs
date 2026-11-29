using System.Net;
using System.Text.Json;
using System.Web;
using Xunit;

namespace KoLibri.Tests;

/// <summary>Offline tests for `mail`/`kmail` and `transfer` CLI commands (FakeKol only; zero network).</summary>
[Collection("Cli")]
public sealed class CliMailAndTransferTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-cli-mail-").FullName;
    private readonly FakeKol _kol = new();
    private readonly MemoryAccountStore _store = new();

    private string _mainName = "koschka";
    private int _mainPlayerId = 1001;
    private long _mainMeat = 500_000;
    private string _mainInventory = "{}";

    private string _botName = "The Wolf of Mall Street";
    private int _botPlayerId = 2002;
    private long _botMeat = 5_000_000;
    private string _botInventory = "{}";

    public CliMailAndTransferTests()
    {
        _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("main"), _mainName, _mainPlayerId, null, Array.Empty<string>()),
            "PHPSESSID=maincookie", null, null), CancellationToken.None).GetAwaiter().GetResult();
        _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("mallbot"), _botName, _botPlayerId, null, Array.Empty<string>()),
            "PHPSESSID=botcookie", null, null), CancellationToken.None).GetAwaiter().GetResult();

        _kol.On("GET api.php?what=status", (req, _) =>
        {
            var isBot = IsBotRequest(req);
            var name = isBot ? _botName : _mainName;
            var pid = isBot ? _botPlayerId : _mainPlayerId;
            var meat = isBot ? _botMeat : _mainMeat;
            var pwd = isBot ? "abcdef0123456789" : "0123456789abcdef";
            return FakeKol.Html($$"""{"name":"{{name}}","playerid":"{{pid}}","level":15,"meat":{{meat}},"adventures":100,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"full":0,"fullnessmax":15,"drunk":0,"drunkmax":19,"spleen":0,"spleenmax":15,"pwd":"{{pwd}}","familiar":"0","equipment":{},"effects":{} }""");
        });
        _kol.On("GET api.php?what=inventory", (req, _) =>
            FakeKol.Html(IsBotRequest(req) ? _botInventory : _mainInventory));

        KolibriCli.GuardedOptionsOverride = extraGuard => new KolibriOptions
        {
            HttpHandler = _kol,
            AccountStore = _store,
            StateDirectory = _state,
            ActionGuard = extraGuard,
            DisableLimiterForTests = true
        };
        AgentGuard.TokenRootOverride = Path.Combine(_state, "token");
        File.WriteAllText(Path.Combine(_state, "agent-mode.json"), """{"allowUnattended":true}""");
    }

    public void Dispose()
    {
        KolibriCli.GuardedOptionsOverride = null;
        AgentGuard.TokenRootOverride = null;
        AgentGuard.ConfirmOverride = null;
    }

    private static bool IsBotRequest(HttpRequestMessage request)
        => request.Headers.TryGetValues("Cookie", out var values)
           && values.Any(v => v.Contains("PHPSESSID=botcookie", StringComparison.Ordinal));

    private static async Task<(int Code, JsonElement Json, string Error)> RunCliAsync(params string[] args)
        => await RunCliWithEnvAsync(_ => null, args);

    private static async Task<(int Code, JsonElement Json, string Error)> RunCliWithEnvAsync(Func<string, string?> env, params string[] args)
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
        var json = text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default;
        return (code, json, error.ToString());
    }

    private static async Task<string> MintTokenAsync()
    {
        var (code, json, _) = await RunCliAsync("token", "mint");
        Assert.Equal(0, code);
        return json.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Mail_inbox_decodes_item_and_meat_attachments_using_game_data()
    {
        _kol.On("GET messages.php", """
            <b>Messages: Inbox, page 1 (1 - 1 of 1)</b>
            <td valign=top><input type=checkbox name="555"><b>From:</b> The Wolf of Mall Street<br>
            <b>Date:</b> Sunday 10:00<br>Special delivery!<br>
            <center><table class="item" style="float: none" rel="id=10881&s=0&q=0&d=1&g=0&t=1&n=2&m=0&p=0&u=."><tr><td><img src="https://d2uyhvukfffg5a.cloudfront.net/itemimages/11clover.gif" alt="11-leaf clover" onClick='descitem(856495232)'></td><td>You acquire <b>2 11-leaf clovers</b></td></tr></table></center>
            <center><table class="item" style="float: none"><tr><td><img src="/images/itemimages/leaf.gif" onClick='descitem(169088498)'></td><td>You acquire <b>3 inflammable leaves</b></td></tr></table></center>
            <center><table><tr><td><img src="/images/itemimages/meat.gif" height=30 width=30 alt="Meat"></td><td>You gain 25,000 Meat.</td></tr></table></center>
            </td><b>X</b>
            """);

        var (code, json, _) = await RunCliAsync("kmail", "inbox", "--role", "main");

        Assert.Equal(0, code);
        Assert.Equal("Inbox", json.GetProperty("folder").GetString());
        var entry = Assert.Single(json.GetProperty("entries").EnumerateArray());
        Assert.Equal("555", entry.GetProperty("id").GetString());
        Assert.Equal("Special delivery!", entry.GetProperty("text").GetString());
        Assert.Equal(25_000L, entry.GetProperty("meat").GetInt64());
        var items = entry.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal("10881", items[0].GetProperty("itemId").GetString());
        Assert.Equal("11-leaf clover", items[0].GetProperty("name").GetString());
        Assert.Equal(2, items[0].GetProperty("quantity").GetInt32());
        Assert.Equal("11341", items[1].GetProperty("itemId").GetString());
        Assert.Equal("inflammable leaf", items[1].GetProperty("name").GetString());
        Assert.Equal(3, items[1].GetProperty("quantity").GetInt32());
    }

    [Fact]
    public async Task Mail_send_previews_by_default_and_handles_colons_in_item_names()
    {
        _mainInventory = """{"11801":2,"10881":5}""";

        var (code, json, _) = await RunCliAsync(
            "mail", "send", "--role", "main", "--to", "The Wolf of Mall Street",
            "--item", "dedigitizer schematic: trojan horseshoe",
            "--item", "10881:all",
            "--meat", "10000", "--reserve", "400000", "--text", "loot");

        Assert.Equal(0, code);
        Assert.False(json.GetProperty("executed").GetBoolean());
        Assert.True(json.GetProperty("ready").GetBoolean());
        Assert.Equal(1, json.GetProperty("batchCount").GetInt32());
        Assert.Equal(490_000L, json.GetProperty("senderMeatAfter").GetInt64());
        var batch = json.GetProperty("batches")[0];
        var items = batch.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal("10881", items[0].GetProperty("itemId").GetString());
        Assert.Equal(5, items[0].GetProperty("quantity").GetInt32());
        Assert.Equal("11801", items[1].GetProperty("itemId").GetString());
        Assert.Equal(1, items[1].GetProperty("quantity").GetInt32());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Mail_send_rejects_missing_or_wrong_approval_token_before_any_http()
    {
        await MintTokenAsync();

        var (c1, _, e1) = await RunCliAsync("mail", "send", "--role", "main", "--to", "Friend", "--text", "hi", "--execute");
        Assert.Equal(2, c1);
        Assert.Contains("approval-token", e1, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_kol.Requests);

        var (c2, _, e2) = await RunCliAsync("mail", "send", "--role", "main", "--to", "Friend", "--text", "hi", "--execute", "--approval-token", "wrong-token");
        Assert.Equal(2, c2);
        Assert.Contains("approval-token", e2, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Mail_send_blocks_untradeable_items_insufficient_inventory_and_reserve_breach()
    {
        // #5048 is "worthless trinket"? Use #2134 or check a known untradeable item: #4778 or #675 ("Hermit permit" is tradeable; #43 "worthless trinket" is untradeable!)
        _mainInventory = """{"43":2,"10881":1}""";

        var (c1, j1, _) = await RunCliAsync("mail", "send", "--role", "main", "--to", "Friend", "--item", "43:1");
        Assert.Equal(3, c1);
        Assert.Equal("UntradeableItem", j1.GetProperty("reason").GetString());

        var (c2, j2, _) = await RunCliAsync("mail", "send", "--role", "main", "--to", "Friend", "--item", "10881:5");
        Assert.Equal(3, c2);
        Assert.Equal("InsufficientInventory", j2.GetProperty("reason").GetString());

        var (c3, j3, _) = await RunCliAsync("mail", "send", "--role", "main", "--to", "Friend", "--meat", "600000");
        Assert.Equal(3, c3);
        Assert.Equal("InsufficientMeat", j3.GetProperty("reason").GetString());

        var (c4, j4, _) = await RunCliAsync("mail", "send", "--role", "main", "--to", "Friend", "--meat", "200000", "--reserve", "400000");
        Assert.Equal(3, c4);
        Assert.Equal("ReserveBreached", j4.GetProperty("reason").GetString());

        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Mail_send_chunks_more_than_11_items_across_batches_with_meat_on_batch_1_only_and_logs_audit()
    {
        var token = await MintTokenAsync();
        // 13 tradeable items: 10881 + 12 tradeable tiny plastics (969..980)
        var ids = new[] { 969, 970, 971, 972, 973, 974, 975, 976, 977, 978, 979, 980, 10881 };
        _mainInventory = "{" + string.Join(",", ids.Select(id => $"\"{id}\":2")) + "}";
        _kol.On("POST sendmessage.php", "<center>Message sent.</center>");

        var args = new List<string>
        {
            "mail", "send", "--role", "main", "--to", "The Wolf of Mall Street",
            "--meat", "50000", "--text", "weekly haul", "--execute", "--approval-token", token
        };
        foreach (var id in ids)
        {
            args.Add("--item");
            args.Add($"{id}:all");
        }

        var (code, json, _) = await RunCliAsync(args.ToArray());

        Assert.Equal(0, code);
        Assert.True(json.GetProperty("sent").GetBoolean());
        Assert.Equal(2, json.GetProperty("batchCount").GetInt32());
        Assert.Equal(2, json.GetProperty("batchesSent").GetInt32());

        var posts = _kol.Requests.Where(r => r.Method == "POST" && r.Path.Contains("sendmessage.php")).ToArray();
        Assert.Equal(2, posts.Length);

        var form1 = HttpUtility.ParseQueryString(posts[0].Form);
        Assert.Equal("The Wolf of Mall Street", form1["towho"]);
        Assert.Equal("50000", form1["sendmeat"]);
        Assert.Equal("weekly haul (1/2)", form1["message"]);
        Assert.Equal("969", form1["whichitem1"]);
        Assert.Equal("2", form1["howmany1"]);
        Assert.Equal("979", form1["whichitem11"]);
        Assert.Null(form1["whichitem12"]);

        var form2 = HttpUtility.ParseQueryString(posts[1].Form);
        Assert.Equal("The Wolf of Mall Street", form2["towho"]);
        Assert.Null(form2["sendmeat"]);
        Assert.Equal("weekly haul (2/2)", form2["message"]);
        Assert.Equal("980", form2["whichitem1"]);
        Assert.Equal("10881", form2["whichitem2"]);
        Assert.Null(form2["whichitem3"]);

        var auditPath = Path.Combine(_state, "audit.jsonl");
        Assert.True(File.Exists(auditPath));
        var auditText = File.ReadAllText(auditPath);
        Assert.Contains("SendMail", auditText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Mail_send_stops_immediately_on_unclear_batch_without_retrying_or_sending_remaining_batches()
    {
        var token = await MintTokenAsync();
        var ids = Enumerable.Range(969, 13).ToArray();
        _mainInventory = "{" + string.Join(",", ids.Select(id => $"\"{id}\":1")) + "}";
        _kol.On("POST sendmessage.php", (_, _) => FakeKol.Html("<html>500 oops</html>", HttpStatusCode.InternalServerError));

        var args = new List<string>
        {
            "mail", "send", "--role", "main", "--to", "The Wolf of Mall Street",
            "--execute", "--approval-token", token
        };
        foreach (var id in ids)
        {
            args.Add("--item");
            args.Add(id.ToString());
        }

        var (code, json, _) = await RunCliAsync(args.ToArray());

        Assert.Equal(4, code);
        Assert.True(json.GetProperty("unclear").GetBoolean());
        Assert.Equal(1, json.GetProperty("batchesAttempted").GetInt32());
        Assert.Equal(0, json.GetProperty("batchesSent").GetInt32());
        Assert.Equal(1, _kol.Count("POST", "sendmessage.php"));
    }

    [Fact]
    public async Task Transfer_resolves_live_recipient_sends_all_tiny_plastics_and_blocks_same_account()
    {
        var token = await MintTokenAsync();
        // 969 = tiny plastic spookyraven? All 969..971 are tradeable tiny plastics; 10881 = 11-leaf clover (not tiny plastic)
        _mainInventory = """{"969":3,"970":1,"971":2,"10881":5}""";
        _kol.On("POST sendmessage.php", "<center>Message sent.</center>");

        // Preview first
        var (pCode, pJson, _) = await RunCliAsync(
            "transfer", "--from", "main", "--to", "mallbot", "--all-tiny-plastics", "--meat", "10000", "--reserve", "100000");
        Assert.Equal(0, pCode);
        Assert.False(pJson.GetProperty("executed").GetBoolean());
        Assert.Equal("The Wolf of Mall Street", pJson.GetProperty("to").GetString());
        Assert.Equal("2002", pJson.GetProperty("toPlayerId").GetString());
        Assert.Equal(3, pJson.GetProperty("totalDistinctItems").GetInt32());
        Assert.Equal(6, pJson.GetProperty("totalItemQuantity").GetInt32());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");

        // Execute
        var (eCode, eJson, _) = await RunCliAsync(
            "transfer", "--from", "main", "--to", "mallbot", "--all-tiny-plastics", "--meat", "10000", "--reserve", "100000",
            "--execute", "--approval-token", token);
        Assert.Equal(0, eCode);
        Assert.True(eJson.GetProperty("sent").GetBoolean());
        var post = Assert.Single(_kol.Requests, r => r.Method == "POST" && r.Path.Contains("sendmessage.php"));
        var form = HttpUtility.ParseQueryString(post.Form);
        Assert.Equal("The Wolf of Mall Street", form["towho"]);
        Assert.Equal("10000", form["sendmeat"]);
        Assert.Equal("969", form["whichitem1"]);
        Assert.Equal("3", form["howmany1"]);
        Assert.Equal("970", form["whichitem2"]);
        Assert.Equal("1", form["howmany2"]);
        Assert.Equal("971", form["whichitem3"]);
        Assert.Equal("2", form["howmany3"]);
        Assert.Null(form["whichitem4"]);

        // Same role refused before HTTP
        _kol.Requests.Clear();
        var (sameRoleCode, _, _) = await RunCliAsync("transfer", "--from", "main", "--to", "main", "--meat", "100");
        Assert.Equal(2, sameRoleCode);
        Assert.Empty(_kol.Requests);

        // Same live PlayerId across roles refused before POST
        _botPlayerId = _mainPlayerId;
        var (sameAccountCode, sameAccountJson, _) = await RunCliAsync("transfer", "--from", "main", "--to", "mallbot", "--meat", "100");
        Assert.Equal(3, sameAccountCode);
        Assert.Equal("SameAccount", sameAccountJson.GetProperty("reason").GetString());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Mail_save_and_delete_validate_ids_preview_and_execute_with_token()
    {
        var token = await MintTokenAsync();
        _kol.On("POST messages.php", "<html>ok</html>");

        // Invalid id exits 2 before HTTP
        var (badIdCode, _, _) = await RunCliAsync("mail", "save", "--id", "abc");
        Assert.Equal(2, badIdCode);
        Assert.Empty(_kol.Requests);

        // Invalid folder exits 2 before HTTP
        var (badFolderCode, _, _) = await RunCliAsync("mail", "delete", "--id", "123", "--folder", "pvp");
        Assert.Equal(2, badFolderCode);
        Assert.Empty(_kol.Requests);

        // Preview sends zero HTTP
        var (savePrevCode, savePrevJson, _) = await RunCliAsync("mail", "save", "--id", "12345");
        Assert.Equal(0, savePrevCode);
        Assert.False(savePrevJson.GetProperty("executed").GetBoolean());
        Assert.Empty(_kol.Requests);

        // Execute save
        var (saveExecCode, saveExecJson, _) = await RunCliAsync("mail", "save", "--id", "12345", "--execute", "--approval-token", token);
        Assert.Equal(0, saveExecCode);
        Assert.True(saveExecJson.GetProperty("saved").GetBoolean());
        Assert.Equal(1, _kol.Count("POST", "messages.php"));

        // Execute delete from Saved
        var (delExecCode, delExecJson, _) = await RunCliAsync("mail", "delete", "--id", "12345", "--folder", "saved", "--execute", "--approval-token", token);
        Assert.Equal(0, delExecCode);
        Assert.True(delExecJson.GetProperty("deleted").GetBoolean());
        Assert.Equal("Saved", delExecJson.GetProperty("folder").GetString());
        Assert.Equal(2, _kol.Count("POST", "messages.php"));
    }

    [Fact]
    public async Task Agent_guard_blocks_mail_send_and_transfer_execute_without_terminal_confirmation()
    {
        var token = await MintTokenAsync();
        File.Delete(Path.Combine(_state, "agent-mode.json"));
        AgentGuard.ConfirmOverride = _ => null;

        var (c1, _, e1) = await RunCliWithEnvAsync(k => k == "KOLIBRI_AGENT" ? "1" : null,
            "mail", "send", "--role", "main", "--to", "Friend", "--text", "hi", "--execute", "--approval-token", token);
        Assert.Equal(3, c1);
        Assert.Contains("Agent mode", e1, StringComparison.OrdinalIgnoreCase);

        var (c2, _, e2) = await RunCliWithEnvAsync(k => k == "KOLIBRI_AGENT" ? "1" : null,
            "transfer", "--from", "main", "--to", "mallbot", "--meat", "100", "--execute", "--approval-token", token);
        Assert.Equal(3, c2);
        Assert.Contains("Agent mode", e2, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(_kol.Requests);
    }
}
