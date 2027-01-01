using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Program;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.User;
using static RoutingExtensions;
using static RepositorySupport;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl
{
    private void AddUserJsonRoutes(WebApplication app, EnvironmentFeature envGate, string apiPrefix)
    {
        var apiGroup = app.MapGroup(apiPrefix);
        apiGroup.MapPost(LOGIN_ENDPOINT, PostUserLoginActionAsync)
            .RequireRateLimiting(RateLimitBuckets.LoginSignup)
            .Produces<LoginResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden);
        envGate.Gate(EnvironmentFeature.Dev, () =>
        {
            apiGroup.MapPost(SIGNUP_ENDPOINT, PostUserSignupActionAsync)
                .RequireRateLimiting(RateLimitBuckets.LoginSignup)
                .Produces<LoginResponse>()
                .Produces(StatusCodes.Status400BadRequest);
        });
        apiGroup.MapDelete(USER_PREFIX + "/{name}", DeleteUserActionAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.UserSelfWrites)
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);
        apiGroup.MapGet(USER_PREFIX, GetUserDetailsJsonAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.OtherUserActions)
            .Produces<UserDetails>()
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status401Unauthorized);
        apiGroup.MapGet(USER_PREFIX + "/{name}" + ROLES_SUFFIX, GetUserRolesJsonAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewRoles)
            .Produces<IReadOnlyCollection<RoleAssignment>>()
            .AnnotateProducesFailure(badRequest: false)
            .Produces(StatusCodes.Status401Unauthorized);
        apiGroup.MapGet(USER_PREFIX + "/{name}" + ROLE_HISTORY_SUFFIX, GetUserRoleHistoryJsonAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.AdminRoleActions)
            .Produces<IReadOnlyCollection<Post.TagRevision>>()
            .AnnotateProducesFailure(badRequest: false)
            .Produces(StatusCodes.Status401Unauthorized);
        apiGroup.MapGet(USER_PREFIX + "/{name}" + USAGE_SUFFIX, GetUserUsageJsonAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.OtherUserActions)
            .Produces<UserUsage>()
            .AnnotateProducesFailure(badRequest: false)
            .Produces(StatusCodes.Status401Unauthorized);
        apiGroup.MapPut(USER_PREFIX + "/{name}/roles", ReplaceUserRolesActionAsync)
            .UseJwtBearerAuthentication()
            .RequireRateLimiting(RateLimitBuckets.AdminRoleActions)
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status400BadRequest)
            .AnnotateProducesFailure(badRequest: false)
            .Produces(StatusCodes.Status401Unauthorized);

        AddUserBulkRoutes(apiGroup);
    }

    private async Task<IResult> GetUserDetailsJsonAsync(ClaimsPrincipal auth, AppDbContext dbRepo,
        CancellationToken token)
    {
        var result = await DoGetUserDetailsAsync(auth, dbRepo, token, _logger);
        if (result.Result is not Ok<UserEntry> ok)
            return result.Result is ForbidHttpResult forbid
                ? forbid
                : throw new InvalidOperationException($"unexpected result type {result.Result.GetType()}");
        var usage = (await dbRepo.GetUsageForUsersAsync([ok.Value.Id], token))[ok.Value.Id];
        return TypedResults.Ok(ok.Value.ToDetails(usage));
    }

    private async Task<IResult> GetUserUsageJsonAsync(string name, ClaimsPrincipal auth, AppDbContext dbRepo,
        CancellationToken token)
    {
        var authUid = auth.RequireUid();
        var isAdmin = auth.HasAdminUsersPermission();
        var targetResult = await dbRepo.FindUserByEmailAsync(name, token);
        if (targetResult.IsLeft)
            return isAdmin ? Results.NotFound() : Results.Forbid();
        var targetUid = targetResult.Match(id => id, _ => Guid.Empty);
        if (targetUid != authUid && !isAdmin)
            return Results.Forbid();
        var usage = (await dbRepo.GetUsageForUsersAsync([targetUid], token))[targetUid];
        return TypedResults.Ok(usage);
    }

    private Task<Results<Ok<IReadOnlyCollection<RoleAssignment>>, NotFound>> GetUserRolesJsonAsync(
        string name, ClaimsPrincipal auth, AppDbContext dbRepo, CancellationToken token)
        => DoGetUserRolesAsync(auth, name, dbRepo, token, _logger);

    private Task<IResult> GetUserRoleHistoryJsonAsync(string name, ClaimsPrincipal auth, AppDbContext dbRepo,
        CancellationToken token)
        => DoGetUserRoleHistoryAsync(auth, name, dbRepo, token, _logger);

    private async Task<IResult> PostUserLoginActionAsync(Request req, TokenService tokSvc, AppDbContext dbRepo,
        CancellationToken token)
    {
        var (loginResult, uc) = await DoPostUserLoginActionAsync(dbRepo, req, token);
        if (loginResult is not RedirectHttpResult)
            return loginResult;
        await UserSnapshotCache.SetAsync(_cache, uc.Id, req.Email, uc.Roles, uc.PVer, token);
        var response = new LoginResponse(uc.Id, uc.Roles, tokSvc.GenerateToken(uc));
        return TypedResults.Ok(response);
    }

    private async Task<IResult> PostUserSignupActionAsync(Request req, TokenService tokSvc, AppDbContext dbRepo,
        CancellationToken token)
    {
        var (signupResult, uc) = await DoPostUserSignupActionAsync(dbRepo, req, token);
        if (signupResult is not RedirectHttpResult)
            return signupResult;
        await UserSnapshotCache.SetAsync(_cache, uc.Id, req.Email, uc.Roles, uc.PVer, token);
        var response = new LoginResponse(uc.Id, uc.Roles, tokSvc.GenerateToken(uc));
        return TypedResults.Ok(response);
    }

    private async Task<IResult> DeleteUserActionAsync(string name, ClaimsPrincipal auth,
        AppDbContext dbRepo, CancellationToken token)
    {
        var targetUid = (await dbRepo.FindUserByEmailAsync(name, token))
            .Match(id => id, _ => Guid.Empty);
        var result = await DoDeleteUserAsync(auth, name, dbRepo, token, _logger);
        if (result is NoContent && targetUid != Guid.Empty)
            await UserCacheInvalidation.InvalidateAllForUserAsync(_cache, targetUid, token);
        return result;
        // it is API-user responsibility to invalidate the token since it now refers to stale credentials
    }

    private async Task<IResult> ReplaceUserRolesActionAsync(string name,
        IReadOnlyCollection<RoleAssignment> roles, ClaimsPrincipal auth, AppDbContext dbRepo,
        CancellationToken token)
    {
        return await ReplaceUserRoles.FromAssignments(roles).MatchAsync(async command =>
        {
            var result = await DoReplaceUserRolesAsync(auth, name, command.Roles, dbRepo, token, _logger);
            if (result.IsNone)
                await UserCacheInvalidation.InvalidateAllForEmailAsync(_cache, dbRepo, name, token);
            return result.Match(FailureExtensions.AsResult, Results.NoContent);
        }, error => Task.FromResult<IResult>(TypedResults.BadRequest(error.Message)));
    }
}
