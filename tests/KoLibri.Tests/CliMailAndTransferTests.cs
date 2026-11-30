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
    private string _mainPlayerId = "1001";
    private long _mainMeat = 500_000;
    private string _mainInventory = "{}";

    private string _botName = "The Wolf of Mall Street";
    private string _botPlayerId = "2002";
    private long _botMeat = 5_000_000;
    private string _botInventory = "{}";

    public CliMailAndTransferTests()
    {
        _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("main"), _mainName, 1001, null, Array.Empty<string>()),
            "PHPSESSID=maincookie", null, null), CancellationToken.None).GetAwaiter().GetResult();
        _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("mallbot"), _botName, 2002, null, Array.Empty<string>()),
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

    private static Task<(int Code, JsonElement Json, string Error)> RunCliAsync(params string[] args)
        => RunCliWithEnvAsync(_ => null, args);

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
    public async Task Mail_inbox_decodes_fallbacks_merges_positive_ids_preserves_unknowns_and_outbox_skips_attachments()
    {
        _kol.On("GET messages.php", (req, _) =>
        {
            if (req.RequestUri!.Query.Contains("box=Outbox", StringComparison.OrdinalIgnoreCase))
            {
                return FakeKol.Html("""
                    <b>Messages: Outbox, page 1 (1 - 1 of 1)</b>
                    <td valign=top><input type=checkbox name="701"><b>To:</b> Friend<br>
                    <b>Date:</b> Sunday 11:00<br>Sent note<br>
                    <table class="item" rel="id=10881&n=2"><tr><td><img src="/images/itemimages/11clover.gif" onClick='descitem(856495232)'></td><td>You acquire <b>2 11-leaf clovers</b></td></tr></table>
                    </td><b>X</b>
                    """);
            }

            return FakeKol.Html("""
                <b>Messages: Inbox, page 1 (1 - 1 of 1)</b>
                <td valign=top><input type=checkbox name="555"><b>From:</b> The Wolf of Mall Street<br>
                <b>Date:</b> Sunday 10:00<br>Special delivery!<br>
                <center><table class="item" rel="id=10881&n=2"><tr><td><img src="/images/itemimages/11clover.gif" alt="11-leaf clover" onClick='descitem(856495232)'></td><td>You acquire <b>2 11-leaf clovers</b></td></tr></table></center>
                <center><table class="item"><tr><td><img src="/images/itemimages/11clover.gif" onClick='descitem(856495232)'></td><td>You acquire an item: <b>11-leaf clover</b></td></tr></table></center>
                <center><table class="item"><tr><td><img src="/images/itemimages/tooth.gif" onClick='descitem(999999999)'></td><td>You acquire <b>2 seal teeth</b></td></tr></table></center>
                <center><table class="item"><tr><td><img src="/images/itemimages/mystery1.gif" onClick='descitem(999999991)'></td><td>You acquire an item: <b>Unlisted Relic Alpha</b></td></tr></table></center>
                <center><table class="item"><tr><td><img src="/images/itemimages/mystery2.gif" onClick='descitem(999999992)'></td><td>You acquire an item: <b>Unlisted Relic Beta</b></td></tr></table></center>
                <center><table><tr><td><img src="/images/itemimages/meat.gif" height=30 width=30 alt="Meat"></td><td>You gain 25,000 Meat.</td></tr></table></center>
                </td><b>X</b>
                """);
        });

        var (code, json, _) = await RunCliAsync("kmail", "inbox", "--role", "main");
        Assert.Equal(0, code);
        Assert.Equal("Inbox", json.GetProperty("folder").GetString());
        Assert.False(json.GetProperty("hasNextPage").GetBoolean());
        var entry = Assert.Single(json.GetProperty("entries").EnumerateArray());
        Assert.Equal("555", entry.GetProperty("id").GetString());
        Assert.Equal("Special delivery!", entry.GetProperty("text").GetString());
        Assert.Equal(25_000L, entry.GetProperty("meat").GetInt64());

        var items = entry.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(4, items.Length);
        // Merged 2 + 1 via ID and DescId
        Assert.Equal("10881", items[0].GetProperty("itemId").GetString());
        Assert.Equal("11-leaf clover", items[0].GetProperty("name").GetString());
        Assert.Equal(3, items[0].GetProperty("quantity").GetInt32());
        // Plural name fallback when descitem is unknown
        Assert.Equal("2", items[1].GetProperty("itemId").GetString());
        Assert.Equal("seal tooth", items[1].GetProperty("name").GetString());
        Assert.Equal(2, items[1].GetProperty("quantity").GetInt32());
        // Two unresolved id=0 items preserved independently
        Assert.Equal("0", items[2].GetProperty("itemId").GetString());
        Assert.Equal("Unlisted Relic Alpha", items[2].GetProperty("name").GetString());
        Assert.Equal("0", items[3].GetProperty("itemId").GetString());
        Assert.Equal("Unlisted Relic Beta", items[3].GetProperty("name").GetString());

        // Outbox does not parse received attachments
        var (outCode, outJson, _) = await RunCliAsync("mail", "outbox", "--role", "main");
        Assert.Equal(0, outCode);
        var outEntry = Assert.Single(outJson.GetProperty("entries").EnumerateArray());
        Assert.Empty(outEntry.GetProperty("items").EnumerateArray());
        Assert.Equal(0L, outEntry.GetProperty("meat").GetInt64());
    }

    [Fact]
    public async Task Mail_inbox_fails_instead_of_reporting_empty_on_unrecognized_page()
    {
        _kol.On("GET messages.php", "<html><body>Temporary server glitch</body></html>");

        var (code, _, err) = await RunCliAsync("mail", "inbox", "--role", "main");

        Assert.Equal(1, code);
        Assert.Contains("unrecognized", err, StringComparison.OrdinalIgnoreCase);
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

    [Theory]
    [InlineData("mail", "send", "--role", "main", "--to", "Friend", "--text", "hi", "--execute")]
    [InlineData("mail", "save", "--role", "main", "--id", "12345", "--execute")]
    [InlineData("mail", "delete", "--role", "main", "--id", "12345", "--execute")]
    [InlineData("transfer", "--from", "main", "--to", "mallbot", "--meat", "100", "--execute")]
    public async Task All_four_execute_paths_return_exit_2_on_missing_or_wrong_token_even_under_agent_mode(params string[] baseArgs)
    {
        await MintTokenAsync();
        File.Delete(Path.Combine(_state, "agent-mode.json"));
        AgentGuard.ConfirmOverride = _ => null;

        var (c1, _, e1) = await RunCliWithEnvAsync(k => k == "KOLIBRI_AGENT" ? "1" : null, baseArgs);
        Assert.Equal(2, c1);
        Assert.Contains("approval-token", e1, StringComparison.OrdinalIgnoreCase);

        var withWrong = baseArgs.Concat(["--approval-token", "wrong-token"]).ToArray();
        var (c2, _, e2) = await RunCliWithEnvAsync(k => k == "KOLIBRI_AGENT" ? "1" : null, withWrong);
        Assert.Equal(2, c2);
        Assert.Contains("approval-token", e2, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Mail_send_blocks_untradeable_insufficient_reserve_conflicting_all_and_large_totals()
    {
        _mainInventory = """{"43":2,"969":3,"10881":1}""";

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

        // --all-tiny-plastics combined with an unsatisfied explicit quantity must NOT silently send 3
        var (c5, j5, _) = await RunCliAsync("transfer", "--from", "main", "--to", "mallbot", "--all-tiny-plastics", "--item", "969:10");
        Assert.Equal(3, c5);
        Assert.Equal("InsufficientInventory", j5.GetProperty("reason").GetString());

        // Repeated quantities exceeding Int32.MaxValue refuse cleanly with Exit 3 instead of OverflowException Exit 1
        var (c6, j6, _) = await RunCliAsync("mail", "send", "--role", "main", "--to", "Friend", "--item", "10881:2000000000", "--item", "10881:2000000000");
        Assert.Equal(3, c6);
        Assert.Equal("InsufficientInventory", j6.GetProperty("reason").GetString());

        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Mail_send_chunks_more_than_11_items_with_meat_on_batch_1_and_logs_each_batch_to_audit()
    {
        var token = await MintTokenAsync();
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
        var auditLines = File.ReadAllLines(auditPath).Where(l => l.Contains("SendMail", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.True(auditLines.Length >= 2, $"Expected at least 2 SendMail audit entries, got {auditLines.Length}.");
    }

    [Fact]
    public async Task Mail_send_preserves_confirmed_prefix_when_batch_2_refuses_or_throws_session_expired()
    {
        var token = await MintTokenAsync();
        // 23 items -> 3 batches (11 + 11 + 1)
        var ids = Enumerable.Range(969, 23).ToArray();
        _mainInventory = "{" + string.Join(",", ids.Select(id => $"\"{id}\":1")) + "}";

        // Case 0: Batch 1 HTTP 400 Refused (nothing sent) -> Exit 3, partial: false, stops before Batch 2
        _kol.On("POST sendmessage.php", (_, _) => FakeKol.Html("<html>bad request</html>", HttpStatusCode.BadRequest));

        var args = new List<string>
        {
            "mail", "send", "--role", "main", "--to", "The Wolf of Mall Street",
            "--meat", "1000", "--execute", "--approval-token", token
        };
        foreach (var id in ids)
        {
            args.Add("--item");
            args.Add(id.ToString());
        }

        var (cFirstRefused, jFirstRefused, _) = await RunCliAsync(args.ToArray());
        Assert.Equal(3, cFirstRefused);
        Assert.True(jFirstRefused.GetProperty("refused").GetBoolean());
        Assert.False(jFirstRefused.GetProperty("partial").GetBoolean());
        Assert.Equal(1, jFirstRefused.GetProperty("batchesAttempted").GetInt32());
        Assert.Equal(0, jFirstRefused.GetProperty("batchesSent").GetInt32());
        Assert.Equal(1, _kol.Count("POST", "sendmessage.php"));

        // Case 1: Batch 1 Sent, Batch 2 HTTP 400 Refused (partial delivery!) -> Exit 4 (NOT 3), stops before Batch 3
        _kol.Requests.Clear();
        _kol.On("POST sendmessage.php", "<center>Message sent.</center>");
        _kol.On("POST sendmessage.php", (_, _) => FakeKol.Html("<html>bad request</html>", HttpStatusCode.BadRequest));

        var (cRefused, jRefused, _) = await RunCliAsync(args.ToArray());
        Assert.Equal(4, cRefused);
        Assert.True(jRefused.GetProperty("refused").GetBoolean());
        Assert.True(jRefused.GetProperty("partial").GetBoolean());
        Assert.Equal(2, jRefused.GetProperty("batchesAttempted").GetInt32());
        Assert.Equal(1, jRefused.GetProperty("batchesSent").GetInt32());
        Assert.Equal("Sent", jRefused.GetProperty("batches")[0].GetProperty("status").GetString());
        Assert.Equal("Refused", jRefused.GetProperty("batches")[1].GetProperty("status").GetString());
        Assert.Equal(2, _kol.Count("POST", "sendmessage.php"));

        // Case 2: Batch 1 Sent, Batch 2 redirects to login.php (SessionExpiredException) -> Exit 4 with Batch 1 still reported
        _kol.Requests.Clear();
        _kol.On("POST sendmessage.php", "<center>Message sent.</center>");
        _kol.On("POST sendmessage.php", (_, _) => FakeKol.Redirect("/login.php"));

        var (cExpired, jExpired, _) = await RunCliAsync(args.ToArray());
        Assert.Equal(4, cExpired);
        Assert.True(jExpired.GetProperty("unclear").GetBoolean());
        Assert.True(jExpired.GetProperty("partial").GetBoolean());
        Assert.Equal(2, jExpired.GetProperty("batchesAttempted").GetInt32());
        Assert.Equal(1, jExpired.GetProperty("batchesSent").GetInt32());
        Assert.Equal("Sent", jExpired.GetProperty("batches")[0].GetProperty("status").GetString());
        Assert.Equal("Unclear", jExpired.GetProperty("batches")[1].GetProperty("status").GetString());
        Assert.Equal(2, _kol.Count("POST", "sendmessage.php"));
    }

    [Fact]
    public async Task Mail_send_and_transfer_block_with_exit_3_when_sender_lock_is_already_held()
    {
        var token = await MintTokenAsync();
        var lockPath = Path.Combine(_state, "mail-send-main.lock");
        using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var (c1, j1, _) = await RunCliAsync("mail", "send", "--role", "main", "--to", "Friend", "--meat", "100", "--execute", "--approval-token", token);
        Assert.Equal(3, c1);
        Assert.True(j1.GetProperty("locked").GetBoolean());
        Assert.Equal("MailSendLockHeld", j1.GetProperty("reason").GetString());

        var (c2, j2, _) = await RunCliAsync("transfer", "--from", "main", "--to", "mallbot", "--meat", "100", "--execute", "--approval-token", token);
        Assert.Equal(3, c2);
        Assert.True(j2.GetProperty("locked").GetBoolean());
        Assert.Equal("MailSendLockHeld", j2.GetProperty("reason").GetString());

        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Transfer_verifies_both_live_identities_blocks_third_player_cookie_and_sends_tiny_plastics()
    {
        var token = await MintTokenAsync();
        _mainInventory = """{"969":3,"970":1,"971":2,"10881":5}""";
        _kol.On("POST sendmessage.php", "<center>Message sent.</center>");

        // Blocker regression: mallbot cookie belongs to third player #3003 -> refused BEFORE any POST even on --execute!
        _botPlayerId = "3003";
        _botName = "Stranger";
        var (mismatchCode, mismatchJson, _) = await RunCliAsync(
            "transfer", "--from", "main", "--to", "mallbot", "--meat", "10000", "--execute", "--approval-token", token);
        Assert.Equal(3, mismatchCode);
        Assert.Equal("AccountIdentityMismatch", mismatchJson.GetProperty("reason").GetString());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");

        // Missing live PlayerId -> refused BEFORE any POST!
        _botPlayerId = "";
        _botName = "The Wolf of Mall Street";
        var (missingIdCode, missingIdJson, _) = await RunCliAsync(
            "transfer", "--from", "main", "--to", "mallbot", "--meat", "10000", "--execute", "--approval-token", token);
        Assert.Equal(3, missingIdCode);
        Assert.Equal("IdentityUnverified", missingIdJson.GetProperty("reason").GetString());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");

        // Restore valid mallbot identity
        _botPlayerId = "2002";
        _botName = "The Wolf of Mall Street";
        _kol.Requests.Clear();

        // Preview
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

        // Same live AND stored PlayerId across both roles -> SameAccount refusal before POST
        await _store.SaveAsync(new AccountRecord(
            new Account(new AccountId("mallbot"), _mainName, 1001, null, Array.Empty<string>()),
            "PHPSESSID=botcookie", null, null), CancellationToken.None);
        _botPlayerId = _mainPlayerId;
        _botName = _mainName;
        var (sameAccountCode, sameAccountJson, _) = await RunCliAsync("transfer", "--from", "main", "--to", "mallbot", "--meat", "100");
        Assert.Equal(3, sameAccountCode);
        Assert.Equal("SameAccount", sameAccountJson.GetProperty("reason").GetString());
        Assert.DoesNotContain(_kol.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Mail_save_and_delete_validate_ids_and_verify_outcome_via_mailbox_readback()
    {
        var token = await MintTokenAsync();
        var inboxIds = new HashSet<string>(StringComparer.Ordinal) { "12345" };
        var savedIds = new HashSet<string>(StringComparer.Ordinal);
        var failReadback = false;
        var refuseChange = false;

        _kol.On("GET messages.php", (req, _) =>
        {
            if (failReadback)
                return FakeKol.Html("<html>unexpected garbage</html>");
            var isSaved = req.RequestUri!.Query.Contains("box=Saved", StringComparison.OrdinalIgnoreCase);
            var folder = isSaved ? "Saved" : "Inbox";
            var ids = isSaved ? savedIds : inboxIds;
            if (ids.Count == 0)
                return FakeKol.Html($"<b>Messages: {folder}, page 1 (0 messages)</b><p>There are no messages in this mailbox.</p>");
            var rows = string.Concat(ids.Select(id =>
                $"<td valign=top><input type=checkbox name=\"{id}\"><b>From:</b> Sender<br><b>Date:</b> Sunday<br>Body {id}</td>"));
            return FakeKol.Html($"<b>Messages: {folder}, page 1 (1 - {ids.Count} of {ids.Count})</b>{rows}<b>X</b>");
        });
        _kol.On("POST messages.php", (_, form) =>
        {
            if (!refuseChange)
            {
                var parsed = HttpUtility.ParseQueryString(form);
                var action = parsed["the_action"];
                var box = parsed["box"];
                foreach (var key in parsed.AllKeys.OfType<string>())
                {
                    if (!key.StartsWith("sel", StringComparison.OrdinalIgnoreCase)) continue;
                    var id = key[3..];
                    if (id.Length == 0 || !id.All(char.IsAsciiDigit)) continue;
                    if (action == "save" && box == "Inbox" && inboxIds.Remove(id))
                        savedIds.Add(id);
                    else if (action == "delete" && box == "Saved")
                        savedIds.Remove(id);
                }
            }
            return FakeKol.Html("<html>ok</html>");
        });

        // Invalid id & folder exit 2 before HTTP
        var (badIdCode, _, _) = await RunCliAsync("mail", "save", "--id", "abc");
        Assert.Equal(2, badIdCode);
        var (badFolderCode, _, _) = await RunCliAsync("mail", "delete", "--id", "123", "--folder", "pvp");
        Assert.Equal(2, badFolderCode);
        Assert.Empty(_kol.Requests);

        // Preview sends zero HTTP
        var (savePrevCode, savePrevJson, _) = await RunCliAsync("mail", "save", "--id", "12345");
        Assert.Equal(0, savePrevCode);
        Assert.False(savePrevJson.GetProperty("executed").GetBoolean());
        Assert.Empty(_kol.Requests);

        // Missing ID in Inbox refuses BEFORE POST (Exit 3)
        var (missingCode, missingJson, _) = await RunCliAsync("mail", "save", "--id", "99999", "--execute", "--approval-token", token);
        Assert.Equal(3, missingCode);
        Assert.Equal("MessageNotFound", missingJson.GetProperty("reason").GetString());
        Assert.Equal(0, _kol.Count("POST", "messages.php"));

        // Server silently refuses save (message stays in Inbox) -> Exit 3 StillInInbox
        refuseChange = true;
        var (stillCode, stillJson, _) = await RunCliAsync("mail", "save", "--id", "12345", "--execute", "--approval-token", token);
        Assert.Equal(3, stillCode);
        Assert.False(stillJson.GetProperty("saved").GetBoolean());
        Assert.Equal("StillInInbox", stillJson.GetProperty("reason").GetString());

        // Verified save -> Exit 0
        refuseChange = false;
        var (saveExecCode, saveExecJson, _) = await RunCliAsync("mail", "save", "--id", "12345", "--execute", "--approval-token", token);
        Assert.Equal(0, saveExecCode);
        Assert.True(saveExecJson.GetProperty("saved").GetBoolean());
        Assert.True(saveExecJson.GetProperty("verified").GetBoolean());

        // Verified delete from Saved -> Exit 0
        var (delExecCode, delExecJson, _) = await RunCliAsync("mail", "delete", "--id", "12345", "--folder", "saved", "--execute", "--approval-token", token);
        Assert.Equal(0, delExecCode);
        Assert.True(delExecJson.GetProperty("deleted").GetBoolean());
        Assert.True(delExecJson.GetProperty("verified").GetBoolean());
        Assert.Equal("Saved", delExecJson.GetProperty("folder").GetString());

        // Read-back failure after POST -> Exit 4 Unclear
        savedIds.Add("77777");
        var getCalls = 0;
        _kol.On("GET messages.php", (_, _) =>
        {
            getCalls++;
            if (getCalls == 1)
                return FakeKol.Html("<b>Messages: Saved, page 1 (1 - 1 of 1)</b><td valign=top><input type=checkbox name=\"77777\"><b>From:</b> Sender<br><b>Date:</b> Sunday<br>Hi</td><b>X</b>");
            return FakeKol.Html("<html>unexpected garbage</html>");
        });
        var (unclearCode, unclearJson, _) = await RunCliAsync("mail", "delete", "--id", "77777", "--folder", "saved", "--execute", "--approval-token", token);
        Assert.Equal(4, unclearCode);
        Assert.True(unclearJson.GetProperty("unclear").GetBoolean());
        Assert.False(unclearJson.GetProperty("verified").GetBoolean());
    }

    [Fact]
    public async Task Agent_guard_blocks_mail_send_and_transfer_execute_with_valid_token_without_terminal_confirmation()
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
