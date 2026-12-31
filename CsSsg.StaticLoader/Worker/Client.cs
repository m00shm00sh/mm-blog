using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Bulk;
using CsSsg.Src.Static;

namespace CsSsg.StaticLoader.Worker;

internal sealed record BulkItemOutcome(int Status, BulkError? Error, JsonElement? Data)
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
        : this(loggerFactory, CreateHttpClient(apiKey, baseAddress))
    {
    }

    private static HttpClient CreateHttpClient(string apiKey, string baseAddress)
    {
        var client = new HttpClient
        {
            BaseAddress = new Uri(baseAddress)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("csssg-staticloader/0");
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    internal Client(ILoggerFactory loggerFactory, HttpClient client)
    {
        _logger = loggerFactory.CreateLogger<Client>();
        _client = client;
    }

    public async Task<IReadOnlyList<BulkItemOutcome>> PostBulkStaticUpsertAsync(
        IReadOnlyList<StaticUpload> uploads, CancellationToken token)
    {
        const string url = "/api/v1/bulk/static/upsert";
        var items = uploads.ToList();
        return await _postBulkItemsAsync(url, uploads, items, SendAsync, token);

        async Task<BulkResponse> SendAsync(IReadOnlyList<StaticUpload> batch, CancellationToken ct)
        {
            while (true)
            {
                using var request = CreateRequest(url, batch);
                using var response = await _client.SendAsync(request, ct);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var delay = _retryAfterDelay(response, fallbackSeconds: 1);
                    LogRequestRateLimited(url, delay.TotalSeconds);
                    await Task.Delay(delay, ct);
                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<BulkResponse>(JsonOptions, ct)
                           ?? throw new HttpRequestException($"could not decode bulk response from {url}");
                }

                var body = await response.Content.ReadAsStringAsync(ct);
                LogRequestFailed(url, response.StatusCode);
                var detail = string.IsNullOrWhiteSpace(body) ? string.Empty : $" - {Truncate(body.Trim(), 512)}";
                throw new HttpRequestException(
                    $"could not POST {url}: HTTP {(int)response.StatusCode} {response.ReasonPhrase}{detail}",
                    null, response.StatusCode);
            }
        }
    }

    private async Task<IReadOnlyList<BulkItemOutcome>> _postBulkItemsAsync(
        string url,
        IReadOnlyList<StaticUpload> originalItems,
        List<StaticUpload> initialPending,
        Func<IReadOnlyList<StaticUpload>, CancellationToken, Task<BulkResponse>> sendAsync,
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

    private static HttpRequestMessage CreateRequest(string url, IReadOnlyList<StaticUpload> uploads)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = _buildStaticForm(uploads);
        return request;
    }

    private static MultipartFormDataContent _buildStaticForm(IReadOnlyList<StaticUpload> uploads)
    {
        var form = new MultipartFormDataContent();
        var manifest = new BulkRequest<BulkStaticManifestItem>
        {
            Items = [.. uploads.Select(upload => new BulkStaticManifestItem(upload.Id,
                new BulkTarget(Slug: upload.Slug)))]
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
