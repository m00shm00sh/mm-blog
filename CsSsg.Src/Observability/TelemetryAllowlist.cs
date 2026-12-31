using System.Collections.Frozen;

using CsSsg.Src.RateLimiting;

namespace CsSsg.Src.Observability;

/// <summary>
/// Defines the telemetry contract: only these span attributes and metric tags may be emitted by CsSsg
/// instrumentation. Tests use this allowlist to catch accidental PII, SQL, or identifier leakage.
/// </summary>
internal static class TelemetryAllowlist
{
    internal static readonly FrozenSet<string> SpanAttributes = new[]
    {
        "csssg.auth.action",
        "csssg.content.operation",
        "csssg.content.type",
        "csssg.repository.operation",
        "csssg.result",
        "db.operation.name",
        "db.system.name",
        "ef.command.count",
        "ef.compile.duration_ms",
        "ef.exec.duration_ms"
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static readonly FrozenSet<string> MetricTags = new[]
    {
        "auth.action",
        "bucket",
        "content.type",
        "operation",
        "result"
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static readonly FrozenSet<string> ForbiddenSpanAttributes = new[]
    {
        "db.statement",
        "db.query.text",
        "db.parameters",
        "db.connection_string",
        "url.full",
        "url.query",
        "http.request.header.authorization",
        "http.request.header.cookie",
        "user.email",
        "user.id",
        "content.slug",
        "media.filename",
        "storage.uri"
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> MetricTagValues =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["content.type"] = new HashSet<string>(["post", "media", "static", "comment"], StringComparer.Ordinal),
            ["operation"] = new HashSet<string>(
                ["read", "list", "create", "update", "delete", "rename", "tags", "author", "history",
                    "redact", "edit"],
                StringComparer.Ordinal),
            ["result"] = new HashSet<string>(
                ["success", "not_found", "forbidden", "conflict", "bad_request", "error", "failure",
                    "locked_out", "invalid"],
                StringComparer.Ordinal),
            ["auth.action"] = new HashSet<string>(
                ["login", "signup", "signout", "api_key"], StringComparer.Ordinal),
            ["bucket"] = new HashSet<string>(
                [.. RateLimitBuckets.All, RateLimitBuckets.Unmatched], StringComparer.Ordinal)
        };

    internal static readonly IReadOnlyDictionary<string, int> MetricCardinalityBudgets =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["csssg.content.operations"] = 200,
            ["csssg.content.operation.duration"] = 200,
            ["csssg.auth.attempts"] = 16,
            ["csssg.rate_limit.rejections"] = 24,
            ["csssg.media.uploads"] = 16,
            ["csssg.media.upload.bytes"] = 16,
            ["csssg.static.uploads"] = 16,
            ["csssg.static.upload.bytes"] = 16,
            ["csssg.storage.gc.sweeps"] = 1,
            ["csssg.storage.gc.deleted_blobs"] = 1,
            ["csssg.storage.gc.failures"] = 1,
            ["csssg.media.migration.sweeps"] = 1,
            ["csssg.media.migration.migrated_blobs"] = 1,
            ["csssg.media.migration.failed_blobs"] = 1,
            ["csssg.media.migration.failures"] = 1
        };

    internal static bool IsAllowedSpanAttribute(string name) => SpanAttributes.Contains(name);

    internal static bool IsAllowedMetricTag(string name) => MetricTags.Contains(name);
}
