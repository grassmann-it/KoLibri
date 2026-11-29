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
