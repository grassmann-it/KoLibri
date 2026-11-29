using System.Globalization;
using System.Text.Json;
using Xunit;

namespace KoLibri.Tests;

/// <summary>Offline tests for shop --search/--hoarding-only, shop take-back, and apply-prices limits &amp; hoarding guard.</summary>
[Collection("Cli")]
public sealed class CliShopManagerTests : IDisposable
{
    private const int MallbotPlayerId = 3856805;
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-shopmgr-").FullName;
    private readonly FakeKol _kol = new();
    private readonly MemoryAccountStore _store = MemoryAccountStore.WithMain();

    public CliShopManagerTests()
    {
        // Required on CI where stdin/stdout are redirected so AgentGuard does not fail write commands with exit 3.
        File.WriteAllText(Path.Combine(_state, "agent-mode.json"), """{"allowUnattended":true}""");
        _store.SaveAsync(new AccountRecord(new Account(new AccountId("mallbot"), "Mallbot", MallbotPlayerId, null, Array.Empty<string>()),
            "PHPSESSID=def", null, null), default).GetAwaiter().GetResult();
        KolibriCli.OptionsOverride = () => new KolibriOptions
        {
            HttpHandler = _kol,
            AccountStore = _store,
            StateDirectory = _state,
            DisableLimiterForTests = true
        };
        AgentGuard.TokenRootOverride = Path.Combine(_state, "token");
    }

    public void Dispose()
    {
        KolibriCli.OptionsOverride = null;
        AgentGuard.TokenRootOverride = null;
        try { Directory.Delete(_state, recursive: true); } catch { }
    }

    private async Task<(int Code, JsonElement Json, string Error)> Cli(params string[] args)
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

    private async Task<string> MintApprovalTokenAsync()
    {
        var (code, json, _) = await Cli("token", "mint");
        Assert.Equal(0, code);
        return json.GetProperty("token").GetString()!;
    }

    private static string ShopHtml(params (int Id, string Name, int Qty, long Price, int Limit)[] items)
    {
        var rows = string.Join("\n", items.Select(i => string.Create(CultureInfo.InvariantCulture,
            $$"""
            <tr class="deets">
              <td><input type="text" name="price[{{i.Id}}]" value="{{i.Price}}"></td>
              <td><b>{{i.Name}}</b></td>
              <td>{{i.Qty}}</td>
              <td><span class="tohide">{{i.Price:N0}}</span><input type="text" class="hideit price" name="price[{{i.Id}}]" value="{{i.Price}}"></td>
              <td><input type="text" name="limit[{{i.Id}}]" value="{{i.Limit}}"></td>
            </tr>
            """)));
        return $"""<html><body><form><input type="hidden" name="pwd" value="deadbeef">{rows}</form></body></html>""";
    }

    [Fact]
    public async Task Shop_search_and_hoarding_only_filter_listings_and_emit_isHoarding()
    {
        _kol.On("GET backoffice.php", ShopHtml(
            (10881, "11-leaf clover", 4, 25_000, 0),
            (989, "tiny plastic bitchin' meatcar", 10, 17_999, 2),
            (194, "Mr. Accessory", 1, 999_999_999, 0)));

        var (allCode, allJson, _) = await Cli("shop", "--role", "mallbot");
        Assert.Equal(0, allCode);
        Assert.Equal(3, allJson.GetProperty("count").GetInt32());
        var all = allJson.GetProperty("listings").EnumerateArray().ToArray();
        Assert.False(all.Single(x => x.GetProperty("itemId").GetString() == "10881").GetProperty("isHoarding").GetBoolean());
        Assert.True(all.Single(x => x.GetProperty("itemId").GetString() == "194").GetProperty("isHoarding").GetBoolean());

        var (searchNameCode, searchNameJson, _) = await Cli("shop", "--role", "mallbot", "--search", "CLOVER");
        Assert.Equal(0, searchNameCode);
        Assert.Equal(1, searchNameJson.GetProperty("count").GetInt32());
        Assert.Equal("10881", searchNameJson.GetProperty("listings")[0].GetProperty("itemId").GetString());

        var (searchIdCode, searchIdJson, _) = await Cli("shop", "--role", "mallbot", "--search", "989");
        Assert.Equal(0, searchIdCode);
        Assert.Equal(1, searchIdJson.GetProperty("count").GetInt32());
        Assert.Equal("989", searchIdJson.GetProperty("listings")[0].GetProperty("itemId").GetString());

        var (hoardCode, hoardJson, _) = await Cli("shop", "--role", "mallbot", "--hoarding-only");
        Assert.Equal(0, hoardCode);
        Assert.Equal(1, hoardJson.GetProperty("count").GetInt32());
        Assert.Equal("194", hoardJson.GetProperty("listings")[0].GetProperty("itemId").GetString());
        Assert.True(hoardJson.GetProperty("listings")[0].GetProperty("isHoarding").GetBoolean());
    }

    [Fact]
    public async Task Shop_take_back_previews_without_post_and_executes_with_approval_token()
    {
        var (previewCode, previewJson, _) = await Cli("shop", "take-back", "--role", "mallbot", "--item", "10881", "--qty", "2");
        Assert.Equal(0, previewCode);
        Assert.True(previewJson.GetProperty("previewOnly").GetBoolean());
        Assert.False(previewJson.GetProperty("executed").GetBoolean());
        Assert.True(previewJson.GetProperty("approvalRequired").GetBoolean());
        Assert.Empty(_kol.Requests);

        // Missing token must fail before any HTTP request
        var (noTokCode, _, noTokErr) = await Cli("shop", "take-back", "--role", "mallbot", "--item", "10881", "--qty", "2", "--execute");
        Assert.Equal(2, noTokCode);
        Assert.Contains("--approval-token", noTokErr);
        Assert.Empty(_kol.Requests);

        var token = await MintApprovalTokenAsync();
        var qty = 5;
        _kol.On("GET backoffice.php", (_, _) => FakeKol.Html(ShopHtml((10881, "11-leaf clover", qty, 25_000, 0))));
        _kol.On("POST backoffice.php", (_, form) =>
        {
            var decoded = Uri.UnescapeDataString(form);
            Assert.Contains("action=removeitem", decoded);
            Assert.Contains("itemid=10881", decoded);
            Assert.Contains("qty=2", decoded);
            qty -= 2;
            return FakeKol.Html("<!-- U:ok -->");
        });

        var (execCode, execJson, execErr) = await Cli(
            "shop", "take-back", "--role", "mallbot", "--item", "10881", "--qty", "2",
            "--execute", "--approval-token", token);
        Assert.True(execCode == 0, $"Expected 0, got {execCode}. stderr={execErr}");
        Assert.True(execJson.GetProperty("executed").GetBoolean());
        var outcome = execJson.GetProperty("outcome");
        Assert.True(outcome.GetProperty("confirmed").GetBoolean());
        Assert.Equal(5, outcome.GetProperty("quantityBefore").GetInt32());
        Assert.Equal(3, outcome.GetProperty("quantityAfter").GetInt32());
        Assert.Equal(1, _kol.Count("POST", "backoffice.php"));
    }

    [Fact]
    public async Task Apply_prices_supports_optional_fourth_limit_field_including_limit_only_change()
    {
        var currentPrice = 25_000L;
        var currentLimit = 0;
        _kol.On("GET backoffice.php", (_, _) => FakeKol.Html(ShopHtml((10881, "11-leaf clover", 4, currentPrice, currentLimit))));
        _kol.On("POST backoffice.php", (_, form) =>
        {
            var decoded = Uri.UnescapeDataString(form);
            Assert.Contains("price[10881]=25000", decoded);
            Assert.Contains("limit[10881]=3", decoded);
            currentLimit = 3;
            return FakeKol.Html("<!-- U:ok -->");
        });

        // Preview first: same price, new limit -> Ready (not Hold)
        var (prevCode, prevJson, _) = await Cli("--experimental", "apply-prices", "--role", "mallbot", "--set", "10881:25000:25000:3");
        Assert.Equal(0, prevCode);
        Assert.False(prevJson.GetProperty("committed").GetBoolean());
        Assert.Equal("Ready", prevJson.GetProperty("results")[0].GetProperty("status").GetString());
        Assert.Equal(0, _kol.Count("POST", "backoffice.php"));

        // Commit pure limit change
        var (commitCode, commitJson, commitErr) = await Cli(
            "--experimental", "apply-prices", "--role", "mallbot", "--set", "10881:25000:25000:3", "--commit");
        Assert.True(commitCode == 0, $"Expected 0, got {commitCode}. stderr={commitErr}");
        Assert.True(commitJson.GetProperty("committed").GetBoolean());
        Assert.True(commitJson.GetProperty("succeeded").GetBoolean());
        var row = commitJson.GetProperty("results")[0];
        Assert.Equal("Updated", row.GetProperty("status").GetString());
        Assert.Equal(3, row.GetProperty("observedPurchaseLimit").GetInt32());
        Assert.Equal(1, _kol.Count("POST", "backoffice.php"));
    }

    [Fact]
    public async Task Apply_prices_blocks_lowering_hoarding_item_without_explicit_override_and_allows_with_flag()
    {
        var currentPrice = 999_999_999L;
        _kol.On("GET backoffice.php", (_, _) => FakeKol.Html(ShopHtml((194, "Mr. Accessory", 1, currentPrice, 0))));
        _kol.On("POST backoffice.php", (_, form) =>
        {
            var decoded = Uri.UnescapeDataString(form);
            Assert.Contains("price[194]=50000000", decoded);
            currentPrice = 50_000_000L;
            return FakeKol.Html("<!-- U:ok -->");
        });

        // Without --allow-hoarding-reprice: HoardingProtected, Exit 3, 0 POSTs even with --commit!
        var (blockedCode, blockedJson, _) = await Cli(
            "--experimental", "apply-prices", "--role", "mallbot", "--set", "194:999999999:50000000", "--commit");
        Assert.Equal(3, blockedCode);
        Assert.False(blockedJson.GetProperty("committed").GetBoolean());
        Assert.False(blockedJson.GetProperty("succeeded").GetBoolean());
        Assert.Equal("HoardingProtected", blockedJson.GetProperty("results")[0].GetProperty("status").GetString());
        Assert.Equal(0, _kol.Count("POST", "backoffice.php"));

        // With --allow-hoarding-reprice: allowed and committed!
        var (allowedCode, allowedJson, allowedErr) = await Cli(
            "--experimental", "apply-prices", "--role", "mallbot", "--set", "194:999999999:50000000",
            "--allow-hoarding-reprice", "--commit");
        Assert.True(allowedCode == 0, $"Expected 0, got {allowedCode}. stderr={allowedErr}");
        Assert.True(allowedJson.GetProperty("committed").GetBoolean());
        Assert.True(allowedJson.GetProperty("succeeded").GetBoolean());
        Assert.Equal("Updated", allowedJson.GetProperty("results")[0].GetProperty("status").GetString());
        Assert.Equal(1, _kol.Count("POST", "backoffice.php"));
    }

    [Theory]
    [InlineData("http500")]
    [InlineData("unexpected")]
    [InlineData("login")]
    public async Task Shop_take_back_returns_unclear_exit_4_when_post_verification_get_fails_or_is_unrecognized(string mode)
    {
        var token = await MintApprovalTokenAsync();
        var postDone = false;
        _kol.On("GET backoffice.php", (_, _) =>
        {
            if (!postDone)
                return FakeKol.Html(ShopHtml((10881, "11-leaf clover", 2, 25_000, 0)));
            return mode switch
            {
                "http500" => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("server error")
                },
                "login" => FakeKol.Html("""<html><body><form action="login.php"><input name="loginname"><input name="pwd" value="x"></form></body></html>"""),
                _ => FakeKol.Html("<html><body>Temporary error page without store form</body></html>")
            };
        });
        _kol.On("POST backoffice.php", (_, _) =>
        {
            postDone = true;
            return FakeKol.Html("<!-- U:ok -->");
        });

        // Take back all 2 units: an unexpected/empty page must NEVER look like Done, and a failed GET must NEVER fall back to cache and look like Rejected!
        var (code, json, err) = await Cli(
            "shop", "take-back", "--role", "mallbot", "--item", "10881", "--qty", "2",
            "--execute", "--approval-token", token);
        Assert.True(code == 4, $"Mode '{mode}': expected exit 4 (Unclear), got {code}. stderr={err}");
        Assert.True(json.GetProperty("executed").GetBoolean());
        var outcome = json.GetProperty("outcome");
        Assert.True(outcome.GetProperty("unclear").GetBoolean());
        Assert.False(outcome.GetProperty("confirmed").GetBoolean());
        Assert.Equal(1, _kol.Count("POST", "backoffice.php"));
    }

    [Fact]
    public async Task Apply_prices_rejects_price_above_999_999_999_before_any_http()
    {
        var (code, _, err) = await Cli(
            "--experimental", "apply-prices", "--role", "mallbot", "--set", "10881:25000:1000000000");
        Assert.NotEqual(0, code);
        Assert.Contains("999,999,999", err);
        Assert.Empty(_kol.Requests);
    }

    [Fact]
    public async Task Apply_prices_mixed_batch_blocks_when_expected_price_reaches_hoarding_threshold_even_if_live_price_differs()
    {
        // Live price for 194 is below 100M (95M), while ExpectedCurrentPrice is 100M (>= threshold) and NewPrice lowers it.
        _kol.On("GET backoffice.php", ShopHtml(
            (10881, "11-leaf clover", 4, 25_000, 0),
            (194, "Mr. Accessory", 1, 95_000_000, 0)));

        var (code, json, _) = await Cli(
            "--experimental", "apply-prices", "--role", "mallbot",
            "--set", "10881:25000:24000",
            "--set", "194:100000000:50000000",
            "--commit");
        Assert.Equal(3, code);
        Assert.False(json.GetProperty("committed").GetBoolean());
        Assert.False(json.GetProperty("succeeded").GetBoolean());
        var results = json.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal("Ready", results.Single(r => r.GetProperty("itemId").GetString() == "10881").GetProperty("status").GetString());
        Assert.Equal("HoardingProtected", results.Single(r => r.GetProperty("itemId").GetString() == "194").GetProperty("status").GetString());
        Assert.Equal(0, _kol.Count("POST", "backoffice.php"));
    }
}
