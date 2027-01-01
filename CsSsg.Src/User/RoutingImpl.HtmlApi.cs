using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using LanguageExt;
using RazorSlices;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.HttpResults;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.Program;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Slices.User;
using CsSsg.Src.Slices.ViewModels.User;

namespace CsSsg.Src.User;
using static RoutingExtensions;
using static RepositorySupport;
using static RoutingConstants;
using Role = (RoleNamespace, string);

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl
{
    private const int ADMIN_USERS_DEFAULT_LIMIT = 50;
    private const int ADMIN_USERS_MAX_LIMIT = 200;

    private void AddUserHtmlRoutes(WebApplication app, EnvironmentFeature envGate)
    {
        app.MapGet(LOGIN_ENDPOINT, GetUserLoginPageAsync(envGate.Query(EnvironmentFeature.Dev)))
            .RequireRateLimiting(RateLimitBuckets.LoginSignup);

        app.MapPost(LOGIN_ACTION, PostUserLoginHtmlActionAsync)
            .RequireRateLimiting(RateLimitBuckets.LoginSignup);

        envGate.Gate(EnvironmentFeature.Dev, () =>
        {
            app.MapPost(SIGNUP_ACTION, PostUserSignupHtmlActionAsync)
                .RequireRateLimiting(RateLimitBuckets.LoginSignup);
        });

        app.MapGet(USER_PREFIX, GetUserHomePageAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.OtherUserActions);

        app.MapGet(ADMIN_USERS_ENDPOINT, GetAdminUsersPageAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewRoles);

        app.MapPost(SIGNOUT_ACTION, SignoutUserActionAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.UserSelfWrites);

        app.MapGet(UPDATE_ENDPOINT, GetUserModifyPageAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.OtherUserActions);

        app.MapGet(DETAILS_ROLES_ENDPOINT, GetUserRolesPageAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewRoles);

        app.MapGet(DETAILS_ROLE_HISTORY_ENDPOINT, GetUserRoleHistoryPageAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.AdminRoleActions);

        app.MapPost(UPDATE_ACTION, PostUserModifyActionAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.UserSelfWrites);

        app.MapPost(DELETE_ACTION, PostDeleteUserActionAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.UserSelfWrites);

        app.MapPost(ROLES_ACTION, PostReplaceUserRolesActionAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.AdminRoleActions);
    }

    private static Func<HttpContext, IAntiforgery, RazorSlice<LoginSignupForm>>
    GetUserLoginPageAsync(bool isDevelopment)
        // curry the isDevelopment state so we can deduce signup destination
        => (ctx, af) =>
        {
            var aft = af.GetAndStoreTokens(ctx);
            var signupDestination = isDevelopment ? SIGNUP_ACTION : null;
            return TypedResults.RazorSlice<LoginView, LoginSignupForm>(
                new LoginSignupForm(LOGIN_ACTION, signupDestination, aft));
        };
    
    private async Task<IResult> PostUserLoginHtmlActionAsync(HttpContext ctx, IAntiforgery af,
        AppDbContext dbRepo, [FromForm] string email, [FromForm] string password,
        CancellationToken token)
    {
        var (result, uc) = await DoPostUserLoginActionAsync(dbRepo, new Request(email, password), token);
        if (result is not RedirectHttpResult)
            return result;
        await UserSnapshotCache.SetAsync(_cache, uc.Id, email, uc.Roles, uc.PVer, token);
        await ctx.CreateSignedInUidCookie(uc);
        return result;
    }

    private async Task<IResult> PostUserSignupHtmlActionAsync(HttpContext ctx, IAntiforgery af,
        AppDbContext dbRepo, [FromForm] string email, [FromForm] string password,
        CancellationToken token)
    {
        var (result, uc) = await DoPostUserSignupActionAsync(dbRepo, new Request(email, password), token);
        if (result is not RedirectHttpResult)
            return result;
        await UserSnapshotCache.SetAsync(_cache, uc.Id, email, uc.Roles, uc.PVer, token);
        await ctx.CreateSignedInUidCookie(uc);
        return result;
    }

    private async Task<Results<RazorSlice<UserHome>, ForbidHttpResult>> GetUserHomePageAsync(
        ClaimsPrincipal auth, AppDbContext dbRepo, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var entryResult = await DoGetUserModifyPageAsync(uid, dbRepo, token, _logger);
        if (entryResult.Result is ForbidHttpResult _403)
            return _403;
        var entry = ((Ok<UserEntry>)entryResult.Result).Value;
        var usage = (await dbRepo.GetUsageForUsersAsync([uid], token))[uid];
        return TypedResults.RazorSlice<UserHomeView, UserHome>(
            new UserHome(
                CurrentEmail: entry.Email,
                Usage: usage,
                ToManagePage: UPDATE_ENDPOINT,
                ToSignoutPage: SIGNOUT_ACTION,
                ToApiKeysPage: API_KEYS_ENDPOINT,
                AdminUsersLink: auth.HasAdminUsersPermission() ? ADMIN_USERS_ENDPOINT : null));
    }

    private async Task<IResult> GetAdminUsersPageAsync(ClaimsPrincipal auth, AppDbContext dbRepo,
        CancellationToken token, [FromQuery] string[]? role = null, [FromQuery] string? limit = null,
        [FromQuery] string? after = null)
    {
        if (!auth.HasAdminUsersPermission())
            return TypedResults.Forbid();

        var parsedRoles = RoleTokens.ParseFilter(role);
        if (parsedRoles.IsLeft)
            return TypedResults.BadRequest(parsedRoles.Match(_ => string.Empty, error => error));
        var requiredRoles = parsedRoles.Match(r => r, _ => throw new InvalidOperationException());

        var pageLimit = ADMIN_USERS_DEFAULT_LIMIT;
        if (limit is not null
            && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out pageLimit)
                || pageLimit is < 1 or > ADMIN_USERS_MAX_LIMIT))
            return TypedResults.BadRequest($"invalid limit (must be between 1 and {ADMIN_USERS_MAX_LIMIT})");
        if (after is not null && after.Length > RepositoryConstants.USER_EMAIL_MAXLEN)
            return TypedResults.BadRequest("invalid after");

        var cursor = string.IsNullOrEmpty(after) ? null : after;
        var (users, hasMore) = await dbRepo.ListUsersAsync(requiredRoles, cursor, pageLimit, token);
        var usageByUser = await dbRepo.GetUsageForUsersAsync(users.Select(u => u.Id).ToArray(), token);

        var activeFilters = requiredRoles.Select(roleToken => new AdminRoleFilter(
            Token: RoleTokens.Format(roleToken),
            Namespace: RoleTokens.FormatNamespace(roleToken.Item1),
            RemoveLink: AdminUsersLink(requiredRoles.Where(other => other != roleToken)))).ToList();
        var userEntries = users.Select(entry =>
        {
            var targetQuery = "?user=" + Uri.EscapeDataString(entry.Email);
            return new AdminUserEntry(
                Email: entry.Email,
                CreatedAt: entry.CreatedAt,
                UpdatedAt: entry.UpdatedAt,
                Usage: usageByUser.GetValueOrDefault(entry.Id),
                Roles: entry.Roles.Select(r =>
                    RoleTokenView.FromRole(r, AdminUsersLink([r]))).ToList(),
                DetailsLink: UPDATE_ENDPOINT + targetQuery,
                RolesLink: DETAILS_ROLES_ENDPOINT + targetQuery,
                RoleHistoryLink: DETAILS_ROLE_HISTORY_ENDPOINT + targetQuery);
        }).ToList();
        var nextPageLink = hasMore && users.Count > 0
            ? AdminUsersLink(requiredRoles, pageLimit, users[^1].Email)
            : null;

        UserRoutingLogging.LogAdminUserList(_logger, auth.RequireUid(), requiredRoles.Count,
            users.Count, hasMore);
        return TypedResults.RazorSlice<AdminUsersView, AdminUsersPage>(new AdminUsersPage(
            Users: userEntries,
            ActiveRoleFilters: activeFilters,
            RoleFilterValue: string.Join(' ', requiredRoles.Select(RoleTokens.Format)),
            AdminUsersEndpoint: ADMIN_USERS_ENDPOINT,
            NextPageLink: nextPageLink,
            ClearFiltersLink: ADMIN_USERS_ENDPOINT,
            HomeLink: USER_PREFIX));
    }

    private static string AdminUsersLink(IEnumerable<Role> roles, int? limit = null, string? after = null)
    {
        var query = new List<string>();
        foreach (var role in roles)
            query.Add("role=" + Uri.EscapeDataString(RoleTokens.Format(role)));
        if (limit is not null)
            query.Add("limit=" + limit.Value.ToString(CultureInfo.InvariantCulture));
        if (after is not null)
            query.Add("after=" + Uri.EscapeDataString(after));
        return query.Count == 0
            ? ADMIN_USERS_ENDPOINT
            : $"{ADMIN_USERS_ENDPOINT}?{string.Join('&', query)}";
    }
    
    private async Task<Results<RazorSlice<UpdateDetails>, ForbidHttpResult>>
    GetUserModifyPageAsync(HttpContext ctx, IAntiforgery af, ClaimsPrincipal auth, AppDbContext dbRepo,
        CancellationToken token, [FromQuery] string? user = null)
    {
        var uid = auth.RequireUid();
        var targetUid = uid;
        if (user is not null)
        {
            var targetResult = await dbRepo.FindUserByEmailAsync(user, token);
            if (targetResult.IsLeft)
                return TypedResults.Forbid();
            targetUid = targetResult.Match(u => u, _ => Guid.Empty);
            if (targetUid != uid && !auth.HasAdminUsersPermission())
                return TypedResults.Forbid();
        }

        var aft = af.GetAndStoreTokens(ctx);
        var entryResult = await DoGetUserModifyPageAsync(targetUid, dbRepo, token, _logger);
        if (entryResult.Result is ForbidHttpResult _403)
            return _403;
        var entry = ((Ok<UserEntry>)entryResult.Result).Value;
        var usage = (await dbRepo.GetUsageForUsersAsync([targetUid], token))[targetUid];
        var editableRoles = entry.Roles
            .Where(role => !IsAdminRole(role))
            .Select(RoleTokens.Format)
            .ToList();
        var targetQuery = targetUid == uid ? string.Empty : "?user=" + Uri.EscapeDataString(entry.Email);
        return TypedResults.RazorSlice<UpdateDetailsView, UpdateDetails>(
            new UpdateDetails(aft,
                CurrentEmail: entry.Email,
                Usage: usage,
                CanEditDetails: targetUid == uid,
                Destination: UPDATE_ACTION,
                DeleteActionLink: DELETE_ACTION,
                CanChangeRoles: auth.HasAdminUsersPermission(),
                RoleDestination: ROLES_ACTION,
                Roles: entry.Roles.Select(r => RoleTokenView.FromRole(r)).ToList(),
                EditableRoles: string.Join(' ', editableRoles),
                RolesLink: DETAILS_ROLES_ENDPOINT + targetQuery,
                RoleHistoryLink: DETAILS_ROLE_HISTORY_ENDPOINT + targetQuery,
                ApiKeysLink: API_KEYS_ENDPOINT + targetQuery));
    }

    private async Task<IResult> GetUserRolesPageAsync(ClaimsPrincipal auth, AppDbContext dbRepo,
        CancellationToken token, [FromQuery] string? user = null)
    {
        var rolesResult = await DoGetUserRolesAsync(auth, user, dbRepo, token, _logger);
        if (rolesResult.Result is not Ok<IReadOnlyCollection<RoleAssignment>> roles)
            return rolesResult.Result;

        var targetEmail = user;
        if (targetEmail is null)
        {
            var detailsResult = await DoGetUserDetailsAsync(auth, dbRepo, token, _logger);
            if (detailsResult.Result is not Ok<UserEntry> details)
                return detailsResult.Result;
            targetEmail = details.Value.Email;
        }

        var targetQuery = user is null ? string.Empty : "?user=" + Uri.EscapeDataString(targetEmail);
        var canReadPrivatePages = user is null || auth.HasAdminUsersPermission();
        return TypedResults.RazorSlice<UserRolesView, UserRolesPage>(new UserRolesPage(
            TargetEmail: targetEmail,
            Roles: (roles.Value ?? []).Select(role => RoleTokenView.FromAssignment(role)).ToList(),
            RoleHistoryLink: canReadPrivatePages ? DETAILS_ROLE_HISTORY_ENDPOINT + targetQuery : null,
            DetailsLink: canReadPrivatePages ? UPDATE_ENDPOINT + targetQuery : null));
    }

    private async Task<IResult> GetUserRoleHistoryPageAsync(ClaimsPrincipal auth, AppDbContext dbRepo,
        CancellationToken token, [FromQuery] string? user = null)
    {
        var historyResult = await DoGetUserRoleHistoryAsync(auth, user, dbRepo, token, _logger);
        if (historyResult is not Ok<IReadOnlyCollection<Post.TagRevision>> history)
            return historyResult;

        var targetEmail = user;
        if (targetEmail is null)
        {
            var detailsResult = await DoGetUserDetailsAsync(auth, dbRepo, token, _logger);
            if (detailsResult.Result is not Ok<UserEntry> details)
                return detailsResult.Result;
            targetEmail = details.Value.Email;
        }

        var targetQuery = user is null ? string.Empty : "?user=" + Uri.EscapeDataString(targetEmail);
        var canReadDetails = user is null || auth.HasAdminUsersPermission();
        return TypedResults.RazorSlice<UserRoleHistoryView, UserRoleHistoryPage>(new UserRoleHistoryPage(
            TargetEmail: targetEmail,
            Revisions: history.Value ?? [],
            RolesLink: DETAILS_ROLES_ENDPOINT + targetQuery,
            DetailsLink: canReadDetails ? UPDATE_ENDPOINT + targetQuery : null));
    }

    private Task<Results<RedirectHttpResult, BadRequest, ForbidHttpResult>>
    PostUserModifyActionAsync(IAntiforgery af, ClaimsPrincipal auth, AppDbContext dbRepo, [FromForm] string email,
            [FromForm] string password, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var details = new Request(email, password);
        return DoPostUserModifyActionAsync(uid, details, dbRepo, token);
    }

    private async Task<Results<RedirectHttpResult, BadRequest<string>, ForbidHttpResult>>
    PostDeleteUserActionAsync(IAntiforgery af, HttpContext ctx, ClaimsPrincipal auth, IFormCollection form,
        AppDbContext dbRepo, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var toDelete = FormHelpers.ExtractEmailFromDeleteForm(form);
        if (toDelete is null)
            return TypedResults.BadRequest("missing confirmation or old_email");
        var currentEntry = await dbRepo.FindEntryForUserAsync(uid, token);
        var deletingSelf = currentEntry.Match(
            entry => string.Equals(entry.Email, toDelete, StringComparison.OrdinalIgnoreCase),
            () => false);
        var targetUid = (await dbRepo.FindUserByEmailAsync(toDelete, token))
            .Match(id => id, _ => Guid.Empty);
        var result = await DoDeleteUserAsync(auth, toDelete, dbRepo, token, _logger);
        if (result is NoContent && targetUid != Guid.Empty)
            await UserCacheInvalidation.InvalidateAllForUserAsync(_cache, targetUid, token);
        if (deletingSelf)
            await ctx.SignOutAsync(CookiesConfigurer.Scheme);
        return result switch
        {
            NoContent => TypedResults.Redirect(deletingSelf ? "/" : USER_PREFIX),
            ForbidHttpResult f => f,
            NotFound => TypedResults.BadRequest("not found"),
            _ => throw new InvalidOperationException($"unhandled result type {result.GetType()}")
        };
    }

    private async Task<IResult> PostReplaceUserRolesActionAsync(IAntiforgery af, ClaimsPrincipal auth,
        IFormCollection form, AppDbContext dbRepo, CancellationToken token)
    {
        var targetEmail = (string?)form["old_email"] ?? (string?)form["target_email"];
        if (string.IsNullOrWhiteSpace(targetEmail))
            return TypedResults.BadRequest("missing target_email");
        return await ReplaceUserRoles.FromForm(form).MatchAsync(async command =>
        {
            var result = await DoReplaceUserRolesAsync(auth, targetEmail, command.Roles, dbRepo, token, _logger);
            if (result.IsNone)
                await UserCacheInvalidation.InvalidateAllForEmailAsync(_cache, dbRepo, targetEmail, token);
            return result.Match(FailureExtensions.AsResult,
                () => Results.Redirect($"{UPDATE_ENDPOINT}?user={Uri.EscapeDataString(targetEmail)}"));
        }, error => Task.FromResult<IResult>(TypedResults.BadRequest(error.Message)));
    }
    
    private async Task<Results<RedirectHttpResult, BadRequest<string>, ForbidHttpResult>>
    SignoutUserActionAsync(IAntiforgery af, HttpContext ctx, ClaimsPrincipal auth, CancellationToken token)
    {
        using var operation = AuthOperation.Start(_metrics, "signout");
        var uid = auth.RequireUid();
        UserRoutingLogging.LogSignout(_logger, uid);
        await ctx.SignOutAsync(CookiesConfigurer.Scheme);
        operation.SetResult("success");
        return TypedResults.Redirect("/");
    }
}

file static class FormHelpers
{
    internal static string? ExtractEmailFromDeleteForm(IFormCollection form)
    {
        var confirmDelete = ((string?)form["cb_delete"])?.ToLowerInvariant() == "on";
        var email = (string?)form["old_email"];
        return confirmDelete ? email : null;
    }
}
