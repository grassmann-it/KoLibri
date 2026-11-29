using System.Net;
using System.Text;
using Xunit;
using KoLibri.Core.Basis;
using KoLibri.Core.Markt;

namespace KoLibri.Core.Tests;

public sealed class ShopRepriceApprovalServiceTests
{
    [Fact]
    public async Task MixedShopBatchPreservesHoldAndVerifiesTheUpdatedRow()
    {
        var fixture = new ShopFixtureHandler(1000);
        using var http = new HttpClient(fixture);
        var client = new KoLShopMutationClient(http, new Uri("https://fixture.invalid/"));

        var result = await client.ApplyPriceUpdatesAsync(
            [new ShopPriceUpdate("43", 500, 500), new ShopPriceUpdate("42", 1000, 900)], commit: true);

        Assert.True(result.Succeeded);
        Assert.True(result.Committed);
        Assert.Equal(1, fixture.PostCount);
        Assert.Collection(result.Results,
            hold =>
            {
                Assert.Equal("43", hold.ItemId);
                Assert.Equal(ShopPriceUpdateStatus.Hold, hold.Status);
                Assert.Equal("Already at requested price.", hold.Message);
            },
            updated => Assert.Equal(ShopPriceUpdateStatus.Updated, updated.Status));
    }

    [Fact]
    public async Task PreviewApprovalCommitAndVerifyStayBoundToActionAndAccount()
    {
        var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var fixture = new ShopFixtureHandler(96_969);
        using var http = new HttpClient(fixture);
        using var journal = new JsonlAuditEventJournal(
            Path.Combine(Path.GetTempPath(), $"kol-shop-audit-{Guid.NewGuid():N}.jsonl"));
        try
        {
            var service = new ShopRepriceApprovalService(
                new KoLShopMutationClient(http, new Uri("https://fixture.invalid/")),
                new ShopRepricePolicy { DryRun = false, RequireApproval = true },
                new SerialAccountLane("mallbot"),
                new FixedTimeProvider(now),
                audit: journal);

            var preview = await service.PreviewAsync(new ShopRepriceRequest(
                [new ShopPriceUpdate("42", 96_969, 1_199)],
                "mallbot", "fixture reprice", "shop-op-1"));

            Assert.True(preview.IsReady);
            Assert.Equal(1, fixture.GetCount);
            Assert.Equal(0, fixture.PostCount);

            var approval = await service.ApproveAsync(preview, "tester", "approval-1");
            var committed = await service.CommitAsync(preview, approval);

            Assert.True(committed.Committed);
            Assert.True(committed.Verified);
            Assert.Equal(1_199, fixture.Price);
            Assert.Equal(1, fixture.PostCount);
            // Preview GET, service guard GET, client commit GET + verification GET.
            Assert.Equal(4, fixture.GetCount);

            var rows = await journal.ReadAsync(new AuditEventQuery { OperationId = preview.ActionId });
            Assert.Equal(3, rows.Count);
            Assert.Equal(new[] { AuditEventPhase.Preview, AuditEventPhase.Commit, AuditEventPhase.Verify },
                rows.Select(x => x.Phase));
            Assert.All(rows, row => Assert.Equal("mallbot", row.AccountId));
        }
        finally
        {
            var path = journal.Path;
            journal.Dispose();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task MissingApprovalAndFreshConflictNeverPost()
    {
        var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var fixture = new ShopFixtureHandler(1000);
        using var http = new HttpClient(fixture);
        using var service = new ShopRepriceApprovalService(
            new KoLShopMutationClient(http, new Uri("https://fixture.invalid/")),
            new ShopRepricePolicy { DryRun = false, RequireApproval = true },
            new SerialAccountLane("mallbot"),
            new FixedTimeProvider(now));

        var preview = await service.PreviewAsync(new ShopRepriceRequest(
            [new ShopPriceUpdate("42", 1000, 900)], "mallbot", idempotencyKey: "shop-op-2"));
        var missing = await service.CommitAsync(preview, (string?)null);
        Assert.False(missing.Committed);
        Assert.Contains(ShopRepriceAbortReason.MissingApproval, missing.AbortReasons);
        Assert.Equal(0, fixture.PostCount);

        fixture.Price = 1100;
        var approval = await service.ApproveAsync(preview, approvalToken: "approval-2");
        var conflict = await service.CommitAsync(preview, approval);
        Assert.False(conflict.Committed);
        Assert.Contains(ShopRepriceAbortReason.Conflict, conflict.AbortReasons);
        Assert.Equal(0, fixture.PostCount);
    }

    [Fact]
    public async Task IdempotencyReplaysVerifiedResultWithoutSecondPost()
    {
        var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var fixture = new ShopFixtureHandler(1000);
        using var http = new HttpClient(fixture);
        using var service = new ShopRepriceApprovalService(
            new KoLShopMutationClient(http, new Uri("https://fixture.invalid/")),
            new ShopRepricePolicy { DryRun = false, RequireApproval = true },
            new SerialAccountLane("mallbot"),
            new FixedTimeProvider(now));
        var preview = await service.PreviewAsync(new ShopRepriceRequest(
            [new ShopPriceUpdate("42", 1000, 900)], "mallbot", idempotencyKey: "shop-op-3"));
        var approval = await service.ApproveAsync(preview, approvalToken: "approval-3");

        var first = await service.CommitAsync(preview, approval);
        var posts = fixture.PostCount;
        var replay = await service.CommitAsync(preview, approval);

        Assert.True(first.Verified);
        Assert.True(replay.Verified);
        Assert.True(replay.IdempotencyReplayed);
        Assert.Equal(posts, fixture.PostCount);
    }

    [Fact]
    public void ShopPriceUpdate_rejects_price_above_999_999_999()
    {
        new ShopPriceUpdate("42", 1000, 999_999_999).Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShopPriceUpdate("42", 1000, 1_000_000_000).Validate());
    }

    [Fact]
    public async Task Fingerprint_includes_NewPurchaseLimit_and_VerifyCoreAsync_checks_target_limit()
    {
        var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var fixture = new ShopFixtureHandler(1000);
        using var http = new HttpClient(fixture);
        using var service = new ShopRepriceApprovalService(
            new KoLShopMutationClient(http, new Uri("https://fixture.invalid/")),
            new ShopRepricePolicy { DryRun = false, RequireApproval = true },
            new SerialAccountLane("mallbot"),
            new FixedTimeProvider(now));

        var reqLimit3 = new ShopRepriceRequest(
            [new ShopPriceUpdate("42", 1000, 900, ExpectedPurchaseLimit: 1) { NewPurchaseLimit = 3 }],
            "mallbot", idempotencyKey: "shop-op-limit");
        var reqLimit5 = new ShopRepriceRequest(
            [new ShopPriceUpdate("42", 1000, 900, ExpectedPurchaseLimit: 1) { NewPurchaseLimit = 5 }],
            "mallbot", idempotencyKey: "shop-op-limit");
        var reqKeepLimit = new ShopRepriceRequest(
            [new ShopPriceUpdate("42", 1000, 900, ExpectedPurchaseLimit: 1)],
            "mallbot", idempotencyKey: "shop-op-limit");

        Assert.NotEqual(reqLimit3.Fingerprint(), reqLimit5.Fingerprint());
        Assert.NotEqual(reqLimit3.Fingerprint(), reqKeepLimit.Fingerprint());

        var preview1 = await service.PreviewAsync(reqLimit3);
        Assert.True(preview1.IsReady);

        // Same idempotency key with different NewPurchaseLimit MUST conflict instead of replaying preview1
        var preview2 = await service.PreviewAsync(reqLimit5);
        Assert.False(preview2.IsReady);
        Assert.Contains(ShopRepriceAbortReason.IdempotencyConflict, preview2.AbortReasons);

        // VerifyAsync checks against NewPurchaseLimit (3), not old ExpectedPurchaseLimit (1)
        fixture.Price = 900;
        fixture.Limit = 1; // old limit, not target 3
        var mismatch = await service.VerifyAsync(preview1);
        Assert.False(mismatch.Verified);
        Assert.Contains(ShopRepriceAbortReason.VerificationFailed, mismatch.AbortReasons);

        fixture.Limit = 3; // matches NewPurchaseLimit
        var verified = await service.VerifyAsync(preview1);
        Assert.True(verified.Verified);
    }

    private sealed class ShopFixtureHandler(long initialPrice) : HttpMessageHandler
    {
        private readonly object _gate = new();

        public long Price { get; set; } = initialPrice;
        public int Limit { get; set; } = 1;
        public int GetCount { get; private set; }
        public int PostCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (request.Method == HttpMethod.Get)
                {
                    GetCount++;
                    var body = $"<input type=\"hidden\" name=\"pwd\" value=\"fixture-token\" />" +
                               $"<input name=\"price[42]\" value=\"{Price}\" />" +
                               $"<input name=\"limit[42]\" value=\"{Limit}\" />" +
                               "<input name=\"price[43]\" value=\"500\" />";
                    return Task.FromResult(Response(body));
                }

                PostCount++;
                var form = request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult() ?? string.Empty;
                var encoded = "price%5B42%5D=";
                var start = form.IndexOf(encoded, StringComparison.Ordinal);
                if (start >= 0)
                {
                    start += encoded.Length;
                    var end = form.IndexOf('&', start);
                    var value = end < 0 ? form[start..] : form[start..end];
                    Price = long.Parse(Uri.UnescapeDataString(value));
                }
                return Task.FromResult(Response("<!-- U:fixture -->"));
            }
        }

        private static HttpResponseMessage Response(string body)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html")
            };
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

