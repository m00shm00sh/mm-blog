using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Bulk;

namespace CsSsg.Tooling;

/// <summary>
/// Shared HTTP client for bulk API calls, including request retry handling and per-item rate-limit retries.
/// </summary>
public sealed partial class BulkApiClient(ILoggerFactory loggerFactory, HttpClient client)
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<BulkApiClient> _logger = loggerFactory.CreateLogger<BulkApiClient>();

    public BulkApiClient(ILoggerFactory loggerFactory, string apiKey, string baseAddress, string userAgent)
        : this(loggerFactory, CreateHttpClient(apiKey, baseAddress, userAgent))
    {
    }

    private static HttpClient CreateHttpClient(string apiKey, string baseAddress, string userAgent)
    {
        var client = new HttpClient
        {
            BaseAddress = new Uri(baseAddress)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    public Task<IReadOnlyList<BulkItemOutcome>> PostBulkJsonAsync<TInput>(string url,
        IReadOnlyList<BulkItem<TInput>> items, CancellationToken token)
    {
        var pending = items.ToList();
        return _postBulkItemsAsync(url, items, pending, (batch, ct) =>
            SendWithRetryAsync(url, () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Content = JsonContent.Create(new BulkRequest<BulkItem<TInput>>
                {
                    Items = [.. batch]
                }, mediaType: null, JsonOptions);
                return request;
            }, ct), token);
    }

    public Task<IReadOnlyList<BulkItemOutcome>> PostBulkMultipartAsync<TItem>(string url,
        IReadOnlyList<TItem> items, Func<IReadOnlyList<TItem>, MultipartFormDataContent> buildForm,
        CancellationToken token)
    {
        var pending = items.ToList();
        return _postBulkItemsAsync(url, items, pending, (batch, ct) =>
            SendWithRetryAsync(url, () => new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = buildForm(batch)
            }, ct), token);
    }

    private async Task<IReadOnlyList<BulkItemOutcome>> _postBulkItemsAsync<TItem>(
        string url,
        IReadOnlyList<TItem> originalItems,
        List<TItem> initialPending,
        Func<IReadOnlyList<TItem>, CancellationToken, Task<BulkResponse>> sendAsync,
        CancellationToken token)
    {
        var outcomes = new BulkItemOutcome?[originalItems.Count];
        var pending = Enumerable.Range(0, initialPending.Count).ToList();
        while (pending.Count > 0)
        {
            var batch = pending.Select(index => initialPending[index]).ToList();
            var response = await sendAsync(batch, token);
            if (response.Results.Count != batch.Count)
            {
                throw new HttpRequestException(
                    $"unexpected bulk response count from {url}: {response.Results.Count} != {batch.Count}");
            }

            var next = new List<int>();
            long retrySeconds = 1;
            foreach (var result in response.Results)
            {
                if (result.Index < 0 || result.Index >= pending.Count)
                    throw new HttpRequestException($"unexpected bulk result index {result.Index} from {url}");
                var originalIndex = pending[result.Index];
                if (result.Status == (int)HttpStatusCode.TooManyRequests
                    && string.Equals(result.Error?.Code, "rate_limited", StringComparison.Ordinal))
                {
                    next.Add(originalIndex);
                    retrySeconds = Math.Max(retrySeconds, result.RetryAfterSeconds ?? 1);
                    continue;
                }

                outcomes[originalIndex] = new BulkItemOutcome(result.Status, result.Error,
                    _asJsonElement(result.Data));
            }

            if (next.Count > 0)
            {
                var delay = TimeSpan.FromSeconds(Math.Max(1, retrySeconds));
                LogBulkRateLimited(url, next.Count, delay.TotalSeconds);
                await Task.Delay(delay, token);
                pending = next;
            }
            else
            {
                pending = [];
            }
        }

        return [.. outcomes.Select(outcome => outcome
            ?? throw new InvalidOperationException($"missing bulk outcome from {url}"))];
    }

    private async Task<BulkResponse> SendWithRetryAsync(string url, Func<HttpRequestMessage> createRequest,
        CancellationToken token)
    {
        while (true)
        {
            using var request = createRequest();
            using var response = await client.SendAsync(request, token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var delay = _retryAfterDelay(response, fallbackSeconds: 1);
                LogRequestRateLimited(url, delay.TotalSeconds);
                await Task.Delay(delay, token);
                continue;
            }

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<BulkResponse>(JsonOptions, token)
                       ?? throw new HttpRequestException($"could not decode bulk response from {url}");
            }

            var body = await response.Content.ReadAsStringAsync(token);
            LogRequestFailed(url, response.StatusCode);
            var detail = string.IsNullOrWhiteSpace(body) ? string.Empty : $" - {Truncate(body.Trim(), 512)}";
            throw new HttpRequestException(
                $"could not POST {url}: HTTP {(int)response.StatusCode} {response.ReasonPhrase}{detail}",
                null, response.StatusCode);
        }
    }

    private static JsonElement? _asJsonElement(object? data)
        => data switch
        {
            null => null,
            JsonElement element => element,
            _ => JsonSerializer.SerializeToElement(data, JsonOptions)
        };

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "...";

    private static TimeSpan _retryAfterDelay(HttpResponseMessage response, int fallbackSeconds)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta;
        if (retryAfter?.Date is { } date
            && date - DateTimeOffset.UtcNow is var untilDate
            && untilDate > TimeSpan.Zero)
            return untilDate;

        return TimeSpan.FromSeconds(Math.Max(1, fallbackSeconds));
    }

    [LoggerMessage(LogLevel.Warning,
        "bulk request {url} rate limited; retrying {count} item(s) after {delaySeconds:F1}s")]
    partial void LogBulkRateLimited(string url, int count, double delaySeconds);

    [LoggerMessage(LogLevel.Warning, "request {url} returned 429; retrying after {delaySeconds:F1}s")]
    partial void LogRequestRateLimited(string url, double delaySeconds);

    [LoggerMessage(LogLevel.Error, "request {url} failed with status {statusCode}")]
    partial void LogRequestFailed(string url, HttpStatusCode statusCode);
}
