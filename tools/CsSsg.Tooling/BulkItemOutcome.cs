using System.Text.Json;

using CsSsg.Src.Bulk;

namespace CsSsg.Tooling;

/// <summary>
/// One result entry decoded from a bulk API response.
/// </summary>
public sealed record BulkItemOutcome(int Status, BulkError? Error, JsonElement? Data)
{
    public bool Success => Status is >= 200 and < 300;

    public string? ErrorMessage => Error is null ? null : $"{Status}: {Error.Message}";

    public string? Slug => Data is { ValueKind: JsonValueKind.Object } element
                           && element.TryGetProperty("slug", out var slug)
        ? slug.GetString()
        : null;
}
