using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Market;

namespace Ruri.Infrastructure.Market;

public sealed class UniversalisMarketPriceService : IMarketPriceService, IDisposable
{
    public static readonly Uri OfficialBaseAddress = new("https://universalis.app/");
    public static readonly TimeSpan SuccessCacheDuration = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FailureCacheDuration = TimeSpan.FromSeconds(30);

    private const int BatchSize = 100;
    private const int MaximumAttempts = 2;
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _batchTimeout;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly object _cacheLock = new();
    private readonly Dictionary<CacheKey, CacheEntry> _cache = [];
    private bool _disposed;

    public UniversalisMarketPriceService(
        HttpClient httpClient, TimeProvider? timeProvider = null, TimeSpan? batchTimeout = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _batchTimeout = batchTimeout ?? TimeSpan.FromSeconds(15);
        if (_batchTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(batchTimeout));
        _httpClient.BaseAddress ??= OfficialBaseAddress;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Ruri/0.1");
    }

    public async Task<IReadOnlyDictionary<uint, MarketPriceQuote>> GetQuotesAsync(
        string dataCenter,
        IReadOnlyCollection<uint> itemIds,
        CancellationToken cancellationToken = default)
        => await GetQuotesAsync(dataCenter, itemIds, forceRefresh: false, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<uint, MarketPriceQuote>> GetQuotesAsync(
        string dataCenter,
        IReadOnlyCollection<uint> itemIds,
        bool forceRefresh,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataCenter);
        ArgumentNullException.ThrowIfNull(itemIds);

        var normalizedIds = itemIds.Where(id => id != 0).Distinct().Order().ToArray();
        if (normalizedIds.Length == 0)
            return new Dictionary<uint, MarketPriceQuote>();

        var result = new Dictionary<uint, MarketPriceQuote>();
        var missing = forceRefresh
            ? normalizedIds.ToList()
            : ReadCache(dataCenter, normalizedIds, result);
        if (missing.Count == 0)
            return result;

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh)
                missing = ReadCache(dataCenter, missing, result);
            foreach (var batch in missing.Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyDictionary<uint, MarketPriceQuote>? fetched = null;
                try
                {
                    fetched = await FetchBatchAsync(dataCenter, batch, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Both header and body deadlines are advisory quote failures.
                }
                catch (HttpRequestException)
                {
                    // Market prices are advisory. A failed request makes candidates unavailable.
                }
                catch (JsonException)
                {
                    // Malformed responses are short-cached as unavailable.
                }
                catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException or FormatException)
                {
                    // Structurally valid but impossible server values are also unavailable.
                }

                var now = _timeProvider.GetUtcNow();
                lock (_cacheLock)
                {
                    foreach (var itemId in batch)
                    {
                        var key = new CacheKey(dataCenter, itemId);
                        if (fetched is not null && fetched.TryGetValue(itemId, out var quote))
                        {
                            _cache[key] = new CacheEntry(quote, now + SuccessCacheDuration);
                            result[itemId] = quote;
                        }
                        else
                        {
                            _cache[key] = new CacheEntry(null, now + FailureCacheDuration);
                        }
                    }
                }
            }

            return result;
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        // The request gate is deliberately not disposed: a call still unwinding after unload must be
        // able to Release() it instead of hitting ObjectDisposedException. It holds no unmanaged
        // handle (AvailableWaitHandle is never used).
        _httpClient.Dispose();
    }

    private List<uint> ReadCache(
        string dataCenter,
        IEnumerable<uint> itemIds,
        IDictionary<uint, MarketPriceQuote> result)
    {
        var now = _timeProvider.GetUtcNow();
        var missing = new List<uint>();
        lock (_cacheLock)
        {
            foreach (var itemId in itemIds)
            {
                var key = new CacheKey(dataCenter, itemId);
                if (!_cache.TryGetValue(key, out var entry) || entry.ExpiresAt <= now)
                {
                    _cache.Remove(key);
                    missing.Add(itemId);
                    continue;
                }

                if (entry.Quote is not null)
                    result[itemId] = entry.Quote;
            }
        }

        return missing;
    }

    /// <summary>
    /// Units sold per day by item (NQ, HQ) over the last week, counted from the returned sales
    /// themselves: the service reports a velocity of 0 when no history entries are requested
    /// (2026-11-23). Items without a sales list or with data older than three days are absent:
    /// absent means unknown, never "no sales".
    /// </summary>
    public async Task<IReadOnlyDictionary<uint, (double Nq, double Hq)>> GetSalesPerDayAsync(
        string dataCenter, IReadOnlyCollection<uint> itemIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<uint, (double, double)>();
        foreach (var chunk in itemIds.Distinct().Order().Chunk(50))
        {
            using var response = await _httpClient.GetAsync(
                $"api/v2/{Uri.EscapeDataString(dataCenter.Trim())}/{string.Join(',', chunk)}?listings=0&entries=100", cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var (id, sales) in ParseSalesPerDay(document.RootElement, _timeProvider.GetUtcNow()))
                result[id] = sales;
        }

        return result;
    }

    public static Dictionary<uint, (double Nq, double Hq)> ParseSalesPerDay(JsonElement root, DateTimeOffset now)
    {
        const int days = 7;
        var result = new Dictionary<uint, (double, double)>();
        var items = root.TryGetProperty("items", out var map) && map.ValueKind == JsonValueKind.Object
            ? map.EnumerateObject().Select(static p => p.Value).ToArray()
            : [root];
        foreach (var item in items)
        {
            if (!TryReadUInt32(item, "itemID", out var id)
                || !TryReadInt64(item, "lastUploadTime", out var uploaded)
                || now - DateTimeOffset.FromUnixTimeMilliseconds(uploaded) > TimeSpan.FromDays(3)
                || !item.TryGetProperty("recentHistory", out var history) || history.ValueKind != JsonValueKind.Array)
                continue;
            double nq = 0, hq = 0;
            foreach (var sale in history.EnumerateArray())
            {
                if (!TryReadInt64(sale, "timestamp", out var at) || !TryReadInt32(sale, "quantity", out var quantity)
                    || now - DateTimeOffset.FromUnixTimeSeconds(at) > TimeSpan.FromDays(days))
                    continue;
                if (sale.TryGetProperty("hq", out var flag) && flag.ValueKind == JsonValueKind.True)
                    hq += quantity;
                else
                    nq += quantity;
            }

            // An empty list says nothing (an item nobody uploaded a history for).
            if (history.GetArrayLength() > 0)
                result[id] = (nq / days, hq / days);
        }

        return result;
    }

    private async Task<IReadOnlyDictionary<uint, MarketPriceQuote>> FetchBatchAsync(
        string dataCenter,
        IReadOnlyCollection<uint> itemIds,
        CancellationToken cancellationToken)
    {
        var encodedDataCenter = Uri.EscapeDataString(dataCenter.Trim());
        var encodedIds = string.Join(',', itemIds.Order());
        var requestUri = $"api/v2/{encodedDataCenter}/{encodedIds}?listings=100&entries=0";

        // ResponseHeadersRead ends HttpClient.Timeout when headers arrive. Keep one
        // deadline through body parsing and retries so a stalled body cannot hold the
        // quote gate indefinitely or prevent the next order from preparing.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_batchTimeout);
        cancellationToken = deadline.Token;

        for (var attempt = 1; ; attempt++)
        {
            using var response = await _httpClient.GetAsync(
                    requestUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                return ParseQuotes(document.RootElement, dataCenter, _timeProvider.GetUtcNow());
            }

            if (attempt >= MaximumAttempts || !IsTransient(response.StatusCode))
                throw new HttpRequestException(
                    $"Universalis 查价失败（HTTP {(int)response.StatusCode} {response.ReasonPhrase}）。",
                    null,
                    response.StatusCode);

            var delay = GetRetryDelay(response, _timeProvider.GetUtcNow());
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private static Dictionary<uint, MarketPriceQuote> ParseQuotes(
        JsonElement root,
        string requestedDataCenter,
        DateTimeOffset fetchedAt)
    {
        var result = new Dictionary<uint, MarketPriceQuote>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            foreach (var itemProperty in items.EnumerateObject())
                AddQuote(itemProperty.Value, itemProperty.Name);
            return result;
        }

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("itemID", out _))
        {
            AddQuote(root, fallbackItemId: null);
            return result;
        }

        throw new JsonException("Universalis 返回的数据格式不对。");

        void AddQuote(JsonElement item, string? fallbackItemId)
        {
            if (!TryReadUInt32(item, "itemID", out var itemId)
                && (fallbackItemId is null
                    || !uint.TryParse(
                        fallbackItemId,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out itemId)))
            {
                return;
            }

            var dataCenter = TryReadString(item, "dcName") ?? requestedDataCenter;
            var lastUploadAt = TryReadInt64(item, "lastUploadTime", out var uploadMilliseconds)
                ? DateTimeOffset.FromUnixTimeMilliseconds(uploadMilliseconds)
                : fetchedAt;
            var listings = new List<MarketListing>();
            if (item.TryGetProperty("listings", out var listingArray)
                && listingArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var listing in listingArray.EnumerateArray())
                {
                    if (!TryReadInt32(listing, "pricePerUnit", out var unitPrice)
                        || !TryReadInt32(listing, "quantity", out var quantity)
                        || unitPrice <= 0
                        || quantity <= 0)
                    {
                        continue;
                    }

                    TryReadUInt32(listing, "worldID", out var worldId);
                    var worldName = TryReadString(listing, "worldName") ?? string.Empty;
                    var hq = listing.TryGetProperty("hq", out var hqElement)
                        && hqElement.ValueKind is JsonValueKind.True;
                    var reviewedAt = TryReadInt64(listing, "lastReviewTime", out var reviewSeconds)
                        ? DateTimeOffset.FromUnixTimeSeconds(reviewSeconds)
                        : lastUploadAt;
                    listings.Add(new MarketListing(
                        unitPrice,
                        quantity,
                        hq,
                        worldId,
                        worldName,
                        reviewedAt));
                }
            }

            result[itemId] = new MarketPriceQuote(
                itemId,
                dataCenter,
                fetchedAt,
                lastUploadAt,
                listings);
        }

    }

    private static bool IsTransient(HttpStatusCode statusCode)
        => statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500;

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, DateTimeOffset now)
    {
        var retryAfter = response.Headers.RetryAfter;
        TimeSpan delay;
        if (retryAfter?.Delta is { } delta)
            delay = delta;
        else if (retryAfter?.Date is { } date)
            delay = date > now ? date - now : TimeSpan.Zero;
        else
            delay = DefaultRetryDelay;

        // Cap the delay to prevent server-supplied values from locking the gate indefinitely
        return delay > MaximumRetryDelay ? MaximumRetryDelay : delay;
    }

    private static bool TryReadUInt32(JsonElement element, string propertyName, out uint value)
    {
        value = default;
        return element.TryGetProperty(propertyName, out var property) && property.TryGetUInt32(out value);
    }

    private static bool TryReadInt32(JsonElement element, string propertyName, out int value)
    {
        value = default;
        return element.TryGetProperty(propertyName, out var property) && property.TryGetInt32(out value);
    }

    private static bool TryReadInt64(JsonElement element, string propertyName, out long value)
    {
        value = default;
        return element.TryGetProperty(propertyName, out var property) && property.TryGetInt64(out value);
    }

    private static string? TryReadString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private readonly record struct CacheKey(string DataCenter, uint ItemId);
    private sealed record CacheEntry(MarketPriceQuote? Quote, DateTimeOffset ExpiresAt);
}
