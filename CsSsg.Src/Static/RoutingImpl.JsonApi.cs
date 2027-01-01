using System.Diagnostics.CodeAnalysis;
using System.Net.Mime;
using System.Security.Claims;

using Microsoft.Net.Http.Headers;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Post;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Storage;

namespace CsSsg.Src.Static;
using static FilterConfigurationExtensions;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal sealed partial class RoutingImpl
{
    internal void AddJsonRoutes(WebApplication app, string apiPrefix)
    {
        var apiGroup = app.MapGroup(apiPrefix);

        apiGroup.MapGet(STATIC_PREFIX, GetJsonListingAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewStatic)
            .Produces<List<Entry>>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        apiGroup.MapGet(STATIC_PREFIX + NAME_SLUG, InvokeDoGetStaticAsync)
            .UseApiKeyOrJwtAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewStaticObjects)
            .AddIfModifiedSinceFilter(IfModifiedSinceFilterConfig)
            .Produces<Stream>(contentType: MediaTypeNames.Application.Octet)
            .Produces(StatusCodes.Status304NotModified)
            .AnnotateProducesFailure(badRequest: false, noHandler: true);

        apiGroup.MapGet(STATIC_PREFIX + NAME_SLUG + STATS_SUFFIX, GetJsonStatsAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewStaticHistory)
            .Produces<Entry>()
            .AnnotateProducesFailure(badRequest: false)
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPost(STATIC_PREFIX, UploadStaticCreateAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticUploads)
            .Produces<StaticUploadResult>(StatusCodes.Status201Created)
            .Produces<StaticUploadResult>()
            .AnnotateProducesFailure(noHandler: true)
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPut(STATIC_PREFIX + NAME_SLUG, UploadStaticUpdateAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticUploads)
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure(noHandler: true)
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPost(STATIC_PREFIX + NAME_SLUG + RENAME_SUFFIX, RenameStaticEntryAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticWrites)
            .Produces(StatusCodes.Status200OK)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapDelete(STATIC_PREFIX + NAME_SLUG, DeleteStaticEntryAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticWrites)
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure(noHandler: true)
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPost(STATIC_PREFIX + NAME_SLUG + PRUNE_SUFFIX, PruneStaticEntryAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticWrites)
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        AddStaticBulkRoutes(apiGroup);
    }

    private static async Task<IResult> GetJsonListingAsync(ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var entries = await repo.GetAllStaticEntriesAsync(DateTimeOffset.UtcNow.AddYears(1), 100, token);
        return TypedResults.Ok(entries);
    }

    private static async Task<IResult> GetJsonStatsAsync(string name, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var metadata = await repo.GetMetadataForStaticAsync(name, token, expandRevisions: true);
        return metadata is null
            ? Results.NotFound()
            : TypedResults.Ok(metadata.Value.Item1);
    }

    private async Task<IResult> UploadStaticCreateAsync(HttpRequest req, ClaimsPrincipal auth,
        StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        auth.RequireUid();
        var filename = req.GetFilenameFromContentDisposition();
        if (filename is null)
            return Results.BadRequest("missing content-disposition header with filename parameter");
        var cType = req.ContentType;
        if (cType is null)
            return Results.BadRequest("missing content-type header");
        var result = await DoSubmitStaticUpsertAsync(filename,
            new ContentBlob(cType, ":inline:", -1), req.Body, auth, conns, token, req.ContentLength);
        return result.Match<IResult>(
            upload => upload.Created
                ? Results.Created((string?)null, upload)
                : Results.Ok(upload),
            FailureExtensions.AsResult);
    }

    private async Task<IResult> UploadStaticUpdateAsync(string name, HttpRequest req, ClaimsPrincipal auth,
        StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var metadata = await conns.DbContext.GetMetadataForStaticAsync(name, token);
        if (metadata is null)
            return Results.NotFound();
        var cType = req.ContentType;
        if (cType is null)
            return Results.BadRequest("missing content-type header");
        var result = await DoSubmitStaticEditForNameAsync(name, auth,
            new ContentBlob(cType, ":inline:", -1), req.Body, metadata.Value.Item2, conns, token,
            req.ContentLength);
        return result.Match(FailureExtensions.AsResult, Results.NoContent);
    }

    private async Task<IResult> RenameStaticEntryAsync(string name, IManageCommand.Rename renameCommand,
        ClaimsPrincipal auth, AppDbContext repo, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var uid = auth.RequireUid();
        var result = await DoSubmitStaticRenameAsync(name, uid, renameCommand.RenameTo, repo, token);
        return result.Match<IResult>(slug => Results.Ok(new { slug }), FailureExtensions.AsResult);
    }

    private async Task<IResult> PruneStaticEntryAsync(string name, ClaimsPrincipal auth,
        StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var metadata = await conns.DbContext.GetMetadataForStaticAsync(name, token);
        if (metadata is null)
            return Results.NotFound();
        var result = await DoPruneStaticRevisionsAsync(name, metadata.Value.Item2, conns, token);
        return result.Match(FailureExtensions.AsResult, Results.NoContent);
    }

    private async Task<IResult> DeleteStaticEntryAsync(string name, ClaimsPrincipal auth,
        StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var metadata = await conns.DbContext.GetMetadataForStaticAsync(name, token);
        if (metadata is null)
            return Results.NotFound();
        var result = await DoDeleteStaticAsync(name, metadata.Value.Item2, conns, token);
        return result.Match(FailureExtensions.AsResult, Results.NoContent);
    }
}

file static class StaticRoutingJsonHelpers
{
    extension(HttpRequest req)
    {
        internal string? GetFilenameFromContentDisposition()
        {
            var disposition = req.GetTypedHeaders().ContentDisposition;
            var filenameSegment = disposition?.FileNameStar is { HasValue: true } star
                ? star
                : disposition?.FileName is { HasValue: true } plain
                    ? plain
                    : null;
            return filenameSegment.HasValue ? HeaderUtilities.RemoveQuotes(filenameSegment.Value).ToString() : null;
        }
    }
}
