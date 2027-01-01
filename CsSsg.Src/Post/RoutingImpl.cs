using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using CsSsg.Src.Auth;
using LanguageExt;
using Microsoft.AspNetCore.Mvc;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Blog;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Observability;
using static CsSsg.Src.Post.FilterConfigurationExtensions;
using static CsSsg.Src.Post.RepositorySupport;
using static CsSsg.Src.Post.SharedContent;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;

namespace CsSsg.Src.Post;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl(Features flags, ILoggerFactory loggerFactory, IFusionCache cache,
    AppMetrics metrics)
{
    private readonly IFusionCache _cache = cache;
    private readonly ILogger<Routing> _logger = loggerFactory.CreateLogger<Routing>();
    private readonly AppMetrics _metrics = metrics;
    private readonly ILoggerFactory _loggerFactory = loggerFactory;

    internal void AddBlogRoutes(WebApplication app, string apiPrefix)
    {
        flags.Gate(Features.HtmlApi, () => AddBlogHtmlRoutes(app));
        flags.Gate(Features.JsonApi, () => AddBlogJsonRoutes(app, apiPrefix));
    }

    private static partial class CacheHelpers
    {
        internal static string HtmlBodyKey(string name, int revision)
            => ContentCacheHelpers.MaybeAppendRevision($"html.body/{name}", revision);

        internal static string MarkdownContentsKey(string name, int revision)
            => ContentCacheHelpers.MaybeAppendRevision($"md/{name}", revision);

        internal static string RevisionsKey(string name)
            => $"post.revisions/{name}";

        internal static string SlugTag(string name)
            => $"post.*/{name}";

        internal static string ListingKey(Guid? uid, ListingFilter flags, DateTimeOffset dateUtc, int limit,
            ICollection<string> xTags)
        {
            var flagUser = (flags & ListingFilter.UserOnly) == ListingFilter.UserOnly ? ";useronly" : "";
            var flagPub = (flags & ListingFilter.Tags) == ListingFilter.Tags ? ";tagonly" : "";
            var flagXtags = xTags.Count > 0 ? ";xtags=" + string.Join(":", xTags) : "";
            return $"listing/{uid}{flagUser}{flagPub}{flagXtags};{dateUtc};{limit}";
        }

        internal static readonly string[] HtmlBodyTags = ["html"];
        internal static readonly string[] MarkdownContentTags = ["md"];
        internal static List<string> ListingTags(Guid? uid, bool isPublic)
            => ContentCacheHelpers.ListingTags("listing", uid, isPublic);
    }

    internal static Task InvalidateListingCachesForUserAsync(IFusionCache cache, Guid uid, CancellationToken token)
        => ContentCacheHelpers.InvalidateListingCachesForUserAsync(cache, "listing", uid, token);

    /// <summary>
    /// Get the rendered HTML entry that can be consumed by views, if allowed.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <param name="revision">optional revision number</param>
    /// <returns>the rendered contents, otherwise the <see cref="Failure"/> that prevented the fetch</returns>
    public async Task<Either<Failure, PostContents>> DoGetRenderedBlogEntryForNameAsync(string name,
        ConcurrencyToken cToken, AppDbContext repo, CancellationToken token, int revision = 0)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "read");
        var entry = await _cache.GetOrSetAsync<Either<Failure, PostContents>>(
            CacheHelpers.HtmlBodyKey(name, revision), async (ctx, _) =>
        {
            var contents = await FetchMarkdownAsync(name, cToken, repo, token, revision);
            if (contents.Match(_ => false, f => f == Failure.Conflict))
                ContentCacheHelpers.SkipCacheWrite(ctx.Options);
            return contents.Map(RenderHtml);
        }, tags: CacheHelpers.HtmlBodyTags.Concat([CacheHelpers.SlugTag(name)]), token: token);
        return operation.Track(entry);
    }

    /// <summary>
    /// Commits an update to post contents.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="uid">committer id</param>
    /// <param name="cEntry">new contents</param>
    /// <param name="isPublic">whether the post is public (only affects cache invalidations)</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public async Task<Option<Failure>> DoSubmitBlogEntryEditForNameAsync(
        string name, Guid uid, Contents cEntry, bool isPublic, ConcurrencyToken cToken,
        AppDbContext repo, CancellationToken token)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "update");
        if ((await repo.UpdateContentAsync(uid, name, cEntry, cToken, token)).ToNullable() is { } f)
        {
            operation.SetResult(f);
            return f;
        }
        ContentRoutingLogging.LogUpdater_CommitBySlugName(_logger, name);
        await _clearCacheEntriesAsync(new InsertResult(name, false), token);
        ContentRoutingLogging.LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(_logger, "updater",
            name, uid, isPublic);
        await _cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, isPublic), token: token);
        return operation.Track(Option<Failure>.None);
    }

    /// <summary>
    /// Creates a new post, resolving duplicate slug name if applicable.
    /// </summary>
    /// <param name="cEntry">new contents</param>
    /// <param name="uid">author id</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the result of creating, <see cref="Either"/> <see cref="Failure"/> or inserted slug name</returns>
    public async Task<Either<Failure, string>> DoSubmitBlogEntryCreationAsync(Contents cEntry, Guid uid,
        AppDbContext repo, CancellationToken token, string? slugOverride = null)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "create");
        RoutingLogging.LogSubmitNew_ForTitleWithUidAndPublic(_logger, cEntry.Title, uid);
        var insertStatus = await repo.CreateContentAsync(uid, cEntry, token, slugOverride);
        ContentRoutingLogging.LogSubmitNew_InsertResultByStatus(_logger, insertStatus);
        var insertedName = default(InsertResult);
        var failCode = default(Failure);
        insertStatus.Match(
            inserted => insertedName = inserted,
            f => failCode = f
        );
        if (failCode != default)
        {
            operation.SetResult(failCode);
            return failCode;
        }
        await _clearCacheEntriesAsync(insertedName, token);
        if (!insertedName.DidDuplicateResolution)
            await ContentAccessPermissionFilter.InvalidateAccessCacheForKeyAsync(_logger, _cache,
                ContentAccessFilterConfig, "insert", insertedName.InsertedName, token);
        // we don't invalidate the listing caches because the insert won't cause the cached snapshot to become invalid
        // (unlike temporal or permissions update)
        operation.SetResult("success");
        return insertedName.InsertedName;
    }

    /// <summary>
    /// Renders <see cref="IManageCommand.Stats"/> for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="tags">post's current tags (to be supplied by caller)</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the <see cref="IManageCommand.Stats"/> for the post referenced by slug</returns>
    /// <exception cref="InvalidOperationException">
    /// if there was an internal error due to missing middleware filtering
    /// </exception>
    public async Task<Either<Failure, IManageCommand.Stats>> DoGetManagePageForNameAndPermissionAsync(
        string name, IManageCommand.PostTags tags, ConcurrencyToken cToken,
        AppDbContext repo, CancellationToken token)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "read");
        var revisionsResult = await DoGetRevisionsForContentAsync(name, cToken, repo, token);
        var result = revisionsResult.Map(revisions => new IManageCommand.Stats
        {
            Revisions = revisions,
            Tags = tags
        });
        return operation.Track(result);
    }

    /// <summary>
    /// Submits a rename for a post.
    /// </summary>
    /// <param name="name">(old) slug name</param>
    /// <param name="uid">author id</param>
    /// <param name="renameCommand">rename destination details</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     the result of renaming with duplicate slug resolution,
    ///     <see cref="Either"/> <see cref="Failure"/> or new slug name
    /// </returns>
    public async Task<Either<Failure, string>> DoSubmitRenameForNameAsync(
        string name, Guid uid, IManageCommand.Rename renameCommand, ConcurrencyToken cToken,
        AppDbContext repo, CancellationToken token)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "rename");
        var newSlug = Contents.ComputeSlugName(renameCommand.RenameTo);
        ContentRoutingLogging.LogSubmitManage_RenameBySlug(_logger, name, uid, newSlug);
        var renameResult = await repo.UpdateSlugAsync(uid, name, newSlug, cToken, token);
        ContentRoutingLogging.LogSubmitManage_RenameResultByStatus(_logger, renameResult);

        if (renameResult.IsRight)
            // invalidate cache entries related to old name and listings that contain the slug
            await Task.WhenAll(
                    ContentAccessPermissionFilter.InvalidateAccessCacheAsync(_logger, _cache,
                        ContentAccessFilterConfig, "manager:rename", token),
                    _cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, true), token: token).AsTask(),
                    _clearCacheEntriesAsync(new InsertResult(name, false), token));
        return operation.Track(renameResult);
    }

    /// <summary>
    /// Submits a change of permissions for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="uid">author id</param>
    /// <param name="tagsCommand">new permissions</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public async Task<Option<Failure>> DoSubmitChangeTagsForNameAsync(
        string name, Guid uid, IManageCommand.SetTags tagsCommand, ConcurrencyToken cToken,
        AppDbContext repo, CancellationToken token)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "tags");
        var newTags = tagsCommand.Tags;
        ContentRoutingLogging.LogSubmitManage_ChangeTagsBySlug(_logger, name, uid, newTags);
        var changeTagsResult = await repo.UpdatePermissionsAsync(uid, name, newTags, cToken, token);
        ContentRoutingLogging.LogSubmitManage_ChangeTagsResultByStatus(_logger, changeTagsResult);

        if (changeTagsResult.IsNone)
        {
            await Task.WhenAll(
                ContentAccessPermissionFilter.InvalidateAccessCacheForKeyAsync(_logger, _cache,
                    ContentAccessFilterConfig, "manager:chperm", name, token).AsTask(),
                _cache.RemoveAsync(CacheHelpers.RevisionsKey(name), token: token).AsTask(),
                IfModifiedSinceFilter.InvalidateAccessCacheForKeyAsync(_logger, _cache, IfModifiedSinceConfig,
                    "manager:chperm", name, token),
                _cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, true), token: token).AsTask(),
                ContentAccessPermissionFilter.InvalidateAccessCacheAsync(_logger, _cache,
                    ContentAccessFilterConfig, "manager:chperm", token));
        }
        return operation.Track(changeTagsResult);
    }

    /// <summary>
    /// Submits a change of author for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="uid">author id</param>
    /// <param name="isPublic">true if the post has anonymous read/listable permissions</param>
    /// <param name="authorCommand">new author details</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     the result of changing author,
    ///     <see cref="Either"/> <see cref="Failure"/> or new author's <see cref="Guid"/>
    /// </returns>
    public async Task<Either<Failure, Guid>> DoSubmitSetAuthorForNameAsync(
        string name, Guid uid, bool isPublic, IManageCommand.SetAuthor authorCommand, ConcurrencyToken cToken,
        AppDbContext repo, CancellationToken token)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "author");
        var newAuthor = authorCommand.NewAuthor;
        ContentRoutingLogging.LogSubmitManage_ChangeAuthorBySlug(_logger, name, uid, newAuthor);
        var changeAuthorResult = await repo.UpdateAuthorAsync(uid, name, newAuthor, cToken, token);
        ContentRoutingLogging.LogSubmitManage_ChangeAuthorResultByStatus(_logger, changeAuthorResult);
        if (changeAuthorResult.IsRight)
        {
            var newAuthorId = (Guid)changeAuthorResult.Case;
            // author changes affect comment access even on public posts (the new author gains full control)
            ContentRoutingLogging.LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(_logger,
                "manager:chauthor", name, uid, isPublic);
            await Task.WhenAll(
                IfModifiedSinceFilter.InvalidateAccessCacheForKeyAsync(_logger, _cache, IfModifiedSinceConfig,
                    "manager:chauthor", name, token),
                _cache.RemoveByTagAsync(
                [
                    ..CacheHelpers.ListingTags(uid, true),
                    ..CacheHelpers.ListingTags(newAuthorId, true)
                ], token: token).AsTask(),
                ContentAccessPermissionFilter.InvalidateAccessCacheAsync(_logger, _cache,
                    ContentAccessFilterConfig, "manager:chauthor", token));
        }
        return operation.Track(changeAuthorResult);
    }

    /// <summary>
    /// Submits a deletion request for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="isPublic">true if the post has anonymous read/listable permissions</param>
    /// <param name="uid">author id</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public async Task<Option<Failure>> DoDeleteBlogEntryAsync(
        string name, bool isPublic, Guid uid, ConcurrencyToken cToken,
        AppDbContext repo, CancellationToken token)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "delete");
        ContentRoutingLogging.LogSubmitManage_ExecuteDeleteForSlug(_logger, name, uid);
        var execDeleteResult = await repo.DeleteContentAsync(uid, name, cToken, token);
        RoutingLogging.LogSubmitManage_DeleteResultByStatus(_logger, execDeleteResult);
        // ReSharper disable once ReturnValueOfPureMethodIsNotUsed
        await execDeleteResult.IfNoneAsync(async () =>
        {
            ContentRoutingLogging.LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(_logger,
                "manager:delete", name, uid, false);
            await Task.WhenAll(
                await ContentAccessPermissionFilter.InvalidateAccessCacheForKeyAsync(_logger, _cache,
                    ContentAccessFilterConfig, "manager:delete", name, token)
                    .AsTask(),
                _cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, isPublic), token: token)
                    .AsTask(),
                ContentAccessPermissionFilter.InvalidateAccessCacheAsync(_logger, _cache,
                    ContentAccessFilterConfig, "manager:delete", token),
                _clearCacheEntriesAsync(new InsertResult(name, false), token, true)
            );
            return default;
        });
        return operation.Track(execDeleteResult);
    }

    /// <summary>
    /// Prunes non-latest revisions and history for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="isPublic">true if the post has anonymous read/listable permissions</param>
    /// <param name="uid">actor id</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public async Task<Option<Failure>> DoPruneBlogEntryAsync(string name, bool isPublic, Guid uid,
        ConcurrencyToken cToken, AppDbContext repo, CancellationToken token)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "prune");
        ContentRoutingLogging.LogSubmitManage_ExecutePruneForSlug(_logger, name, uid);
        var result = await repo.PrunePostRevisionsAsync(name, cToken, token);
        ContentRoutingLogging.LogSubmitManage_PruneResultByStatus(_logger, result);
        if (result.IsNone)
        {
            await Task.WhenAll(
                _cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, isPublic), token: token).AsTask(),
                _clearCacheEntriesAsync(new InsertResult(name, false), token, clearRevisions: true));
        }
        return operation.Track(result);
    }

    // the HtmlApi and JsonApi versions differ only in terms of output rendering and have the same logic in the middle
    // so wrap the unified path in a function and capture the output transformer
    // Query parameters accepted by the returned function:
    //      - user(str?=null) -> user email to query
    //      - limit(int=10) -> entry limit count
    //      - beforeOrAt(str[iso8601]?=null) -> timestamp of latest entry to fetch
    //      - xtags (multiple) -> list of auxiliary tag filters
    private Func<
            ClaimsPrincipal?, AppDbContext, CancellationToken,
            string?, int, string?, string[],
            Task<TR>>
    TryExtractUidFromOptionalClaimsThenInvokeGetAllAvailableBlogEntriesThenTransformResultAsync<TR>(
        Func<IEnumerable<Entry>, Guid?, TR> renderer)
        => async (ClaimsPrincipal? auth, AppDbContext repo, CancellationToken token,
            // suppress CS9099 because ASP.NET's reflection scans the lambda type not the delegate type for binding
            // and optionals
            #pragma warning disable CS9099
            [FromQuery] string? user = null, [FromQuery] int limit = 10, [FromQuery] string? beforeOrAt = null,
            [FromQuery] string[] xtags = null!) =>
            #pragma warning restore CS9099
        {
            if (!auth.TryGetUidAndSave(out var uid))
            {
                auth = AuthenticationExtensions.NullUser;
                uid = Guid.Empty;
            }

            var date = beforeOrAt is null
                ? DateTime.UtcNow
                : DateTime.Parse(beforeOrAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            xtags ??= [];

            var flags = default(ListingFilter);
            // anon -> public
            if (uid == Guid.Empty)
                flags |= ListingFilter.Tags;
            if (user is not null)
            {
                flags |= ListingFilter.UserOnly;
                var findResult = await repo.FindUserByEmailAsync(user, token);
                // don't overwrite uid just yet because we'll short circuit an empty listing on failure but still need
                // logged-in state
                var searchUid = findResult.Match(u => u, _ => Guid.Empty);
                if (searchUid == Guid.Empty)
                    return renderer(Enumerable.Empty<Entry>(), uid == Guid.Empty ? null : uid);
                // different user -> public, unless an admin is impersonating that user
                if (searchUid != uid && !auth!.HasAdminContentPermission())
                    flags |= ListingFilter.Tags;
                // safe to overwrite now so uid can be the filter parameter
                auth = auth.WithDifferentUserId(searchUid);
            }

            var listing = await DoGetAllAvailableBlogEntriesAsync(auth, flags, limit, date,
                repo, token, xtags);
            return renderer(listing, uid == Guid.Empty ? null : uid);
        };

    /// <summary>
    /// Lists the content entries available for the given user.
    /// </summary>
    /// <param name="user">user identity (null for anonymous)</param>
    /// <param name="flags">fetch filter (see <see cref="ListingFilter"/>)</param>
    /// <param name="limit">(pagination) maximum number of posts</param>
    /// <param name="beforeOrAtUtc">(pagination) timestamp to not query more recent than</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <param name="xTags">secondary filtering tags</param>
    /// <returns>a List of <see cref="Entry"/></returns>
    public async Task<IEnumerable<Entry>> DoGetAllAvailableBlogEntriesAsync(
        ClaimsPrincipal? user, ListingFilter flags, int limit, DateTimeOffset beforeOrAtUtc,
        AppDbContext repo, CancellationToken token,
        IList<string> xTags = null!)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "list");
        xTags ??= [];
        for (var i = 0; i < xTags.Count; i++)
            xTags[i] = xTags[i].ToLowerInvariant();

        var listing = await _cache.GetOrSetAsync(
            CacheHelpers.ListingKey(user.TryGetUid(), flags, beforeOrAtUtc, limit, xTags),
            _ => repo.GetAvailableContentAsync(user, flags, xTags, beforeOrAtUtc, limit, token),
            tags: CacheHelpers.ListingTags(user.TryGetUid(), true), token: token);
        operation.SetResult("success");
        return listing;
    }

    /// <summary>
    /// Lists the revision metadata for slug.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>an enumerable of revisions</returns>
    public async Task<Either<Failure, IEnumerable<IRevisionWithAuthor>>> DoGetRevisionsForContentAsync(
        string name, ConcurrencyToken cToken,
        AppDbContext repo, CancellationToken token)
    {
        using var operation = ContentOperation.Start(_metrics, "post", "history");
        var repos = await _cache.GetOrSetAsync<Either<Failure, IEnumerable<IRevisionWithAuthor>>>(
            CacheHelpers.RevisionsKey(name), async (ctx, _) =>
            {
                var result = await repo.GetRevisionsForContentAsync(name, cToken, token);
                if (result.Match(_ => false, f => f == Failure.Conflict))
                    ContentCacheHelpers.SkipCacheWrite(ctx.Options);
                return result;
            },
            token: token);
        return operation.Track(repos);
    }

    /// <summary>
    /// Fetches markdown contents for slug (at revision).
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <param name="revision">optional revision number</param>
    /// <returns>the contents, or the <see cref="Failure"/> that prevented the fetch</returns>
    public Task<Either<Failure, PostContents>> FetchMarkdownAsync(string? name, ConcurrencyToken cToken,
        AppDbContext repo, CancellationToken token, int revision = 0)
    {
        if (name is null)
            return Task.FromResult<Either<Failure, PostContents>>(Failure.NotFound);

        return _cache.GetOrSetAsync<Either<Failure, PostContents>>(
            CacheHelpers.MarkdownContentsKey(name, revision), async (ctx, _) =>
        {
            var contents = await repo.GetContentAsync(name, cToken, token, revision);
            // a conflict is a transient state caused by a stale permissions snapshot; caching it would keep
            // answering with the same failure after the access cache entry has been invalidated
            if (contents.Match(_ => false, f => f == Failure.Conflict))
                ContentCacheHelpers.SkipCacheWrite(ctx.Options);
            return contents;
        }, tags: CacheHelpers.MarkdownContentTags.Concat([CacheHelpers.SlugTag(name)]), token: token).AsTask();
    }

    private async Task _clearCacheEntriesAsync(InsertResult result, CancellationToken token,
        bool clearRevisions = false)
    {
        var name = result.InsertedName;
        RoutingLogging.LogContentCacher_ClearForSlug(_logger, name);
        await Task.WhenAll(
            _cache.RemoveAsync(CacheHelpers.MarkdownContentsKey(name, 0), token: token).AsTask(),
            _cache.RemoveAsync(CacheHelpers.RevisionsKey(name), token: token).AsTask(),
            IfModifiedSinceFilter.InvalidateAccessCacheForKeyAsync(_logger, _cache, IfModifiedSinceConfig,
                "content:clear", name, token));
        if (clearRevisions)
            await _cache.RemoveByTagAsync(CacheHelpers.SlugTag(name), token: token);
    }

    private static Contents RenderHtml(Contents contents) => contents with
    {
        Body = MarkdownHandler.RenderMarkdownToHtmlArticle(contents.Body)
    };

}

internal static partial class RoutingLogging
{
    [LoggerMessage(LogLevel.Debug, "content cacher: clear slug {name}")]
    internal static partial void LogContentCacher_ClearForSlug(ILogger<Routing> logger, string name);

    [LoggerMessage(LogLevel.Information, "submit new: title {title} from {uid}")]
    internal static partial void LogSubmitNew_ForTitleWithUidAndPublic(ILogger<Routing> logger,
        string title, Guid uid);

    [LoggerMessage(LogLevel.Debug, "delete result: {status}")]
    internal static partial void LogSubmitManage_DeleteResultByStatus(ILogger<Routing> logger, Option<Failure> status);
}

/// <summary>
/// Tag class for logger used for post routing.
/// </summary>
internal abstract class Routing;
