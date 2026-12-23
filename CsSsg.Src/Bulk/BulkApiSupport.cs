using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using LanguageExt;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;

namespace CsSsg.Src.Bulk;

public sealed class BulkOperationOptions
{
    public int MaxBatchSize { get; set; } = 250;
}

internal sealed record BulkApiMetadata(
    string RouteKey,
    string ItemBucket,
    int RequestLimit,
    int RequestGlobalLimit,
    int RequestWindowSeconds);

public interface IBulkItem
{
    string? Id { get; }
}

public interface IBulkRequest
{
    int ItemCount { get; }

    string? ValidateEnvelope();
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BulkTarget(string? Slug = null, string? Email = null, int? Revision = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BulkItem<TInput>(
    string? Id = null,
    BulkTarget? Target = null,
    TInput? Input = default) : IBulkItem;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BulkRequest<TItem> : IBulkRequest where TItem : class, IBulkItem
{
    public IReadOnlyList<TItem>? Items { get; init; }

    [JsonIgnore]
    public int ItemCount => Items?.Count ?? 0;

    public string? ValidateEnvelope()
    {
        if (Items is null || Items.Count == 0)
            return "items must be a non-empty array";
        var ids = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items)
        {
            if (item is null)
                return "items must not contain null entries";
            if (item.Id is not { } id)
                continue;
            if (id.Length > 64)
                return "item id exceeds 64 characters";
            if (!ids.Add(id))
                return "item ids must be unique within the request";
        }

        return null;
    }
}

public sealed record BulkSummary(int Total, int Succeeded, int Failed);

public sealed record BulkError(string Code, string Message);

public sealed record BulkResultEntry(
    int Index,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id,
    int Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Data = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BulkError? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RetryAfterSeconds = null);

public sealed record BulkResponse(BulkSummary Summary, IReadOnlyList<BulkResultEntry> Results);

internal static class BulkResults
{
    internal static BulkResultEntry Success(int index, string? id, int status = 204, object? data = null)
        => new(index, id, status, Data: data);

    internal static BulkResultEntry Invalid(int index, string? id, string message)
        => new(index, id, StatusCodes.Status400BadRequest, Error: new BulkError("invalid", message));

    internal static BulkResultEntry FromFailure(int index, string? id, Failure failure)
    {
        var (status, code, message) = failure switch
        {
            Failure.NotFound => (StatusCodes.Status404NotFound, "not_found", "content not found"),
            Failure.NotPermitted => (StatusCodes.Status403Forbidden, "not_permitted", "not permitted"),
            Failure.Conflict => (StatusCodes.Status409Conflict, "conflict", "conflict"),
            Failure.TooLong => (StatusCodes.Status400BadRequest, "too_long", "content too long"),
            Failure.BadRequest => (StatusCodes.Status400BadRequest, "bad_request", "invalid request"),
            Failure.NoHandler => (StatusCodes.Status503ServiceUnavailable, "no_handler",
                "storage handler unavailable"),
            _ => (StatusCodes.Status400BadRequest, "invalid", "invalid request")
        };
        return new BulkResultEntry(index, id, status, Error: new BulkError(code, message));
    }

    internal static BulkResultEntry RateLimited(int index, string? id, TimeSpan? retryAfter)
    {
        var seconds = Math.Max(1L, (long)Math.Ceiling((retryAfter ?? TimeSpan.FromSeconds(1)).TotalSeconds));
        return new BulkResultEntry(index, id, StatusCodes.Status429TooManyRequests,
            Error: new BulkError("rate_limited", "Rate limit exceeded."), RetryAfterSeconds: seconds);
    }

    internal static BulkResponse Envelope(IReadOnlyList<BulkResultEntry> results)
    {
        var succeeded = results.Count(result => result.Status is >= 200 and < 300);
        return new BulkResponse(
            new BulkSummary(results.Count, succeeded, results.Count - succeeded),
            results);
    }
}

internal static class BulkRateLimitContext
{
    private static readonly HttpContextItem<RateLimitLease> LeaseItem = new("BulkApiRateLimitLease");

    internal static void Set(HttpContext context, RateLimitLease lease) => LeaseItem.Set(context, lease);

    internal static RateLimitLease Require(HttpContext context)
        => LeaseItem.TryGet(context)
           ?? throw new InvalidOperationException("bulk rate-limit lease not found in request context");
}

internal static class BulkApiExecutor
{
    internal static async Task<BulkResponse> RunAsync<TItem>(
        HttpContext http,
        IReadOnlyList<TItem> items,
        Func<TItem, string?> idOf,
        Func<int, TItem, Task<BulkResultEntry>> execute)
    {
        var lease = BulkRateLimitContext.Require(http);
        var results = new List<BulkResultEntry>(items.Count);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var id = idOf(item);
            if (!lease.TryConsume())
            {
                results.Add(BulkResults.RateLimited(index, id, lease.RetryAfter));
                continue;
            }

            results.Add(await execute(index, item));
        }

        return BulkResults.Envelope(results);
    }
}

internal sealed record BulkAdmissionResult(RateLimitLease? Lease, IResult? Error);

internal sealed class BulkAdmissionService(
    IRateLimitGate gate,
    RateLimitOptions rateOptions,
    IRateLimitSubjectResolver subjectResolver,
    IRateLimitLimitOverrides limitOverrides,
    BulkOperationOptions bulkOptions)
{
    internal BulkAdmissionResult Admit(HttpContext http, BulkApiMetadata metadata, int count)
    {
        var cap = bulkOptions.MaxBatchSize;
        if (http.IsApiKeyAuthentication
            && http.TryGetApiKeyContext() is { } apiKey
            && apiKey.TryGetPermit(metadata.ItemBucket, out var permit)
            && permit.MaxBatchSize is { } permitMaxBatchSize)
        {
            cap = Math.Min(cap, permitMaxBatchSize);
        }

        if (count > cap)
        {
            return new BulkAdmissionResult(null, Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Batch too large",
                detail: $"The maximum batch size is {cap} items for {metadata.ItemBucket}."));
        }

        RateLimitLease lease;
        if (!rateOptions.Enabled)
        {
            lease = RateLimitLease.Unbounded(count);
        }
        else
        {
            var subject = subjectResolver.Resolve(http, metadata.ItemBucket);
            var baseOptions = rateOptions.For(metadata.ItemBucket);
            var effective = limitOverrides.Resolve(http, metadata.ItemBucket, subject) ?? baseOptions;
            var isAdmin = subject.Tier is RateLimitTier.AdminUsers or RateLimitTier.AdminContent;
            var subjectLimit = isAdmin && effective.AdminPermitLimit > 0
                ? effective.AdminPermitLimit
                : effective.PermitLimit;
            var rateRequest = new RateLimitRequest(
                metadata.ItemBucket,
                subject.PartitionKey,
                count,
                subjectLimit,
                baseOptions.GlobalPermitLimit,
                TimeSpan.FromSeconds(effective.WindowSeconds),
                TimeSpan.FromSeconds(baseOptions.WindowSeconds));
            lease = gate.TryGrant(rateRequest);
        }

        if (lease.RetryAfter is { } retryAfter)
            http.Response.Headers.RetryAfter = ((long)Math.Ceiling(retryAfter.TotalSeconds))
                .ToString(CultureInfo.InvariantCulture);
        return new BulkAdmissionResult(lease, null);
    }
}

internal sealed class BulkAdmissionFilter(BulkAdmissionService admissionService) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var metadata = http.GetEndpoint()?.Metadata.GetMetadata<BulkApiMetadata>()
                       ?? throw new InvalidOperationException("bulk endpoint metadata missing");
        var request = context.Arguments.OfType<IBulkRequest>().FirstOrDefault();
        if (request is null)
            return Results.BadRequest(new { error = "invalid_envelope", detail = "items are required" });
        if (request.ValidateEnvelope() is { } validationError)
            return Results.BadRequest(new { error = "invalid_envelope", detail = validationError });

        var admission = admissionService.Admit(http, metadata, request.ItemCount);
        if (admission.Error is not null)
            return admission.Error;
        var lease = admission.Lease!;
        BulkRateLimitContext.Set(http, lease);
        try
        {
            return await next(context);
        }
        finally
        {
            http.Items.Remove("BulkApiRateLimitLease");
            lease.Dispose();
        }
    }
}

internal sealed class BulkRouteRateLimitMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IRateLimitGate gate, RateLimitOptions rateOptions,
        IRateLimitSubjectResolver subjectResolver, AppMetrics metrics)
    {
        var metadata = context.GetEndpoint()?.Metadata.GetMetadata<BulkApiMetadata>();
        if (metadata is null || !rateOptions.Enabled)
        {
            await next(context);
            return;
        }

        var subject = subjectResolver.Resolve(context, RateLimitBuckets.Unmatched);
        var request = new RateLimitRequest(
            $"route:{metadata.RouteKey}",
            subject.PartitionKey,
            1,
            metadata.RequestLimit,
            metadata.RequestGlobalLimit,
            TimeSpan.FromSeconds(metadata.RequestWindowSeconds));
        using var lease = gate.TryGrant(request);
        if (lease.Granted == 1)
            lease.TryConsume();
        if (!lease.FullyGranted)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            if (lease.RetryAfter is { } retryAfter)
                context.Response.Headers.RetryAfter = ((long)Math.Ceiling(retryAfter.TotalSeconds))
                    .ToString(CultureInfo.InvariantCulture);
            metrics.RateLimitRejections.Add(1,
                new KeyValuePair<string, object?>("bucket", "route"),
                new KeyValuePair<string, object?>("stage", "route"),
                new KeyValuePair<string, object?>("route", metadata.RouteKey));
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsJsonAsync(new { error = "rate_limit_exceeded" });
            return;
        }

        await next(context);
    }
}

internal static class BulkApiRoutingExtensions
{
    extension(RouteHandlerBuilder route)
    {
        internal RouteHandlerBuilder AddBulkApiMetadata(string routeKey, string itemBucket, int requestLimit,
            int requestGlobalLimit, int requestWindowSeconds)
        {
            route.WithMetadata(new BulkApiMetadata(routeKey, itemBucket, requestLimit, requestGlobalLimit,
                requestWindowSeconds));
            return route;
        }

        internal RouteHandlerBuilder AddBulkApi(string routeKey, string itemBucket, int requestLimit,
            int requestGlobalLimit, int requestWindowSeconds)
        {
            route.AddBulkApiMetadata(routeKey, itemBucket, requestLimit, requestGlobalLimit,
                requestWindowSeconds);
            route.AddEndpointFilter<BulkAdmissionFilter>();
            return route;
        }
    }

    extension(WebApplication app)
    {
        internal void UseBulkApiRouteRateLimit()
            => app.UseMiddleware<BulkRouteRateLimitMiddleware>();
    }
}

internal readonly record struct BulkContentPermission(AccessLevel Level, bool IsPublic,
    SharedContent.ConcurrencyToken CToken);

internal static class BulkContentAuthorization
{
    internal static async ValueTask<Either<Failure, BulkContentPermission>> AuthorizeAsync(
        ILogger<ContentAccessPermissionFilter> logger,
        IFusionCache cache,
        AppDbContext db,
        ContentAccessPermissionFilterConfigurator config,
        string slug,
        ClaimsPrincipal auth,
        bool requireWrite,
        bool requireFullControl,
        CancellationToken token)
    {
        var filter = new ContentAccessPermissionFilter(logger, cache, db);
        var permissions = await filter.GetPermissionsAsync(config, slug, auth, token);
        return permissions.Match<Either<Failure, BulkContentPermission>>(
            permission =>
            {
                var (level, tags, cToken) = permission;
                if (level == AccessLevel.None)
                    return Failure.NotPermitted;
                if (requireFullControl && level != AccessLevel.FullControl)
                    return Failure.NotPermitted;
                if (!requireFullControl && requireWrite && !level.IsWrite)
                    return Failure.NotPermitted;
                var isPublic = tags.Contains(Post.RepositoryConstants.TAG_PUBLIC);
                return new BulkContentPermission(level, isPublic, cToken);
            },
            () => Failure.NotFound);
    }

    internal static async ValueTask<Either<Failure, Unit>> VerifyCreateAsync(
        AppDbContext db, ClaimsPrincipal auth, bool media, CancellationToken token)
    {
        var allowed = media
            ? await db.DoesUserHaveCreateMediaPermissionAsync(auth, token)
            : await db.DoesUserHaveCreatePermissionAsync(auth, token);
        return allowed ? Unit.Default : Failure.NotFound;
    }
}

internal static class BulkJsonHelpers
{
    internal static string? RequireSlug(BulkTarget? target)
        => string.IsNullOrWhiteSpace(target?.Slug) ? null : target.Slug;
}
