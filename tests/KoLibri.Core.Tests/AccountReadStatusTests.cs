using System.Net;
using KoLibri.Core.Spiel;
using Xunit;

namespace KoLibri.Core.Tests;

public sealed class AccountReadStatusTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_status_read_started_before_rejection_cannot_restore_the_cache(HttpStatusCode rejection)
    {
        using var handler = new OverlappingStatusHandler(rejection);
        using var http = new HttpClient(handler);
        var client = new KoLAccountReadClient(http, policy: new AccountReadPolicy { MinimumRequestInterval = TimeSpan.Zero })
        {
            ReadCharsheetForOrganLimits = true
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var olderRead = client.FetchStatusAsync(forceRefresh: true, cancellationToken: timeout.Token);
        await handler.CharsheetReached.Task.WaitAsync(timeout.Token);

        try
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(
                () => client.FetchStatusAsync(forceRefresh: true, cancellationToken: timeout.Token));
            Assert.Equal(rejection, error.StatusCode);
        }
        finally
        {
            handler.ReleaseCharsheet.TrySetResult();
        }

        Assert.Equal(100L, (await olderRead).Meat);
        Assert.Equal(200L, (await client.FetchStatusAsync(cancellationToken: timeout.Token)).Meat);
        Assert.Equal(3, handler.StatusRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Charsheet_rejection_reaches_the_caller_and_clears_a_fresh_status_cache(HttpStatusCode rejection)
    {
        using var handler = new CharsheetStatusHandler(rejection);
        using var http = new HttpClient(handler);
        var client = new KoLAccountReadClient(http, policy: new AccountReadPolicy { MinimumRequestInterval = TimeSpan.Zero })
        {
            ReadCharsheetForOrganLimits = true
        };
        Assert.Equal(100L, (await client.FetchStatusAsync()).Meat);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.FetchStatusAsync(forceRefresh: true));
        Assert.Equal(rejection, error.StatusCode);
        Assert.Equal(300L, (await client.FetchStatusAsync()).Meat);
        Assert.Equal(3, handler.StatusRequests);
        Assert.Equal(1, handler.CharsheetRequests);
    }

    [Fact]
    public async Task Charsheet_server_error_keeps_the_new_status_without_skills()
    {
        using var handler = new CharsheetStatusHandler(HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler);
        var client = new KoLAccountReadClient(http, policy: new AccountReadPolicy { MinimumRequestInterval = TimeSpan.Zero })
        {
            ReadCharsheetForOrganLimits = true
        };
        Assert.Equal(100L, (await client.FetchStatusAsync()).Meat);

        var status = await client.FetchStatusAsync(forceRefresh: true);
        Assert.Equal(200L, status.Meat);
        Assert.Null(status.Skills);
        Assert.False(status.IsStale);
        Assert.Same(status, await client.FetchStatusAsync());
        Assert.Equal(2, handler.StatusRequests);
        Assert.Equal(1, handler.CharsheetRequests);
    }

    [Fact]
    public async Task Status_parses_buffed_and_base_main_stats_from_api_fields()
    {
        // rawmuscle = 22500 -> floor(sqrt(22500)) = 150
        // rawmysticality = 10099 -> floor(sqrt(10099)) = 100
        // basemoxie explicit = 80 wins over rawmoxie
        using var handler = new StaticStatusHandler(
            """{"name":"Tester","level":12,"meat":500,"adventures":30,"muscle":"210","rawmuscle":"22500","mysticality":140,"rawmysticality":10099,"moxie":"95","basemoxie":"80","rawmoxie":"100","skills":[]}""");
        using var http = new HttpClient(handler);
        var client = new KoLAccountReadClient(http, policy: new AccountReadPolicy { MinimumRequestInterval = TimeSpan.Zero });

        var status = await client.FetchStatusAsync();

        Assert.Equal((210, 150), (status.BuffedMuscle, status.BaseMuscle));
        Assert.Equal((140, 100), (status.BuffedMysticality, status.BaseMysticality));
        Assert.Equal((95, 80), (status.BuffedMoxie, status.BaseMoxie));
    }

    [Fact]
    public async Task Status_falls_back_to_buffed_when_raw_and_base_are_absent()
    {
        using var handler = new StaticStatusHandler(
            """{"name":"Tester","level":5,"meat":100,"adventures":10,"muscle":"42","mysticality":"35","moxie":"28","skills":[]}""");
        using var http = new HttpClient(handler);
        var client = new KoLAccountReadClient(http, policy: new AccountReadPolicy { MinimumRequestInterval = TimeSpan.Zero });

        var status = await client.FetchStatusAsync();

        Assert.Equal((42, 42), (status.BuffedMuscle, status.BaseMuscle));
        Assert.Equal((35, 35), (status.BuffedMysticality, status.BaseMysticality));
        Assert.Equal((28, 28), (status.BuffedMoxie, status.BaseMoxie));
    }

    [Fact]
    public async Task Charsheet_fallback_supplies_main_stats_and_steel_organ_limits()
    {
        const string charsheet = """
            <html><body>
            <table>
              <tr><td align=right>Muscle:</td><td align=left><b><font color=blue>1,210</font>&nbsp;(1,000)</b></td></tr>
              <tr><td align=right>Mysticality:</td><td align=left><b>185 (160)</b></td></tr>
              <tr><td align=right>Moxie:</td><td align=left><b>140</b></td></tr>
            </table>
            <b>Skills:</b>
            <a onclick='skill(1)'>Stomach of Steel</a>
            <a onclick='skill(2)'>Liver of Steel (P)</a>
            <a onclick='skill(3)'>Spleen of Steel</a>
            </body></html>
            """;
        using var handler = new StaticStatusHandler(
            """{"name":"Tester","level":15,"meat":1000,"adventures":40,"class":"2","path":"0","full":3,"drunk":2,"spleen":1}""",
            charsheet);
        using var http = new HttpClient(handler);
        var client = new KoLAccountReadClient(http, policy: new AccountReadPolicy { MinimumRequestInterval = TimeSpan.Zero })
        {
            ReadCharsheetForOrganLimits = true
        };

        var status = await client.FetchStatusAsync();

        Assert.Equal((1210, 1000), (status.BuffedMuscle, status.BaseMuscle));
        Assert.Equal((185, 160), (status.BuffedMysticality, status.BaseMysticality));
        Assert.Equal((140, 140), (status.BuffedMoxie, status.BaseMoxie));
        Assert.Equal(OrganLimitConfidence.Derived, status.OrganLimitConfidence);
        Assert.Equal((20, 19, 20), (status.FullnessLimit, status.InebrietyLimit, status.SpleenLimit));
    }

    [Fact]
    public async Task Status_uses_exact_integer_sqrt_clamps_long_max_and_rejects_negative_base_stats()
    {
        // 9_999_999_999_999_999 = 10^16 - 1: exact floor(sqrt) is 99_999_999 (double rounds up to 100_000_000).
        // long.MaxValue: clamps cleanly to int.MaxValue without overflow.
        // basemoxie = -5 is rejected and falls back to rawmoxie = 10000 -> 100.
        var json = $$"""{"name":"Tester","level":15,"meat":500,"adventures":30,"muscle":"210","rawmuscle":"9999999999999999","mysticality":"185","rawmysticality":"{{long.MaxValue}}","moxie":"140","basemoxie":"-5","rawmoxie":"10000","skills":[]}""";
        using var handler = new StaticStatusHandler(json);
        using var http = new HttpClient(handler);
        var client = new KoLAccountReadClient(http, policy: new AccountReadPolicy { MinimumRequestInterval = TimeSpan.Zero });

        var status = await client.FetchStatusAsync();

        Assert.Equal(99_999_999, status.BaseMuscle);
        Assert.Equal(int.MaxValue, status.BaseMysticality);
        Assert.Equal(100, status.BaseMoxie);

        // Negative explicit base with no raw/buffed stays null.
        using var negHandler = new StaticStatusHandler("""{"name":"Tester","level":1,"meat":0,"adventures":0,"basemuscle":"-10","skills":[]}""");
        using var negHttp = new HttpClient(negHandler);
        var negClient = new KoLAccountReadClient(negHttp, policy: new AccountReadPolicy { MinimumRequestInterval = TimeSpan.Zero });
        var negStatus = await negClient.FetchStatusAsync();
        Assert.Null(negStatus.BuffedMuscle);
        Assert.Null(negStatus.BaseMuscle);
    }

    [Fact]
    public async Task Charsheet_base_stat_is_not_overwritten_by_api_buffed_and_cached_buffs_never_leak_on_refresh()
    {
        const string charsheet = """
            <html><body>
            <table>
              <tr><td align=right>Muscle:</td><td align=left><b>210 (150)</b></td></tr>
              <tr><td align=right>Mysticality:</td><td align=left><b>185 (160)</b></td></tr>
              <tr><td align=right>Moxie:</td><td align=left><b>140 (120)</b></td></tr>
            </table>
            <b>Skills:</b>
            <a onclick='skill(1)'>Stomach of Steel</a>
            </body></html>
            """;
        var statusResponses = new Queue<string>(
        [
            // Call 1: api.php provides buffed muscle=210 (no rawmuscle/basemuscle, no skills) -> charsheet supplies base 150.
            """{"name":"Tester","level":15,"meat":1000,"adventures":40,"muscle":"210","class":"2","path":"0","full":0,"drunk":0,"spleen":0}""",
            // Call 2 (forceRefresh within 1h charsheet cache): api.php omits muscle completely -> cached charsheet must NOT supply stale buffed 210!
            """{"name":"Tester","level":15,"meat":1000,"adventures":39,"class":"2","path":"0","full":0,"drunk":0,"spleen":0}"""
        ]);
        using var handler = new QueuedStatusHandler(statusResponses, charsheet);
        using var http = new HttpClient(handler);
        var client = new KoLAccountReadClient(http, policy: new AccountReadPolicy { MinimumRequestInterval = TimeSpan.Zero })
        {
            ReadCharsheetForOrganLimits = true
        };

        var first = await client.FetchStatusAsync();
        Assert.Equal((210, 150), (first.BuffedMuscle, first.BaseMuscle));
        Assert.Equal((185, 160), (first.BuffedMysticality, first.BaseMysticality));
        Assert.Equal(1, handler.CharsheetRequests);

        var refreshed = await client.FetchStatusAsync(forceRefresh: true);
        Assert.Equal(1, handler.CharsheetRequests);
        Assert.Null(refreshed.BuffedMuscle);
        Assert.Equal(150, refreshed.BaseMuscle);
        Assert.Null(refreshed.BuffedMysticality);
        Assert.Equal(160, refreshed.BaseMysticality);
    }

    private sealed class QueuedStatusHandler(Queue<string> statusResponses, string charsheetHtml) : HttpMessageHandler
    {
        public int CharsheetRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/charsheet.php")
            {
                CharsheetRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(charsheetHtml) });
            }
            var body = statusResponses.Count > 0 ? statusResponses.Dequeue() : """{"skills":[]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class StaticStatusHandler(string statusJson, string? charsheetHtml = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath == "/charsheet.php"
                ? charsheetHtml ?? "<html><body>Skills</body></html>"
                : statusJson;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class CharsheetStatusHandler(HttpStatusCode charsheetStatus) : HttpMessageHandler
    {
        public int StatusRequests { get; private set; }
        public int CharsheetRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/charsheet.php")
            {
                CharsheetRequests++;
                return Task.FromResult(new HttpResponseMessage(charsheetStatus));
            }
            var body = ++StatusRequests switch
            {
                1 => """{"meat":100,"skills":[]}""",
                2 => """{"meat":200}""",
                _ => """{"meat":300,"skills":[]}"""
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class OverlappingStatusHandler(HttpStatusCode rejection) : HttpMessageHandler
    {
        public TaskCompletionSource CharsheetReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCharsheet { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StatusRequests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/charsheet.php")
            {
                CharsheetReached.SetResult();
                await ReleaseCharsheet.Task.WaitAsync(cancellationToken);
                return Ok("<html><body>Skills</body></html>");
            }

            return Interlocked.Increment(ref StatusRequests) switch
            {
                1 => Ok("""{"meat":100}"""),
                2 => new HttpResponseMessage(rejection),
                _ => Ok("""{"meat":200,"skills":[]}""")
            };
        }

        private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
