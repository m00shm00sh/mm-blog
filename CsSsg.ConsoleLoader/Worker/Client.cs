using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KotlinScopeFunctions;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Bulk;
using CsSsg.Src.Media;

namespace CsSsg.ConsoleLoader.Worker;

internal sealed record BulkItemOutcome(int Index, int Status, BulkError? Error, JsonElement? Data)
{
    public bool Success => Status is >= 200 and < 300;

    public string? ErrorMessage => Error is null ? null : $"{Status}: {Error.Message}";

    public string? Slug => Data is { ValueKind: JsonValueKind.Object } element
                           && element.TryGetProperty("slug", out var slug)
        ? slug.GetString()
        : null;
}

internal partial class Client
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<Client> _logger;

    private readonly HttpClient _client;

    public Client(ILoggerFactory loggerFactory, string apiKey, string baseAddress)
        : this(loggerFactory, new HttpClient
        {
            BaseAddress = new Uri(baseAddress)
        }.Also(client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("csssg-consoleloader/0");
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        }))
    {
    }

    internal Client(ILoggerFactory loggerFactory, HttpClient client)
    {
        _logger = loggerFactory.CreateLogger<Client>();
        _client = client;
    }

    public Task<IReadOnlyList<BulkItemOutcome>> PostBulkJsonAsync<TInput>(string url,
        IReadOnlyList<BulkItem<TInput>> items, CancellationToken token)
    {
        async Task<BulkResponse> SendAsync(IReadOnlyList<BulkItem<TInput>> batch, CancellationToken ct)
        {
            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Content = JsonContent.Create(new BulkRequest<BulkItem<TInput>>
                {
                    Items = batch.ToList()
                }, mediaType: null, JsonOptions);
                using var response = await _client.SendAsync(request, ct);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var delay = _retryAfterDelay(response, fallbackSeconds: 1);
                    LogRequestRateLimited(url, delay.TotalSeconds);
                    await Task.Delay(delay, ct);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    LogRequestFailed(url, response.StatusCode);
                    throw new HttpRequestException($"could not POST {url}", null, response.StatusCode);
                }

                return await response.Content.ReadFromJsonAsync<BulkResponse>(JsonOptions, ct)
                       ?? throw new HttpRequestException($"could not decode bulk response from {url}");
            }
        }

        return _postBulkItemsAsync(url, items, items.Select(item => item).ToList(), SendAsync, token);
    }

    public async Task<IReadOnlyList<BulkItemOutcome>> PostBulkMediaUpsertAsync(
        IReadOnlyList<MediaUpload> uploads, CancellationToken token)
    {
        const string url = "/api/v1/bulk/media/upsert";
        var items = uploads.ToList();
        return await _postBulkItemsAsync(url, uploads, items,
            SendAsync, token);

        async Task<BulkResponse> SendAsync(IReadOnlyList<MediaUpload> batch, CancellationToken ct)
        {
            while (true)
            {
                using var form = _buildMediaForm(batch);
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = form
                };
                using var response = await _client.SendAsync(request, ct);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var delay = _retryAfterDelay(response, fallbackSeconds: 1);
                    LogRequestRateLimited(url, delay.TotalSeconds);
                    await Task.Delay(delay, ct);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    LogRequestFailed(url, response.StatusCode);
                    throw new HttpRequestException($"could not POST {url}", null, response.StatusCode);
                }

                return await response.Content.ReadFromJsonAsync<BulkResponse>(JsonOptions, ct)
                       ?? throw new HttpRequestException($"could not decode bulk response from {url}");
            }
        }
    }

    private async Task<IReadOnlyList<BulkItemOutcome>> _postBulkItemsAsync<TItem>(
        string url,
        IReadOnlyList<TItem> originalItems,
        IReadOnlyList<TItem> initialPending,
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

                outcomes[originalIndex] = new BulkItemOutcome(originalIndex, result.Status, result.Error,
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

        return outcomes.Select(outcome => outcome
                                       ?? throw new InvalidOperationException(
                                           $"missing bulk outcome from {url}")).ToList();
    }

    private static MultipartFormDataContent _buildMediaForm(IReadOnlyList<MediaUpload> uploads)
    {
        var form = new MultipartFormDataContent();
        var manifest = new BulkRequest<BulkMediaManifestItem>
        {
            Items = uploads.Select(upload => new BulkMediaManifestItem(upload.Id,
                new BulkTarget(Slug: upload.Slug))).ToList()
        };
        var manifestJson = JsonSerializer.Serialize(manifest, JsonOptions);
        form.Add(new StringContent(manifestJson, Encoding.UTF8, "application/json"), "manifest");
        foreach (var upload in uploads)
        {
            var stream = File.OpenRead(upload.Path);
            var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue(upload.ContentType);
            form.Add(content, upload.Id, upload.Filename);
        }

        return form;
    }

    private static JsonElement? _asJsonElement(object? data)
        => data switch
        {
            null => null,
            JsonElement element => element,
            _ => JsonSerializer.SerializeToElement(data, JsonOptions)
        };

    private static TimeSpan _retryAfterDelay(HttpResponseMessage response, int fallbackSeconds)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta;
        if (retryAfter?.Date is { } date)
        {
            var untilDate = date - DateTimeOffset.UtcNow;
            if (untilDate > TimeSpan.Zero)
                return untilDate;
        }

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
