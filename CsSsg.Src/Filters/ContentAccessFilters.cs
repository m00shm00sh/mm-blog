using System.Security.Claims;
using LanguageExt;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Post;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using PostRepositorySupport = CsSsg.Src.Post.RepositorySupport;

namespace CsSsg.Src.Filters;

/// <summary>
/// Saves the category and callback for a ContentAccessPermissionFilter to do its work.
/// </summary>
/// <param name="Category">filter's content category (eg media, post)</param>
/// <param name="GetPermissionsAsync">callback for access permissions check</param>
internal record ContentAccessPermissionFilterConfigurator(
    string Category,
    ContentAccessPermissionFilterConfigurator.GetPermissionsFromDatabaseAsync GetPermissionsAsync)
    : IEndpointFilter
{
    internal delegate ValueTask<(PostRepositorySupport.PostPermissions? Permissions, int? ViewerPVer)>
        GetPermissionsFromDatabaseAsync(AppDbContext db, string slug, Guid viewerUid, CancellationToken token);

    /// <summary>
    /// Injects the <see cref="ContentAccessPermissionFilterConfigurator"/> into the current context.
    /// </summary>
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        context.HttpContext.SetContentAccessPermissionFilterConfigurator(this);
        return await next(context);
    }
}

file static class ContentAccessPermissionsConfigExtensions
{
    private static readonly HttpContextItem<ContentAccessPermissionFilterConfigurator> ConfigItem =
        new("ContentAccessPermissionsConfig");

    extension(HttpContext ctx)
    {
        internal ContentAccessPermissionFilterConfigurator? TryGetContentAccessPermissionFilterConfigurator()
            => ConfigItem.TryGet(ctx);

        internal void SetContentAccessPermissionFilterConfigurator(ContentAccessPermissionFilterConfigurator config)
            => ConfigItem.Set(ctx, config);
    }
}

internal static class ContentAccessPermissionsLevelExtensions
{
    private const string CONTENT_ACCESS_LEVEL_KEY = "ContentAccessPermissionsLevel";
    private const string CONTENT_ACCESS_TAGS_KEY = "ContentAccessPermissionsTags";
    private const string CONTENT_ACCESS_CTOKEN_KEY = "ContentAccessPermissionsVersion";

    extension(HttpContext ctx)
    {
        internal AccessLevel? TryGetAccessLevel()
        {
            if (!ctx.Items.TryGetValue(CONTENT_ACCESS_LEVEL_KEY, out var obj))
                return null;
            if (obj is AccessLevel accessLevel)
                return accessLevel;
            return null;
        }

        internal void SetAccessLevel(AccessLevel accessLevel)
            => ctx.Items[CONTENT_ACCESS_LEVEL_KEY] = accessLevel;

        internal string[]? TryGetTags()
        {
            if (!ctx.Items.TryGetValue(CONTENT_ACCESS_TAGS_KEY, out var obj))
                return null;
            if (obj is string[] tags)
                return tags;
            return null;
        }

        internal void SetTags(string[] tags)
            => ctx.Items[CONTENT_ACCESS_TAGS_KEY] = tags;

        internal SharedContent.ConcurrencyToken? TryGetConcurrencyToken()
            => ctx.Items.TryGetValue(CONTENT_ACCESS_CTOKEN_KEY, out var tok)
                ? tok as SharedContent.ConcurrencyToken?
                : null;

        internal SharedContent.ConcurrencyToken RequireConcurrencyToken()
            => ctx.TryGetConcurrencyToken() ?? throw new InvalidOperationException("concurrency token not found");

        internal void SetConcurrencyToken(SharedContent.ConcurrencyToken token)
            => ctx.Items[CONTENT_ACCESS_CTOKEN_KEY] = token;

    }
}

/// <summary>
/// A per-request filter that injects content access permissions into the request's context, or short circuits with
/// HTTP 404 if none exist.
/// </summary>
/// <param name="logger">class logger</param>
/// <param name="cache">shared cache</param>
/// <param name="repo">per-request database context</param>
internal readonly record struct ContentAccessLookupResult(
    Option<(AccessLevel, string[], SharedContent.ConcurrencyToken)> Permissions,
    bool AuthVersionStale);

internal partial class ContentAccessPermissionFilter(
    ILogger<ContentAccessPermissionFilter> logger, IFusionCache cache, AppDbContext repo)
    : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var config = http.TryGetContentAccessPermissionFilterConfigurator()
            ?? throw ExceptionHelpers.MissingExpectedMiddlewareException("ContentAccessPermissionFilter");
        var user = http.User;
        if (user.TryGetUid() is null)
            user = AuthenticationExtensions.NullUser;
        if (http.GetRouteValue("name") is not string name)
            throw new InvalidOperationException("unexpected: could not find route param \"name\" having type string");
        var token = http.RequestAborted;
        var validateAuthVersion = http.GetEndpoint()?.Metadata
            .GetMetadata<ContentAccessValidatesAuthVersionMetadata>() is not null;

        var lookup = await GetPermissionsWithAuthVersionAsync(config, name, user, validateAuthVersion, token);
        if (lookup.AuthVersionStale)
            return Results.Unauthorized();
        var result = await lookup.Permissions.MatchAsync(
            permission => InvokeWithPermissionsAsync(context, next, permission),
            () => Results.NotFound()
        );
        if (!_isConflict(result))
            return result;

        // An optimistic fetch saw a concurrency token that no longer matches the database. The token came
        // from the access cache, so that entry is stale: drop it, otherwise every request for this name keeps
        // using the same stale token until the entry expires.
        await InvalidateAccessCacheForKeyAsync(logger, cache, config, "concurrent-change", name, token);

        // Only replay safe requests. Replaying a mutation would silently overwrite the change that caused
        // the conflict; the client has to decide how to merge.
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
            return result;

        LogConflictRetry(logger, config.Category, name);
        lookup = await GetPermissionsWithAuthVersionAsync(config, name, user, validateAuthVersion, token);
        if (lookup.AuthVersionStale)
            return Results.Unauthorized();
        return await lookup.Permissions.MatchAsync(
            permission => InvokeWithPermissionsAsync(context, next, permission),
            () => Results.NotFound()
        );
    }

    private static bool _isConflict(object? result)
        => result switch
        {
            IStatusCodeHttpResult { StatusCode: StatusCodes.Status409Conflict } => true,
            // TypedResults unions wrap the returned IResult in a Results<...> instance
            INestedHttpResult nested => _isConflict(nested.Result),
            _ => false
        };

    private static async Task<object?> InvokeWithPermissionsAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next, (AccessLevel, string[], SharedContent.ConcurrencyToken) permission)
    {
        var (level, writeTags, cToken) = permission;
        if (level == AccessLevel.None)
            return Results.Forbid();
        var http = context.HttpContext;
        http.SetAccessLevel(level);
        http.SetTags(writeTags);
        http.SetConcurrencyToken(cToken);
        return await next(context);
    }

    // returns an optional containing a tuple whose first field is access level and second field is the write tags
    // allowed (eg for cache invalidation)
    internal async ValueTask<Option<(AccessLevel, string[], SharedContent.ConcurrencyToken)>> GetPermissionsAsync(
        ContentAccessPermissionFilterConfigurator config, string slugName, ClaimsPrincipal user,
        CancellationToken token)
        => (await GetPermissionsWithAuthVersionAsync(config, slugName, user, false, token)).Permissions;

    internal async ValueTask<ContentAccessLookupResult> GetPermissionsWithAuthVersionAsync(
        ContentAccessPermissionFilterConfigurator config, string slugName, ClaimsPrincipal user,
        bool validateAuthVersion, CancellationToken token)
    {
        var uid = user.TryGetUid() ?? Guid.Empty;
        LogContentAccessPermissionsNameUid(logger, slugName, uid);
        int? joinedViewerPVer = null;
        var uidAndTags = await cache.GetOrSetAsync(
            _permsForName(config, slugName),
            async _ =>
            {
                var lookup = await config.GetPermissionsAsync(repo, slugName, uid, token);
                joinedViewerPVer = lookup.ViewerPVer;
                return lookup.Permissions;
            },
            tags: [_accessTag(config)], token: token);

        if (validateAuthVersion && uid != Guid.Empty)
        {
            var viewerPVer = joinedViewerPVer
                             ?? await UserSnapshotCache.GetPVerAsync(cache, repo, uid, token);
            if (!user.TryGetAuthVersion(out var authVersion) || viewerPVer != authVersion)
                return new ContentAccessLookupResult(
                    Option<(AccessLevel, string[], SharedContent.ConcurrencyToken)>.None, true);
        }

        if (uidAndTags is null)
            return new ContentAccessLookupResult(
                Option<(AccessLevel, string[], SharedContent.ConcurrencyToken)>.None, false);

        var userTags = user.GetRoles([
                RoleNamespace.View,
                RoleNamespace.Edit,
                RoleNamespace.EditComment])
            .Where(t => uidAndTags.Tags.Contains(t.Item2))
            .ToList();
        var readTags = userTags
            .Where(t => t.Item1 == RoleNamespace.View)
            .Select(t => t.Item2)
            .ToArray();
        var writeTags = userTags
            .Where(t => t.Item1 == RoleNamespace.Edit)
            .Select(t => t.Item2)
            .ToArray();
        // union of readTags and writeTags; it is simpler to iterate over the source list and just fetch the tags
        // since the filtering (which was the important bit) was already done
        var contentUserTags = userTags
            .Select(t => t.Item2)
            .ToArray();

        var canAccess = AccessLevel.None;
        if (user.HasAdminContentPermission())
            // admin-content is a sudo role: it grants the same access as the content's author
            canAccess = AccessLevel.FullControl;
        else if (uidAndTags.AuthorId == uid)
            canAccess = AccessLevel.FullControl;
        else if (writeTags.Length > 0)
            canAccess = AccessLevel.Write;
        else if (readTags.Length > 0)
            canAccess = AccessLevel.Read;

        LogContentAccessPermissionsCompletedNameUid(logger, slugName, uid, canAccess);

        return new ContentAccessLookupResult(
            (canAccess, contentUserTags, uidAndTags.ConcurrencyToken), false);
    }

    private static string _accessTag(ContentAccessPermissionFilterConfigurator config) =>
        $"access-{config.Category}";

    private static string _permsForName(ContentAccessPermissionFilterConfigurator config, string name)
        => $"{_accessTag(config)}/{name}";

    public static async Task InvalidateAccessCacheAsync(ILogger logger, IFusionCache cache,
        ContentAccessPermissionFilterConfigurator config, string logContext, CancellationToken token,
        ICollection<string>? extraKeys = null)
    {
        extraKeys ??= Array.Empty<string>();
        LogInvalidateAccessCaches(logger, config.Category, logContext, extraKeys);
        await cache.RemoveByTagAsync([_accessTag(config), ..extraKeys], token: token);
    }

    public static async Task InvalidateAccessCacheForKeyAsync(ILogger logger, IFusionCache cache,
        ContentAccessPermissionFilterConfigurator config, string context, string name, CancellationToken token)
    {
        LogInvalidateAccessCacheForName(logger, config.Category, context, name);
        await cache.RemoveAsync(_permsForName(config, name), token: token);
    }

    [LoggerMessage(LogLevel.Information, "content access permissions: lookup: name={name}, uid={uid}")]
    static partial void LogContentAccessPermissionsNameUid(ILogger<ContentAccessPermissionFilter> logger,
        string name, Guid? uid);
    [LoggerMessage(LogLevel.Information,
        "content access permissions: lookup: name={name}, uid={uid}, permissions={perms}")]
    static partial void LogContentAccessPermissionsCompletedNameUid(ILogger<ContentAccessPermissionFilter> logger,
        string name, Guid? uid, AccessLevel? perms);

    [LoggerMessage(LogLevel.Information, "{category}/{context}: invalidate access caches; ek={extraKeys}")]
    static partial void LogInvalidateAccessCaches(ILogger logger,
        string category, string context, IEnumerable<string> extraKeys);

    [LoggerMessage(LogLevel.Information, "{category}/{context}: invalidate access cache entry: name={name}")]
    static partial void LogInvalidateAccessCacheForName(ILogger logger,
        string category, string context, string name);

    [LoggerMessage(LogLevel.Information,
        "{category}: optimistic fetch conflict: invalidated access cache and retrying: name={name}")]
    static partial void LogConflictRetry(ILogger logger,
        string category, string name);
}
