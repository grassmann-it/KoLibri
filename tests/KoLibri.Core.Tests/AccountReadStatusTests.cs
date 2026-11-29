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
