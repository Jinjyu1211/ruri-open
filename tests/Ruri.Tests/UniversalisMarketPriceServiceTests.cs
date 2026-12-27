using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Infrastructure.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class UniversalisMarketPriceServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetQuotesAsync_ParsesMultiItemResponseAndBatchesIds()
    {
        Uri? requestedUri = null;
        var handler = new StubHandler((request, _) =>
        {
            requestedUri = request.RequestUri;
            return Task.FromResult(JsonResponse(MultiItemJson));
        });
        using var service = Service(handler);

        var quotes = await service.GetQuotesAsync("陆行鸟", new uint[] { 49240, 49235 });

        Assert.Equal(2, quotes.Count);
        Assert.Contains("/api/v2/%E9%99%86%E8%A1%8C%E9%B8%9F/49235,49240", requestedUri!.AbsoluteUri);
        Assert.Contains("listings=100", requestedUri.Query);
        var listing = Assert.Single(quotes[49235].Listings);
        Assert.Equal(4563, listing.UnitPrice);
        Assert.Equal(6, listing.Quantity);
        Assert.Equal("红玉海", listing.WorldName);
        Assert.False(listing.Hq);
    }

    [Fact]
    public async Task GetQuotesAsync_ParsesSingleItemResponse()
    {
        using var service = Service(new StubHandler((_, _) =>
            Task.FromResult(JsonResponse(SingleItemJson))));

        var quotes = await service.GetQuotesAsync("陆行鸟", new uint[] { 5503 });

        var quote = Assert.Single(quotes).Value;
        Assert.Equal(5503u, quote.ItemId);
        Assert.Equal("陆行鸟", quote.DataCenter);
        var listing = Assert.Single(quote.Listings);
        Assert.Equal(60, listing.UnitPrice);
        Assert.Equal(99, listing.Quantity);
        Assert.Equal("宇宙和音", listing.WorldName);
    }

    [Fact]
    public async Task GetQuotesAsync_ReusesSuccessfulCacheForTenMinutes()
    {
        var calls = 0;
        var time = new ManualTimeProvider(Now);
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(JsonResponse(MultiItemJson));
        });
        using var service = Service(handler, time);

        await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });
        time.Advance(TimeSpan.FromMinutes(9));
        await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });

        Assert.Equal(1, calls);

        time.Advance(TimeSpan.FromMinutes(2));
        await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GetQuotesAsync_ForceRefreshDoesNotReuseCachedQuote()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            var price = calls == 1 ? 100 : 250;
            return Task.FromResult(JsonResponse($$"""
                {"itemID":49235,"lastUploadTime":1787068344330,"listings":[{"pricePerUnit":{{price}},"quantity":99,"worldName":"红玉海","worldID":1167,"hq":false,"lastReviewTime":1787068049}],"dcName":"陆行鸟"}
                """));
        });
        using var service = Service(handler);

        var cached = await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });
        var refreshed = await service.GetQuotesAsync(
            "陆行鸟",
            new uint[] { 49235 },
            forceRefresh: true);

        Assert.Equal(2, calls);
        Assert.Equal(100, cached[49235].Listings.Single().UnitPrice);
        Assert.Equal(250, refreshed[49235].Listings.Single().UnitPrice);
    }

    [Fact]
    public async Task GetQuotesAsync_PreservesServerUploadAndListingReviewTimes()
    {
        using var service = Service(new StubHandler((_, _) => Task.FromResult(JsonResponse(MultiItemJson))));

        var quotes = await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });

        var quote = quotes[49235];
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1787068344330), quote.LastUploadAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1787068049), quote.Listings[0].ReviewedAt);
        Assert.Equal(Now, quote.FetchedAt);
    }

    [Fact]
    public async Task GetQuotesAsync_CachesMalformedPayloadAsShortFailure()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(JsonResponse("{"));
        });
        using var service = Service(handler);

        var first = await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });
        var second = await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GetQuotesAsync_TreatsOutOfRangeTimestampAsUnavailable()
    {
        const string invalidTimestamp = """
            {"items":{"49235":{"itemID":49235,"lastUploadTime":9223372036854775807,"listings":[],"dcName":"陆行鸟"}}}
            """;
        using var service = Service(new StubHandler((_, _) =>
            Task.FromResult(JsonResponse(invalidTimestamp))));

        var quotes = await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });

        Assert.Empty(quotes);
    }

    [Fact]
    public async Task GetQuotesAsync_Retries429UsingRetryAfter()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                throttled.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(throttled);
            }

            return Task.FromResult(JsonResponse(MultiItemJson));
        });
        using var service = Service(handler);

        var quotes = await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });

        Assert.Single(quotes);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GetQuotesAsync_PropagatesCancellationWithoutCachingFailure()
    {
        var calls = 0;
        var enteredHandler = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            calls++;
            enteredHandler.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return JsonResponse(MultiItemJson);
        });
        using var service = Service(handler);
        using var cancellation = new CancellationTokenSource();
        var request = service.GetQuotesAsync("陆行鸟", new uint[] { 49235 }, cancellation.Token);
        await enteredHandler.Task;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task StalledResponseBody_TimesOutAndReleasesGateForRefresh()
    {
        using var body = new StalledBody();
        var calls = 0;
        using var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(
            ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }
                         : JsonResponse(MultiItemJson))));
        using var service = new UniversalisMarketPriceService(client, batchTimeout: TimeSpan.FromMilliseconds(40));
        var result = await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 }).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(result);
        Assert.True(body.ReadStarted.Task.IsCompleted);
        var refreshed = await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 }, forceRefresh: true)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(refreshed);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancelDuringResponseBody_PropagatesAndDoesNotCacheFailure()
    {
        using var body = new StalledBody();
        var calls = 0;
        using var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(
            ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }
                         : JsonResponse(MultiItemJson))));
        using var service = new UniversalisMarketPriceService(client);
        using var cancellation = new CancellationTokenSource();
        var pending = service.GetQuotesAsync("陆行鸟", new uint[] { 49235 }, cancellation.Token);
        await body.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var next = await service.GetQuotesAsync("陆行鸟", new uint[] { 49235 });
        Assert.Single(next);
        Assert.Equal(2, calls);
    }

    private sealed class StalledBody : MemoryStream
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private static UniversalisMarketPriceService Service(
        HttpMessageHandler handler,
        TimeProvider? timeProvider = null)
        => new(
            new HttpClient(handler) { BaseAddress = new Uri("https://universalis.app/") },
            timeProvider ?? new ManualTimeProvider(Now));

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private const string MultiItemJson = """
        {
          "items": {
            "49235": {
              "itemID": 49235,
              "lastUploadTime": 1787068344330,
              "listings": [{
                "pricePerUnit": 4563,
                "quantity": 6,
                "worldName": "红玉海",
                "worldID": 1167,
                "hq": false,
                "lastReviewTime": 1787068049
              }],
              "dcName": "陆行鸟"
            },
            "49240": {
              "itemID": 49240,
              "lastUploadTime": 1787068344330,
              "listings": [{
                "pricePerUnit": 5000,
                "quantity": 2,
                "worldName": "幻影群岛",
                "worldID": 1173,
                "hq": true,
                "lastReviewTime": 1787068049
              }],
              "dcName": "陆行鸟"
            }
          }
        }
        """;

    private const string SingleItemJson = """
        {
          "itemID": 5503,
          "lastUploadTime": 1787066653103,
          "listings": [{
            "pricePerUnit": 60,
            "quantity": 99,
            "worldName": "宇宙和音",
            "worldID": 1173,
            "hq": false,
            "lastReviewTime": 1787066653
          }],
          "dcName": "陆行鸟"
        }
        """;

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now += duration;
    }
}
