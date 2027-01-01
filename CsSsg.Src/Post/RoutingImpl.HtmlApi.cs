using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using KotlinScopeFunctions;
using LanguageExt;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using RazorSlices;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Slices.Post;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Post;
using static RepositorySupport;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl
{
    internal static string LinkForName(string? name)
        => RoutingExtensions.LinkForName(name);
    private static string ActionLinkForName(string? name, string action = EDIT_SUFFIX)
        => LinkForName(name) + action;
    private static string ManageLinkForName(string name)
        => LinkForName(name) + MANAGE_SUFFIX;

    internal void AddBlogHtmlRoutes(WebApplication app)
    {
        app.MapGet(BLOG_PREFIX,
            TryExtractUidFromOptionalClaimsThenInvokeGetAllAvailableBlogEntriesThenTransformResultAsync(
                    (listing, uid) =>
                    {
                        var listingViewModel = new Listing(_makeHeader(uid.HasValue),
                            listing.Select(e =>
                                new ListingEntry(e.LatestTitle, LinkForName(e.Slug),
                                    e.AuthorHandle, StringListToTags(e.Tags), e.LastModified,
                                    e.RevisionCount,
                                    ManageLinkForName(e.Slug).TakeIf(_ => e.AccessLevel == AccessLevel.FullControl)
                                ))
                        );

                        return TypedResults.RazorSlice<BlogListing, Listing>(listingViewModel);
                    })
            )
            .UseCookieAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewPosts);

        app.MapGet(BLOG_PREFIX + NAME_SLUG, GetBlogEntryHtmlForNameAsync)
            .UseCookieAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewPosts)
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter()
            .AddIfModifiedSinceFilter(variesByAuthentication: true);

        AddBlogHtmlCommentRoutes(app);
        AddBlogSearchHtmlRoute(app);

        app.MapGet(BLOG_PREFIX + NAME_SLUG + EDIT_SUFFIX, GetBlogEntryEditorForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostContentWrites)
            .AddContentAccessPermissionsFilter()
            .AddWritePermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + EDIT_SUFFIX, PostBlogEntryEditorForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostContentWrites)
            .AddContentAccessPermissionsFilter()
            .AddWritePermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG, SubmitBlogEntryEditFormForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostContentWrites)
            .AddContentAccessPermissionsFilter()
            .AddWritePermissionsFilter();

        app.MapGet(BLOG_PREFIX + NEW_SLUG, GetBlogEntryCreatorAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostContentWrites)
            .AddWritePermissionsFilter();

        app.MapPost(BLOG_PREFIX + NEW_SLUG, PostBlogEntryCreatorAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostContentWrites)
            .AddWritePermissionsFilter();

        app.MapPost(BLOG_PREFIX, SubmitBlogEntryCreationFormAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostContentWrites)
            .AddWritePermissionsFilter();

        app.MapGet(BLOG_PREFIX + NAME_SLUG + MANAGE_SUFFIX, GetManagePageForNameAsync)
            .UseCookieAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewPostHistory)
            .AddContentAccessPermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + SUBMIT_RENAME_SUFFIX, SubmitRenameForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + SUBMIT_TAGS_SUFFIX, SubmitChangeTagsForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + SUBMIT_AUTHOR_SUFFIX, SubmitChangeAuthorForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + SUBMIT_DELETE_SUFFIX, SubmitDeleteForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + SUBMIT_PRUNE_SUFFIX, SubmitPruneForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.PostMetadataWrites)
            .AddContentAccessPermissionsFilter()
            .AddWriteMetadataPermissionsFilter();

        app.MapGet("/", () => Results.Redirect(BLOG_PREFIX));
        app.MapGet("/contact", () => Results.Redirect(LinkForName("contact")));
    }

    private async Task<Results<RazorSlice<BlogEntry>, NotFound, Conflict>>
    GetBlogEntryHtmlForNameAsync(string name, HttpContext ctx, ClaimsPrincipal? auth, AppDbContext repo,
        IAntiforgery af, CancellationToken token, int revision = 0)
    {
        var uid = auth?.TryGetUid();
        var cToken = ctx.RequireConcurrencyToken();
        var contents = await DoGetRenderedBlogEntryForNameAsync(name, cToken, repo, token, revision);
        return contents.Match<Results<RazorSlice<BlogEntry>, NotFound, Conflict>>(
            content =>
            {
                ctx.SetModifiedSinceValue(content.LastModified);
                return TypedResults.RazorSlice<BlogEntryView, BlogEntry>(
                    _makeBlogEntry(name, ctx, uid, content, ctx.RequireCommentsAccessContext(),
                        af.GetAndStoreTokens(ctx), editingCommentId: null, editContents: null,
                        replyingToCommentId: null));
            },
            failure => failure == Failure.Conflict
                ? TypedResults.Conflict()
                : TypedResults.NotFound());
    }

    private static BlogEntry _makeBlogEntry(string name, HttpContext ctx, Guid? uid, PostContents content,
        CommentsAccessContext accessContext, AntiforgeryTokenSet aft, Guid? editingCommentId, string? editContents,
        Guid? replyingToCommentId)
    {
        var hasWritePermission = ctx.TryGetAccessLevel()?.IsWrite ?? false;
        return new BlogEntry(
            _makeHeader(uid.HasValue),
            Title: content.Title,
            Contents: new HtmlString(content.Body),
            ToEditPage: hasWritePermission ? ActionLinkForName(name) : null,
            Comments: _makeComments(name, content.Comments, accessContext, uid.HasValue, aft,
                editingCommentId, editContents, replyingToCommentId));
    }

    private Task<Results<NotFound, Conflict, RazorSlice<BlogEntryEdit>>>
    GetBlogEntryEditorForNameAsync(string name, HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        IAntiforgery af, CancellationToken token)
    {
        auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var aft = af.GetAndStoreTokens(ctx);
        return RenderEditPageAsync(name, cToken, null, repo, aft, token);
    }

    private Task<Results<NotFound, Conflict, RazorSlice<BlogEntryEdit>>>
    PostBlogEntryEditorForNameAsync(string name, [FromForm] EditorFormContents contents, HttpContext ctx,
    ClaimsPrincipal auth, AppDbContext repo, IAntiforgery af,
    CancellationToken token)
    {
        auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var aft = af.GetTokens(ctx);
        return RenderEditPageAsync(name, cToken, contents, repo, aft, token);
    }

    // unify the handling for both GET and POST:
    // if both formTitle and formContents are null then GET endpoint was matched and we fetch from cache;
    // if neither are null then POST was matched and use contents. The handler lambda is responsible for CSRF validation
    // When nameSlug is null, then we are rendering the edit for the create page.
    private async Task<Results<NotFound, Conflict, RazorSlice<BlogEntryEdit>>> RenderEditPageAsync(
        string? nameSlug, SharedContent.ConcurrencyToken cToken, Contents? formData, AppDbContext repo,
        AntiforgeryTokenSet aft, CancellationToken token)
    {
        var isCreatePage = nameSlug is null;
        Contents? content = formData;
        Failure? failure = null;
        if (content is null && nameSlug is not null)
        {
            var fetched = await FetchMarkdownAsync(nameSlug, cToken, repo, token);
            fetched.IfLeft(f => failure = f);
            fetched.IfRight(c => content = c);
        }
        if (failure is not null && !isCreatePage)
            return failure.Value == Failure.Conflict
                ? TypedResults.Conflict()
                : TypedResults.NotFound();

        // edit page for create; compute name slug
        if (content is not null && isCreatePage)
            nameSlug = content.ComputeSlugName();

        var htmlContents = content is null ? null : RenderHtml(content);
        var toPreviewPage = LinkForName(NEW_SLUG[1..]);
        var toSubmitPage = LinkForName("");
        if (!isCreatePage)
        {
            toPreviewPage = ActionLinkForName(nameSlug);
            toSubmitPage = LinkForName(nameSlug);
        }

        return TypedResults.RazorSlice<BlogEntryEditView, BlogEntryEdit>(
            new BlogEntryEdit(_makeHeader(true), aft,
                PreviewHtml: new HtmlString(htmlContents?.Body),
                EditContents: content,
                ToPreviewPage: toPreviewPage, ToSubmitPage: toSubmitPage,
                CandidateSlugNameForNewPost: isCreatePage ? nameSlug: null,
                IsNewPost: isCreatePage));
    }

    private async Task<IResult> SubmitBlogEntryEditFormForNameAsync(
        string name, [FromForm] EditorFormContents contents, HttpContext ctx, ClaimsPrincipal auth,
        AppDbContext repo,
        IAntiforgery af, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoSubmitBlogEntryEditForNameAsync(name, uid, contents, isPublic, cToken,
            repo, token);
        return result.Match(
            FailureExtensions.AsResult,
            () => Results.Redirect(LinkForName(name)));
    }

    private async Task<RazorSlice<BlogEntryEdit>>
    GetBlogEntryCreatorAsync(HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        IAntiforgery af, CancellationToken token)
    {
        auth.RequireUid();
        var cToken = new SharedContent.ConcurrencyToken();
        var aft = af.GetAndStoreTokens(ctx);
        var page = await RenderEditPageAsync(null, cToken, null, repo, aft, token);
        return (RazorSlice<BlogEntryEdit>)page.Result;
    }

    private async Task<RazorSlice<BlogEntryEdit>>
    PostBlogEntryCreatorAsync([FromForm] EditorFormContents contents, HttpContext ctx, ClaimsPrincipal auth,
        AppDbContext repo, IAntiforgery af, CancellationToken token)
    {
        auth.RequireUid();
        var cToken = new SharedContent.ConcurrencyToken();
        var aft = af.GetTokens(ctx);
        var page = await RenderEditPageAsync(null, cToken, contents, repo, aft, token);
        return (RazorSlice<BlogEntryEdit>)page.Result;
    }

    private async Task<IResult> SubmitBlogEntryCreationFormAsync(
        [FromForm] EditorFormContents content, ClaimsPrincipal auth, AppDbContext repo,
        IAntiforgery af, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var result = await DoSubmitBlogEntryCreationAsync(content, uid, repo, token);
        return result.Match(insertResult => Results.Redirect(LinkForName(insertResult)),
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
        var lastRevision = (Revision)stats.Revisions.First(r => r is Revision);
        var hasWritePermission = ctx.TryGetAccessLevel()?.IsWrite ?? false;

        var editActions = hasWritePermission
            ? ManageEntryActions.Create(aft, perms.Visibility,
                suffix => ActionLinkForName(name, suffix), SUBMIT_TAGS_SUFFIX)
            : null;

        return TypedResults.RazorSlice<ManageEntryView, ManageEntryBase>(
            new ManageEntry(_makeHeader(true), name, lastRevision.Title, lastRevision.ContentLength,
                stats.Revisions, editActions));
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
                .Match(FailureExtensions.AsResult, () => Results.Redirect(BLOG_PREFIX)));
    }

    private async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitChangeAuthorForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        IAntiforgery aft, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var initiallyPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        return await ManageCommandForms.SubmitAsync<IManageCommand.SetAuthor>(form, IManageCommand.FormFrom.Author,
            async authorCommand => (await DoSubmitSetAuthorForNameAsync(name, uid, initiallyPublic, authorCommand,
                    cToken, repo, token))
                .Match(_ => Results.Redirect(BLOG_PREFIX), FailureExtensions.AsResult));
    }

    private async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitDeleteForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo,
        IAntiforgery aft, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var initiallyPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        return await ManageCommandForms.SubmitAsync<IManageCommand.Delete>(form, IManageCommand.FormFrom.Delete,
            async _ => (await DoDeleteBlogEntryAsync(name, initiallyPublic, uid, cToken, repo, token))
                .Match(FailureExtensions.AsResult, () => Results.Redirect(BLOG_PREFIX)));
    }

    private async Task<IResult> SubmitPruneForNameAsync(string name, IFormCollection form,
        ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, IAntiforgery aft, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var initiallyPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        return await ManageCommandForms.SubmitAsync<IManageCommand.PruneRevisions>(
            form, IManageCommand.FormFrom.Prune,
            async _ => (await DoPruneBlogEntryAsync(name, initiallyPublic, uid, cToken, repo, token))
                .Match(FailureExtensions.AsResult, () => Results.Redirect(ManageLinkForName(name))));
    }

    private static PostLayout _makeHeader(bool isLoggedIn)
        => new PostLayout(
            NewPostLink: isLoggedIn ? LinkForName(NEW_SLUG[1..]) : null,
            MediaHomeLink: isLoggedIn
                ? Media.RoutingConstants.MEDIA_PREFIX + Media.RoutingConstants.LIST_SUFFIX
                : null,
            UserLink: isLoggedIn
                ? User.RoutingConstants.USER_PREFIX
                : User.RoutingConstants.LOGIN_ENDPOINT
        );
}
