using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using KotlinScopeFunctions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using RazorSlices;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Storage;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;
using CsSsg.Src.RateLimiting;
using static CsSsg.Src.Post.RepositorySupport;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Slices.Media;
using CsSsg.Src.Slices.ViewModels.Media;
using CsSsg.Src.Slices.ViewModels;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Media;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl
{
    private static readonly IManageCommand.PostVisibility[] ForbiddenVisibilities =
        [IManageCommand.PostVisibility.Public];

    private static string LinkForName(string? name)
        => $"{MEDIA_PREFIX}/{name}";
    private static string ActionLinkForName(string? name, string action = EDIT_SUFFIX)
        => LinkForName(name) + action;
    private static string ManageLinkForName(string name)
        => LinkForName(name) + MANAGE_SUFFIX;

    private void AddMediaHtmlRoutes(WebApplication app)
    {
        app.MapGet(MEDIA_PREFIX,
            ExtractUidFromClaimsThenInvokeGetAllAvailableMediaThenTransformResult(
                    listing =>
                    {
                        var listingViewModel = new MediaListing(_makeHeader(),
                            listing.Select(e =>
                                new MediaListingEntry(e.Slug, LinkForName(e.Slug), e.ContentType, e.Size,
                                    e.TotalSize, e.AuthorHandle, StringListToTags(e.Tags), e.LastModified,
                                    e.RevisionCount,
                                    ManageLinkForName(e.Slug).TakeIf(_ => e.AccessLevel.IsWrite)
                                )),
                            ToNewPage: MEDIA_PREFIX + NEW_SLUG);

                        return TypedResults.RazorSlice<MediaListingView, MediaListing>(listingViewModel);
                    }
                ))
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewMedia);

        app.MapGet(MEDIA_PREFIX + NAME_SLUG, InvokeDoGetMediaAsync)
            .UseCookieAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewMediaObjects)
            .AddContentAccessPermissionsFilter()
            .AddIfModifiedSinceFilter();

        app.MapGet(MEDIA_PREFIX + NAME_SLUG + EDIT_SUFFIX, GetMediaUpdaterForName)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWritePermissionsFilter();

        app.MapPost(MEDIA_PREFIX + NAME_SLUG, SubmitMediaUpdateFormForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaUploads)
            .AddContentAccessPermissionsFilter()
            .AddWritePermissionsFilter();

        app.MapGet(MEDIA_PREFIX + NEW_SLUG, GetMediaCreator)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddWritePermissionsFilter();

        app.MapPost(MEDIA_PREFIX, SubmitMediaCreationFormAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaUploads)
            .AddWritePermissionsFilter();

        app.MapGet(MEDIA_PREFIX + NAME_SLUG + MANAGE_SUFFIX, GetManagePageForNameAsync)
            .UseCookieAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewMediaHistory)
            .AddContentAccessPermissionsFilter();

        app.MapPost(MEDIA_PREFIX + NAME_SLUG + SUBMIT_RENAME_SUFFIX, SubmitRenameForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();

        app.MapPost(MEDIA_PREFIX + NAME_SLUG + SUBMIT_TAGS_SUFFIX, SubmitChangeTagsForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();

        app.MapPost(MEDIA_PREFIX + NAME_SLUG + SUBMIT_AUTHOR_SUFFIX, SubmitChangeAuthorForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();

        app.MapPost(MEDIA_PREFIX + NAME_SLUG + SUBMIT_DELETE_SUFFIX, SubmitDeleteForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();

        app.MapPost(MEDIA_PREFIX + NAME_SLUG + SUBMIT_PRUNE_SUFFIX, SubmitPruneForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();
    }

    private static Results<NotFound, RazorSlice<Upload>> GetMediaUpdaterForName(
        string name, HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo, IAntiforgery af)
    {
        auth.RequireUid();
        var aft = af.GetAndStoreTokens(ctx);
        return RenderUploadPage(name, aft);
    }

    // When nameSlug is null, then we are rendering the edit for the create page.
    private static Results<NotFound, RazorSlice<Upload>> RenderUploadPage(string? nameSlug, AntiforgeryTokenSet aft)
        => ContentPageHelpers.RenderUploadPage(MEDIA_PREFIX, _makeHeader(), nameSlug, aft);

    private async Task<IResult> SubmitMediaUpdateFormForNameAsync(
        string name, IFormFile upload, HttpContext ctx, ClaimsPrincipal auth, StorageConnections conns,
        IAntiforgery af, CancellationToken token)
    {
        var isPublic = ctx.TryGetTags()?.Contains(Post.RepositoryConstants.TAG_PUBLIC) ?? false;
        var cToken = ctx.RequireConcurrencyToken();

        var(uObject, uStream) = upload.ToObject();
        var result = await DoSubmitMediaEditForNameAsync(name, auth, uObject, uStream, isPublic,
            cToken, conns, token, upload.Length);
        return result.Match(
            FailureExtensions.AsResult,
            () => Results.Redirect(LinkForName(name)));
    }

    private static RazorSlice<Upload> GetMediaCreator(
        HttpContext ctx, ClaimsPrincipal auth, IAntiforgery af, CancellationToken token)
    {
        auth.RequireUid();
        var aft = af.GetAndStoreTokens(ctx);
        var page = RenderUploadPage(null, aft);
        return (RazorSlice<Upload>)page.Result;
    }

    private async Task<IResult> SubmitMediaCreationFormAsync(
        IFormFile upload, ClaimsPrincipal auth, StorageConnections conns,
        IAntiforgery af, CancellationToken token)
    {
        auth.RequireUid();
        var (uObject, uStream) = upload.ToObject();
        var result = await DoSubmitMediaCreationAsync(upload.FileName, uObject, uStream, auth,
            conns, token, upload.Length);
        return result.Match(insertedName => Results.Redirect(LinkForName(insertedName)),
            FailureExtensions.AsResult);
    }

    private async Task<Results<RazorSlice<ManageEntryBase>, NotFound, Conflict>>
    GetManagePageForNameAsync(string name, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        IAntiforgery af, CancellationToken token)
    {
        var aft = af.GetAndStoreTokens(ctx);
        var (statsResult, perms) = await ManageCommandResults.FetchManageStatsAsync(ctx,
            (cToken, perms) => DoGetManagePageForNameAndPermissionAsync(name, perms, cToken, repo, token));
        if (statsResult.IsLeft)
            return statsResult.Match<Results<RazorSlice<ManageEntryBase>, NotFound, Conflict>>(
                _ => throw new InvalidOperationException("unexpected: right state"),
                failure => failure switch
                {
                    Failure.NotFound => TypedResults.NotFound(),
                    Failure.Conflict => TypedResults.Conflict(),
                    _ => throw UnexpectedEnumValueException.Create(failure)
                });
        var stats = statsResult.Match(
            s => s,
            _ => throw new InvalidOperationException("unexpected: left state"));
        var hasWritePermission = ctx.TryGetAccessLevel()?.IsWrite ?? false;

        var editActions = hasWritePermission
            ? ManageEntryActions.Create(aft, perms.Visibility,
                suffix => ActionLinkForName(name, suffix), SUBMIT_TAGS_SUFFIX)
            : null;


        if (ForbiddenVisibilities.Contains(perms.Visibility))
            throw new InvalidOperationException($"media:{name}: invalid visibility: {perms.Visibility}");

        return TypedResults.RazorSlice<CsSsg.Src.Slices.Post.ManageEntryView, ManageEntryBase>(
            new MediaManageEntry(_makeHeader(), name, stats.ContentType, stats.Size,
                stats.TotalSize, stats.Revisions, editActions));
    }

    private async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitRenameForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        IAntiforgery aft, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        return await ManageCommandForms.SubmitAsync<IManageCommand.Rename>(form, IManageCommand.FormFrom.Rename,
            async renameCommand => (await DoSubmitRenameForNameAsync(name, uid, renameCommand, cToken, repo, token))
                .Match(s => Results.Redirect(LinkForName(s)), FailureExtensions.AsResult));
    }

    private async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitChangeTagsForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        IAntiforgery aft, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        return await ManageCommandForms.SubmitAsync<IManageCommand.SetTags>(form, IManageCommand.FormFrom.Tags,
            async setTagsCommand => (await DoSubmitChangeTagsForNameAsync(name, uid, setTagsCommand, cToken, repo,
                    token))
                .Match(FailureExtensions.AsResult, () => Results.Redirect(MEDIA_PREFIX)));
    }

    private async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitChangeAuthorForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        IAntiforgery aft, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var initiallyPublic = ctx.TryGetTags()?.Contains(Post.RepositoryConstants.TAG_PUBLIC) ?? false;
        return await ManageCommandForms.SubmitAsync<IManageCommand.SetAuthor>(form, IManageCommand.FormFrom.Author,
            async authorCommand => (await DoSubmitSetAuthorForNameAsync(name, uid, initiallyPublic, authorCommand,
                    cToken, repo, token))
                .Match(_ => Results.Redirect(MEDIA_PREFIX), FailureExtensions.AsResult));
    }

    private async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitDeleteForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, StorageConnections conns,
        IAntiforgery aft, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var initiallyPublic = ctx.TryGetTags()?.Contains(Post.RepositoryConstants.TAG_PUBLIC) ?? false;
        return await ManageCommandForms.SubmitAsync<IManageCommand.Delete>(form, IManageCommand.FormFrom.Delete,
            async _ => (await DoDeleteMediumAsync(name, initiallyPublic, uid, cToken, conns, token))
                .Match(FailureExtensions.AsResult, () => Results.Redirect(MEDIA_PREFIX)));
    }

    private async Task<IResult> SubmitPruneForNameAsync(string name, IFormCollection form,
        ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, IAntiforgery aft, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var initiallyPublic = ctx.TryGetTags()?.Contains(Post.RepositoryConstants.TAG_PUBLIC) ?? false;
        return await ManageCommandForms.SubmitAsync<IManageCommand.PruneRevisions>(
            form, IManageCommand.FormFrom.Prune,
            async _ => (await DoPruneMediaRevisionsAsync(name, initiallyPublic, uid, cToken, repo, token))
                .Match(FailureExtensions.AsResult, () => Results.Redirect(ManageLinkForName(name))));
    }

    private static PostLayout _makeHeader()
        => ContentPageHelpers.MakeHeader(MEDIA_PREFIX);
}

file static class RoutingExtensionsHtmlHelpers
{
    extension(IFormFile file)
    {
        internal (ContentBlob, Stream) ToObject()
            => (new ContentBlob(file.ContentType, ":inline:", -1), file.OpenReadStream());
    }

}
