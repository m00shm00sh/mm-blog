using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Post;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl
{
    internal void AddBlogJsonRoutes(WebApplication app, string apiPrefix)
    {
        var apiGroup = app.MapGroup(apiPrefix);
            
            apiGroup.MapGet(BLOG_PREFIX,
                    TryExtractUidFromOptionalClaimsThenInvokeGetAllAvailableBlogEntriesThenTransformResultAsync(
                        (listing, _) => listing.ToList()))
                .UseApiKeyOrJwtAuthentication()
                .AllowAnonymous()
                .RequireRateLimiting(RateLimitBuckets.ViewPosts);
            
            apiGroup.MapGet(BLOG_PREFIX + NAME_SLUG, GetBlogEntryContentsForNameAsync)
                .UseApiKeyOrJwtAuthentication()
                .AllowAnonymous()
                .RequireRateLimiting(RateLimitBuckets.ViewPosts)
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter()
                .AddIfModifiedSinceFilter()
                .Produces(StatusCodes.Status304NotModified)
                .AnnotateProducesFailure(badRequest: false);

            apiGroup.MapPut(BLOG_PREFIX + NAME_SLUG, SubmitBlogEntryEditForNameAsync)
                .UseApiKeyOrJwtAuthentication()
                .RequireRateLimiting(RateLimitBuckets.PostContentWrites)
                .AddContentAccessPermissionsFilter()
                .AddWritePermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

            AddBlogJsonCommentRoutes(apiGroup);

            apiGroup.MapPost(BLOG_PREFIX, SubmitBlogEntryCreationAsync)
                .UseApiKeyOrJwtAuthentication()
                .RequireRateLimiting(RateLimitBuckets.PostContentWrites)
                .AddWritePermissionsFilter()
                .Produces<string>(StatusCodes.Status201Created)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

            apiGroup.MapGet(BLOG_PREFIX + NAME_SLUG + STATS_SUFFIX, GetStatsForNameAsync)
                .UseApiKeyOrJwtAuthentication()
                .AllowAnonymous()
                .RequireRateLimiting(RateLimitBuckets.ViewPostHistory)
                .AddContentAccessPermissionsFilter()
                .AnnotateProducesFailure(badRequest: false);

            apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + RENAME_SUFFIX, RenameBlogEntryAsync)
                .UseApiKeyOrJwtAuthentication()
                .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

            apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + TAGS_SUFFIX, ChangeTagsForNameAsync)
                .UseApiKeyOrJwtAuthentication()
                .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

            apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + CHANGE_AUTHOR_SUFFIX, ChangeAuthorForNameAsync)
                .UseApiKeyOrJwtAuthentication()
                .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);
            
            apiGroup.MapDelete(BLOG_PREFIX + NAME_SLUG, DeleteBlogEntryAsync)
                .UseApiKeyOrJwtAuthentication()
                .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

            apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + PRUNE_SUFFIX, PruneBlogEntryRevisionsAsync)
                .UseApiKeyOrJwtAuthentication()
                .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

            AddBlogSearchJsonRoute(apiGroup);
            AddBlogBulkRoutes(apiGroup);
        }

    private async Task<Results<Ok<PostContents>, NotFound, Conflict>>
    GetBlogEntryContentsForNameAsync(string name, HttpContext ctx, AppDbContext repo,
        CancellationToken token, int revision = 0)
    {
        var cToken = ctx.RequireConcurrencyToken();
        var contents = await FetchMarkdownAsync(name, cToken, repo, token, revision);
        return contents.Match<Results<Ok<PostContents>, NotFound, Conflict>>(
            content =>
            {
                ctx.SetModifiedSinceValue(content.LastModified);
                return TypedResults.Ok(content);
            },
            failure => failure == Failure.Conflict
                ? TypedResults.Conflict()
                : TypedResults.NotFound());
    }

    private async Task<IResult> SubmitBlogEntryEditForNameAsync(string name, Contents contents, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(Post.RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoSubmitBlogEntryEditForNameAsync(name, uid, contents, isPublic, cToken,
            repo, token);
        return result.Match(FailureExtensions.AsResult,
            Results.NoContent);
    }

    private async Task<IResult> SubmitBlogEntryCreationAsync(
        Contents content, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var result = await DoSubmitBlogEntryCreationAsync(content, uid, repo, token);
        return result.Match(insertResult => Results.Created((string?)null, insertResult),
            FailureExtensions.AsResult);
    }

    private Task<Results<Ok<IManageCommand.Stats>, NotFound, Conflict>> GetStatsForNameAsync(
        string name, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        CancellationToken token)
        => ManageCommandResults.ExecuteStatsAsync(ctx,
            (cToken, perms) => DoGetManagePageForNameAndPermissionAsync(name, perms, cToken, repo, token));

    private Task<IResult> RenameBlogEntryAsync(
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
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        return ManageCommandResults.ExecuteNoContentAsync(auth, ctx,
            (uid, cToken) => DoSubmitSetAuthorForNameAsync(name, uid, isPublic, authorCommand, cToken, repo, token));
    }
    
    private Task<IResult> PruneBlogEntryRevisionsAsync(
        string name, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        CancellationToken token)
    {
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        return ManageCommandResults.ExecuteNoContentAsync(auth, ctx,
            (uid, cToken) => DoPruneBlogEntryAsync(name, isPublic, uid, cToken, repo, token));
    }

    private Task<IResult> DeleteBlogEntryAsync(
        string name, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        CancellationToken token)
    {
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        return ManageCommandResults.ExecuteNoContentAsync(auth, ctx,
            (uid, cToken) => DoDeleteBlogEntryAsync(name, isPublic, uid, cToken, repo, token));
    }
}
