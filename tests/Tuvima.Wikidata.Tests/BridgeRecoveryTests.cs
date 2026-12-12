using System.Net;
using System.Net.Http.Headers;

namespace Tuvima.Wikidata.Tests;

public sealed class BridgeRecoveryTests
{
    [Fact]
    public async Task FailedTitleSearchIsNeverANegativeMatch()
    {
        var handler = new TestHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var client = new WikidataReconciler(TestPayloads.CreateHttpClient(handler),
            new WikidataReconcilerOptions { MaxRetries = 0, WikidataRateLimit = ProviderRateLimitOptions.Unthrottled });
        var result = await client.Bridge.ResolveAsync(new BridgeResolutionRequest
        {
            CorrelationKey = "title", MediaKind = BridgeMediaKind.Movie, Title = "Example"
        });
        Assert.Equal(BridgeResolutionStatus.Failed, result.Status);
        Assert.Equal(WikidataFailureKind.TransientNetworkFailure, result.FailureKind);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LongWaitSurvivesTheBridgeWithoutRepeatingTheSearch(bool absolute)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(15);
        var handler = new TestHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = absolute ? new RetryConditionHeaderValue(deadline)
                : new RetryConditionHeaderValue(TimeSpan.FromMinutes(15));
            return Task.FromResult(response);
        });
        using var client = new WikidataReconciler(TestPayloads.CreateHttpClient(handler),
            new WikidataReconcilerOptions { MaxInlineRetryAfter = TimeSpan.FromSeconds(1) });
        var result = await client.Bridge.ResolveAsync(Movie("a", "tt0903747"))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(WikidataFailureKind.RateLimited, result.FailureKind);
        Assert.InRange(result.RetryAtUtc!.Value, deadline.AddSeconds(-1), deadline.AddSeconds(10));
        var next = await client.Bridge.ResolveAsync(Movie("b", "tt0903748"));
        Assert.Equal(result.RetryAtUtc, next.RetryAtUtc);
        Assert.Single(handler.RequestedUris);
    }

    [Fact]
    public async Task IndependentSearchesOverlapAndRepeatedIdsShareOneRequest()
    {
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var handler = new TestHttpMessageHandler(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 2) both.TrySetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return TestHttpMessageHandler.Json(TestPayloads.QueryResponse());
        });
        using var client = new WikidataReconciler(TestPayloads.CreateHttpClient(handler),
            new WikidataReconcilerOptions { MaxConcurrency = 2, WikidataRateLimit = ProviderRateLimitOptions.Unthrottled });
        var results = await client.Bridge.ResolveBatchAsync(
            [Movie("a", "tt0903747"), Movie("b", "tt0903748"), Movie("c", "tt0903747")]);
        Assert.Equal(2, calls);
        Assert.Equal(3, results.Count);
        Assert.All(results.Values, result => Assert.Equal(BridgeResolutionStatus.NotFound, result.Status));
    }

    private static BridgeResolutionRequest Movie(string key, string id) => new()
    {
        CorrelationKey = key, MediaKind = BridgeMediaKind.Movie,
        BridgeIds = new Dictionary<string, string> { ["imdb_id"] = id }
    };
}
