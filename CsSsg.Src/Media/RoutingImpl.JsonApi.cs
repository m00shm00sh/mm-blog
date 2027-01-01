using System.Diagnostics.CodeAnalysis;
using System.Net.Mime;
using System.Security.Claims;
using KotlinScopeFunctions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Storage;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl
{
    internal void AddMediaJsonRoutes(WebApplication app, string apiPrefix)
    {
        var apiGroup = app.MapGroup(apiPrefix);

        apiGroup.MapGet(MEDIA_PREFIX, ExtractUidFromClaimsThenInvokeGetAllAvailableMediaThenTransformResult(
                entries => TypedResults.Ok(entries.ToList())))
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewMedia)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        apiGroup.MapGet(MEDIA_PREFIX + NAME_SLUG, InvokeDoGetMediaAsync)
            .UseApiKeyOrJwtAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewMediaObjects)
            .AddContentAccessPermissionsFilter()
            .AddIfModifiedSinceFilter()
            .Produces<Stream>(StatusCodes.Status200OK, contentType: MediaTypeNames.Application.Octet)
            .Produces(StatusCodes.Status304NotModified)
            .AnnotateProducesFailure(badRequest: false, noHandler: true);

        apiGroup.MapPut(MEDIA_PREFIX + NAME_SLUG, SubmitMediaEditForNameAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaUploads)
            .AddContentAccessPermissionsFilter()
            .AddWritePermissionsFilter()
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure(noHandler: true)
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPost(MEDIA_PREFIX, SubmitMediaCreationAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaUploads)
            .AddWritePermissionsFilter()
            .Produces<string>(StatusCodes.Status201Created)
            .AnnotateProducesFailure(noHandler: true)
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapGet(MEDIA_PREFIX + NAME_SLUG + STATS_SUFFIX, GetStatsForNameAsync)
            .UseApiKeyOrJwtAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewMediaHistory)
            .AddContentAccessPermissionsFilter()
            .AnnotateProducesFailure(badRequest: false);

        apiGroup.MapPost(MEDIA_PREFIX + NAME_SLUG + RENAME_SUFFIX, RenameMediaEntryAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter()
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPost(MEDIA_PREFIX + NAME_SLUG + TAGS_SUFFIX, ChangeTagsForNameAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter()
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPost(MEDIA_PREFIX + NAME_SLUG + CHANGE_AUTHOR_SUFFIX, ChangeAuthorForNameAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter()
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapDelete(MEDIA_PREFIX + NAME_SLUG, DeleteMediaEntryAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter()
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure(noHandler: true)
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPost(MEDIA_PREFIX + NAME_SLUG + PRUNE_SUFFIX, PruneMediaRevisionsAsync)
            .UseApiKeyOrJwtAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter()
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        AddMediaBulkRoutes(apiGroup);
    }

    private async Task<IResult> SubmitMediaEditForNameAsync(string name, HttpContext ctx, HttpRequest req,
        ClaimsPrincipal auth, StorageConnections conns,
        CancellationToken token)
    {
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(Post.RepositoryConstants.TAG_PUBLIC) ?? false;
        var cType = req.ContentType;
        if (cType is null)
            return Results.BadRequest("missing content-type header");
        var contents = new ContentBlob(cType, ":inline:", -1);
        var result = await DoSubmitMediaEditForNameAsync(name, auth, contents, req.Body, isPublic, cToken, conns,
            token, req.ContentLength);
        return result.Match(FailureExtensions.AsResult,
            Results.NoContent);
    }

    private async Task<IResult> SubmitMediaCreationAsync(HttpContext ctx, HttpRequest req, ClaimsPrincipal auth,
        StorageConnections conns, CancellationToken token)
    {
        auth.RequireUid();
        var filename = req.GetFilenameFromContentDisposition();
        if (filename is null)
            return  Results.BadRequest("missing content-disposition header with filename parameter");
        var cType = req.ContentType;
        if (cType is null)
            return Results.BadRequest("missing content-type header");
        var contents = new ContentBlob(cType, ":inline:", -1);
        var result = await DoSubmitMediaCreationAsync(filename, contents, req.Body, auth, conns, token,
            req.ContentLength);
        return result.Match(insertedName => Results.Created((string?)null, insertedName),
            FailureExtensions.AsResult);
    }

    private Task<Results<Ok<Stats>, NotFound, Conflict>> GetStatsForNameAsync(
        string name, HttpContext ctx, AppDbContext repo, CancellationToken token)
        => ManageCommandResults.ExecuteStatsAsync(ctx,
            (cToken, perms) => DoGetManagePageForNameAndPermissionAsync(name, perms, cToken, repo, token));

    private Task<IResult> RenameMediaEntryAsync(
        string name, IManageCommand.Rename renameCommand, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        CancellationToken token)
        => ManageCommandResults.ExecuteNoContentAsync(auth, ctx,
            (uid, cToken) => DoSubmitRenameForNameAsync(name, uid, renameCommand, cToken, repo, token));

    private Task<IResult> ChangeTagsForNameAsync(
        string name, IManageCommand.SetTags tagsCommand, ClaimsPrincipal auth, HttpContext ctx,
        AppDbContext repo, CancellationToken token)
        => ManageCommandResults.ExecuteNoContentAsync(auth, ctx,
            (uid, cToken) => DoSubmitChangeTagsForNameAsync(name, uid, tagsCommand, cToken, repo, token));

    private Task<IResult> ChangeAuthorForNameAsync(
        string name, IManageCommand.SetAuthor authorCommand, ClaimsPrincipal auth, HttpContext ctx,
        AppDbContext repo, CancellationToken token)
    {
        var isPublic = ctx.TryGetTags()?.Contains(Post.RepositoryConstants.TAG_PUBLIC) ?? false;
        return ManageCommandResults.ExecuteNoContentAsync(auth, ctx,
            (uid, cToken) => DoSubmitSetAuthorForNameAsync(name, uid, isPublic, authorCommand, cToken, repo, token));
    }

    private Task<IResult> PruneMediaRevisionsAsync(
        string name, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        CancellationToken token)
    {
        var isPublic = ctx.TryGetTags()?.Contains(Post.RepositoryConstants.TAG_PUBLIC) ?? false;
        return ManageCommandResults.ExecuteNoContentAsync(auth, ctx,
            (uid, cToken) => DoPruneMediaRevisionsAsync(name, isPublic, uid, cToken, repo, token));
    }

    private Task<IResult> DeleteMediaEntryAsync(
        string name, ClaimsPrincipal auth, HttpContext ctx, StorageConnections conns,
        CancellationToken token)
    {
        var isPublic = ctx.TryGetTags()?.Contains(Post.RepositoryConstants.TAG_PUBLIC) ?? false;
        return ManageCommandResults.ExecuteNoContentAsync(auth, ctx,
            (uid, cToken) => DoDeleteMediumAsync(name, isPublic, uid, cToken, conns, token));
    }

}

file static class RoutingExtensionsJsonHelpers
{
    extension(HttpRequest req)
    {
        internal string? GetFilenameFromContentDisposition()
        {
            var disposition = req.GetTypedHeaders().ContentDisposition;
            var filenameSegment =
                disposition?.FileNameStar.TakeIf(s => s.HasValue)
                ?? disposition?.FileName.TakeIf(s => s.HasValue);
            return filenameSegment?.Let(HeaderUtilities.RemoveQuotes).ToString();
        }
    }
}
