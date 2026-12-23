using System.Globalization;
using System.Security.Claims;

using CsSsg.Src.Auth;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.Search;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using static CsSsg.Src.Post.RepositorySupport;

namespace CsSsg.Src.Post;

public sealed record BulkBlogFetchInput(bool IncludeRevisions = false);

public sealed record BulkBlogListInput(string? User = null, int Limit = 10, string? BeforeOrAt = null,
    string[]? Xtags = null);

public sealed record BulkBlogSearchInput(string? Query = null, int Limit = 0, string? From = null);

internal partial class RoutingImpl
{
    internal void AddBlogBulkRoutes(RouteGroupBuilder apiGroup)
    {
        apiGroup.MapPost("/bulk/blog/create", BulkBlogCreateAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/create", RateLimitBuckets.PostContentWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/blog/update", BulkBlogUpdateAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/update", RateLimitBuckets.PostContentWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/blog/upsert", BulkBlogUpsertAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/upsert", RateLimitBuckets.PostContentWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/blog/fetch", BulkBlogFetchAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/fetch", RateLimitBuckets.ViewPosts, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/blog/delete", BulkBlogDeleteAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/delete", RateLimitBuckets.PostMetadataWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/blog/list", BulkBlogListAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/list", RateLimitBuckets.ViewPosts, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        // Uses the shared view-posts item bucket until dedicated bulk-search buckets are added in #115.
        apiGroup.MapPost("/bulk/blog/search", BulkBlogSearchAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/search", RateLimitBuckets.ViewPosts, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/blog/rename", BulkBlogRenameAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/rename", RateLimitBuckets.PostMetadataWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/blog/tags", BulkBlogTagsAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/tags", RateLimitBuckets.PostMetadataWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/blog/chauthor", BulkBlogChangeAuthorAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/blog/chauthor", RateLimitBuckets.PostMetadataWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);
    }

    private ILogger<ContentAccessPermissionFilter> _contentAccessLogger()
        => _loggerFactory.CreateLogger<ContentAccessPermissionFilter>();

    private async Task<BulkResponse> BulkBlogCreateAsync(HttpContext http,
        BulkRequest<BulkItem<Contents>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            var create = await BulkContentAuthorization.VerifyCreateAsync(repo, auth, media: false, token);
            if (create.Match(_ => false, f => true))
                return BulkResults.FromFailure(index, item.Id, Failure.NotFound);
            var result = await DoSubmitBlogEntryCreationAsync(item.Input, uid, repo, token);
            return result.Match(
                slug => BulkResults.Success(index, item.Id, StatusCodes.Status201Created, new { slug }),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        });
    }

    private async Task<BulkResponse> BulkBlogUpdateAsync(HttpContext http,
        BulkRequest<BulkItem<Contents>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_contentAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, false, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var result = await DoSubmitBlogEntryEditForNameAsync(slug, uid, item.Input, permission.IsPublic,
                permission.CToken, repo, token);
            return result.Match(
                failure => BulkResults.FromFailure(index, item.Id, failure),
                () => BulkResults.Success(index, item.Id));
        });
    }

    private async Task<BulkResponse> BulkBlogUpsertAsync(HttpContext http,
        BulkRequest<BulkItem<Contents>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_contentAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, false, token);
            if (authorized.IsRight)
            {
                var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
                var update = await DoSubmitBlogEntryEditForNameAsync(slug, uid, item.Input, permission.IsPublic,
                    permission.CToken, repo, token);
                return update.Match(
                    failure => BulkResults.FromFailure(index, item.Id, failure),
                    () => BulkResults.Success(index, item.Id, StatusCodes.Status200OK,
                        new { slug, created = false }));
            }

            if (authorized.Match(_ => Failure.NotFound, f => f) != Failure.NotFound)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var create = await BulkContentAuthorization.VerifyCreateAsync(repo, auth, media: false, token);
            if (create.Match(_ => false, f => true))
                return BulkResults.FromFailure(index, item.Id, Failure.NotFound);
            var result = await DoSubmitBlogEntryCreationAsync(item.Input, uid, repo, token, slug);
            return result.Match(
                inserted => BulkResults.Success(index, item.Id, StatusCodes.Status201Created,
                    new { slug = inserted, created = true }),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        });
    }

    private async Task<BulkResponse> BulkBlogFetchAsync(HttpContext http,
        BulkRequest<BulkItem<BulkBlogFetchInput?>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_contentAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, false, false, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var revision = item.Target?.Revision ?? 0;
            var content = await FetchMarkdownAsync(slug, permission.CToken, repo, token, revision);
            if (content.IsLeft)
                return BulkResults.FromFailure(index, item.Id, content.Match(_ => Failure.NotFound, f => f));
            var includeRevisions = item.Input?.IncludeRevisions ?? false;
            if (!includeRevisions)
                return BulkResults.Success(index, item.Id, StatusCodes.Status200OK,
                    content.Match(c => c, _ => throw new InvalidOperationException()));
            var revisions = await DoGetRevisionsForContentAsync(slug, permission.CToken, repo, token);
            if (revisions.IsLeft)
                return BulkResults.FromFailure(index, item.Id, revisions.Match(_ => Failure.NotFound, f => f));
            return BulkResults.Success(index, item.Id, StatusCodes.Status200OK, new
            {
                content = content.Match(c => c, _ => throw new InvalidOperationException()),
                revisions = revisions.Match(r => r, _ => throw new InvalidOperationException())
            });
        });
    }

    private async Task<BulkResponse> BulkBlogDeleteAsync(HttpContext http,
        BulkRequest<BulkItem<System.Text.Json.JsonElement?>> request, ClaimsPrincipal auth,
        AppDbContext repo, CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_contentAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, true, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var result = await DoDeleteBlogEntryAsync(slug, permission.IsPublic, uid, permission.CToken, repo,
                token);
            return result.Match(
                failure => BulkResults.FromFailure(index, item.Id, failure),
                () => BulkResults.Success(index, item.Id));
        });
    }

    private async Task<BulkResponse> BulkBlogListAsync(HttpContext http,
        BulkRequest<BulkItem<BulkBlogListInput?>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            var input = item.Input ?? new BulkBlogListInput();
            var listingAuth = auth;
            if (!listingAuth.TryGetUidAndSave(out var uid))
            {
                listingAuth = AuthenticationExtensions.NullUser;
                uid = Guid.Empty;
            }
            var date = input.BeforeOrAt is null
                ? DateTime.UtcNow
                : DateTime.Parse(input.BeforeOrAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var xtags = input.Xtags?.ToList() ?? [];
            var flags = default(ListingFilter);
            if (uid == Guid.Empty)
                flags |= ListingFilter.Tags;
            if (input.User is not null)
            {
                flags |= ListingFilter.UserOnly;
                var find = await repo.FindUserByEmailAsync(input.User, token);
                var searchUid = find.Match(u => u, _ => Guid.Empty);
                if (searchUid == Guid.Empty)
                    return BulkResults.Success(index, item.Id, StatusCodes.Status200OK, Array.Empty<Entry>());
                if (searchUid != uid && !listingAuth.HasAdminContentPermission())
                    flags |= ListingFilter.Tags;
                listingAuth = listingAuth.WithDifferentUserId(searchUid);
            }
            var listing = await DoGetAllAvailableBlogEntriesAsync(listingAuth, flags, Math.Max(1, input.Limit),
                date, repo, token, xtags);
            return BulkResults.Success(index, item.Id, StatusCodes.Status200OK, listing);
        });
    }

    private static async Task<BulkResponse> BulkBlogSearchAsync(HttpContext http,
        BulkRequest<BulkItem<BulkBlogSearchInput?>> request, ClaimsPrincipal auth, PostSearchService search,
        CancellationToken token)
    {
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            var input = item.Input ?? new BulkBlogSearchInput();
            var result = await search.SearchAsync(auth, input.Query, input.Limit, input.From, token);
            return result.Match(
                response => BulkResults.Success(index, item.Id, StatusCodes.Status200OK, response),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        });
    }

    private async Task<BulkResponse> BulkBlogRenameAsync(HttpContext http,
        BulkRequest<BulkItem<IManageCommand.Rename>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_contentAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, true, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var result = await DoSubmitRenameForNameAsync(slug, uid, item.Input, permission.CToken, repo, token);
            return result.Match(
                newSlug => BulkResults.Success(index, item.Id, StatusCodes.Status200OK, new { slug = newSlug }),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        });
    }

    private async Task<BulkResponse> BulkBlogTagsAsync(HttpContext http,
        BulkRequest<BulkItem<IManageCommand.SetTags>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_contentAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, true, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var result = await DoSubmitChangeTagsForNameAsync(slug, uid, item.Input, permission.CToken, repo,
                token);
            return result.Match(
                failure => BulkResults.FromFailure(index, item.Id, failure),
                () => BulkResults.Success(index, item.Id));
        });
    }

    private async Task<BulkResponse> BulkBlogChangeAuthorAsync(HttpContext http,
        BulkRequest<BulkItem<IManageCommand.SetAuthor>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_contentAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, true, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var result = await DoSubmitSetAuthorForNameAsync(slug, uid, permission.IsPublic, item.Input,
                permission.CToken, repo, token);
            return result.Match(
                _ => BulkResults.Success(index, item.Id),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        });
    }
}
