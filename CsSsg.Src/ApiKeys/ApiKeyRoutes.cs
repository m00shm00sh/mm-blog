using System.Security.Claims;

using Microsoft.AspNetCore.Http.HttpResults;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.User;

namespace CsSsg.Src.ApiKeys;

/// <summary>
/// JSON API for creating, listing, revoking, and re-scoping API keys. These routes are JWT-only so a compromised
/// key cannot mint or modify keys.
/// </summary>
internal static class ApiKeyRoutes
{
    private const string SELF = "/user/api-keys";
    private const string SELF_BY_ID = SELF + "/{id:guid}";
    private const string SELF_PERMITS = SELF_BY_ID + "/permits";
    private const string ADMIN_LIST = "/user/{name}/api-keys";
    private const string ADMIN_BY_ID = ADMIN_LIST + "/{id:guid}";
    private const string ADMIN_PERMITS = ADMIN_BY_ID + "/permits";

    internal static void AddApiKeyRoutes(WebApplication app, string apiPrefix)
    {
        var apiGroup = app.MapGroup(apiPrefix);

        apiGroup.MapGet(SELF, GetOwnKeysAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)
            .Produces<IReadOnlyList<ApiKeyView>>()
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPost(SELF, CreateOwnKeyAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)
            .Produces<CreatedApiKey>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status409Conflict);

        apiGroup.MapGet(SELF_BY_ID, GetOwnKeyAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)
            .Produces<ApiKeyView>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        apiGroup.MapDelete(SELF_BY_ID, RevokeOwnKeyAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        apiGroup.MapPut(SELF_PERMITS, ReplaceOwnPermitsAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        apiGroup.MapGet(ADMIN_LIST, GetUserKeysAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)
            .Produces<IReadOnlyList<ApiKeyView>>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        apiGroup.MapPost(ADMIN_LIST, CreateUserKeyAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)
            .Produces<CreatedApiKey>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);

        apiGroup.MapDelete(ADMIN_BY_ID, RevokeUserKeyAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        apiGroup.MapPut(ADMIN_PERMITS, ReplaceUserPermitsAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement)
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);
    }

    private static async Task<Ok<IReadOnlyList<ApiKeyView>>> GetOwnKeysAsync(ClaimsPrincipal auth,
        ApiKeyService service, CancellationToken token)
        => TypedResults.Ok(await service.ListAsync(auth.RequireUid(), token));

    private static async Task<IResult> CreateOwnKeyAsync(CreateApiKeyRequest request, ClaimsPrincipal auth,
        ApiKeyService service, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var result = await service.CreateAsync(uid, auth.HasAdminUsersPermission(), uid, request, token);
        return result.Match(
            created => (IResult)TypedResults.Created($"/api/v1/user/api-keys/{created.Key.Id}", created),
            _failureResult);
    }

    private static async Task<IResult> GetOwnKeyAsync(Guid id, ClaimsPrincipal auth, ApiKeyService service,
        CancellationToken token)
    {
        var result = await service.GetAsync(auth.RequireUid(), auth.HasAdminUsersPermission(), id, token);
        return result.Match(key => (IResult)TypedResults.Ok(key), _failureResult);
    }

    private static async Task<IResult> RevokeOwnKeyAsync(Guid id, ClaimsPrincipal auth, ApiKeyService service,
        CancellationToken token)
    {
        var result = await service.RevokeAsync(auth.RequireUid(), auth.HasAdminUsersPermission(), id, token);
        return result.Match(_ => (IResult)TypedResults.NoContent(), _failureResult);
    }

    private static async Task<IResult> ReplaceOwnPermitsAsync(Guid id, ReplaceApiKeyPermitsRequest request,
        ClaimsPrincipal auth, ApiKeyService service, CancellationToken token)
    {
        var result = await service.ReplacePermitsAsync(auth.RequireUid(), auth.HasAdminUsersPermission(), id,
            request.Permits, token);
        return result.Match(_ => (IResult)TypedResults.NoContent(), _failureResult);
    }

    private static async Task<IResult> GetUserKeysAsync(string name, ClaimsPrincipal auth, AppDbContext db,
        ApiKeyService service, CancellationToken token)
    {
        if (!auth.HasAdminUsersPermission())
            return TypedResults.Forbid();
        var ownerUid = await _resolveUserIdAsync(db, name, token);
        if (ownerUid is null)
            return TypedResults.NotFound();
        return TypedResults.Ok(await service.ListAsync(ownerUid.Value, token));
    }

    private static async Task<IResult> CreateUserKeyAsync(string name, CreateApiKeyRequest request,
        ClaimsPrincipal auth, AppDbContext db, ApiKeyService service, CancellationToken token)
    {
        if (!auth.HasAdminUsersPermission())
            return TypedResults.Forbid();
        var ownerUid = await _resolveUserIdAsync(db, name, token);
        if (ownerUid is null)
            return TypedResults.NotFound();

        var result = await service.CreateAsync(auth.RequireUid(), true, ownerUid.Value, request, token);
        return result.Match(
            created => (IResult)TypedResults.Created($"/api/v1/user/{name}/api-keys/{created.Key.Id}", created),
            _failureResult);
    }

    private static async Task<IResult> RevokeUserKeyAsync(string name, Guid id, ClaimsPrincipal auth,
        AppDbContext db, ApiKeyService service, CancellationToken token)
    {
        if (!auth.HasAdminUsersPermission())
            return TypedResults.Forbid();
        var ownerUid = await _resolveUserIdAsync(db, name, token);
        if (ownerUid is null)
            return TypedResults.NotFound();
        if (!await _keyBelongsToAsync(service, id, ownerUid.Value, token))
            return TypedResults.NotFound();

        var result = await service.RevokeAsync(auth.RequireUid(), true, id, token);
        return result.Match(_ => (IResult)TypedResults.NoContent(), _failureResult);
    }

    private static async Task<IResult> ReplaceUserPermitsAsync(string name, Guid id,
        ReplaceApiKeyPermitsRequest request, ClaimsPrincipal auth, AppDbContext db, ApiKeyService service,
        CancellationToken token)
    {
        if (!auth.HasAdminUsersPermission())
            return TypedResults.Forbid();
        var ownerUid = await _resolveUserIdAsync(db, name, token);
        if (ownerUid is null)
            return TypedResults.NotFound();
        if (!await _keyBelongsToAsync(service, id, ownerUid.Value, token))
            return TypedResults.NotFound();

        var result = await service.ReplacePermitsAsync(auth.RequireUid(), true, id, request.Permits, token);
        return result.Match(_ => (IResult)TypedResults.NoContent(), _failureResult);
    }

    private static Task<bool> _keyBelongsToAsync(ApiKeyService service, Guid keyId, Guid ownerUid,
        CancellationToken token)
        => service.BelongsToAsync(keyId, ownerUid, token);

    private static async Task<Guid?> _resolveUserIdAsync(AppDbContext db, string name, CancellationToken token)
    {
        // LanguageExt Either.Match rejects a null result from the Left branch with ResultIsNullException,
        // so check IsLeft explicitly before reading Case.
        var result = await db.FindUserByEmailAsync(name, token);
        return result.IsLeft ? null : (Guid)result.Case;
    }

    private static IResult _failureResult(ApiKeyFailure failure)
        => failure switch
        {
            ApiKeyFailure.Invalid => TypedResults.BadRequest(),
            ApiKeyFailure.NotFound => TypedResults.NotFound(),
            ApiKeyFailure.NotPermitted => TypedResults.Forbid(),
            ApiKeyFailure.Conflict => TypedResults.Conflict(),
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null)
        };
}
