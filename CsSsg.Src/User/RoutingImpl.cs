using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using CsSsg.Src.Auth;
using LanguageExt;
using Microsoft.AspNetCore.Http.HttpResults;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.Program;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
namespace CsSsg.Src.User;
using static RepositorySupport;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl(IPasswordHasher passwordSvc, IFusionCache cache,
    ILoggerFactory loggerFactory, ILoginAttemptLimiter loginAttemptLimiter, AppMetrics metrics)
{
    private static readonly UserClaims EmptyClaims = new(Guid.Empty, []);

    private readonly IFusionCache _cache = cache;
    private readonly ILogger _logger = loggerFactory.CreateLogger("CsSsg.Src.User.Routing");
    private readonly ILoginAttemptLimiter _loginAttemptLimiter = loginAttemptLimiter;
    private readonly AppMetrics _metrics = metrics;

    internal void AddUserRoutes(WebApplication app, Features flags, EnvironmentFeature envGate, string apiPrefix)
    {
        flags.Gate(Features.HtmlApi, () => AddUserHtmlRoutes(app, envGate));
        flags.Gate(Features.JsonApi, () => AddUserJsonRoutes(app, envGate, apiPrefix));
    }

    /// <summary>
    ///     Logs in and returns the authentication result together with the user's claims.
    /// </summary>
    public async Task<(IResult, UserClaims)> DoPostUserLoginActionAsync(AppDbContext dbRepo, Request req,
        CancellationToken token)
    {
        using var auth = AuthOperation.Start(_metrics, "login");
        UserRoutingLogging.LogLoginAttempt(_logger, req.Email);
        if (!req.IsValid())
        {
            UserRoutingLogging.LogLoginInvalidRequest(_logger, req.Email);
            auth.SetResult("invalid");
            return (TypedResults.BadRequest(), EmptyClaims);
        }

        if (await _loginAttemptLimiter.GetLockoutRemainingAsync(req.Email, token) is { } lockoutRemaining)
        {
            UserRoutingLogging.LogLoginLockedOut(_logger, req.Email,
                (long)Math.Ceiling(lockoutRemaining.TotalSeconds));
            auth.SetResult("locked_out");
            return (new LoginLockoutResult(lockoutRemaining), EmptyClaims);
        }

        var loginResult = await dbRepo.LoginUserAsync(req, passwordSvc, token);
        if (loginResult.IsRight)
        {
            var uc = loginResult.Match(user => user,
                _ => throw new InvalidOperationException("unexpected left state"));
            await _loginAttemptLimiter.ClearAsync(req.Email, token);
            UserRoutingLogging.LogLoginSuccess(_logger, req.Email, uc.Id);
            auth.SetResult("success");
            return (TypedResults.Redirect(Post.RoutingConstants.BLOG_PREFIX), uc);
        }

        var failure = loginResult.Match(_ => throw new InvalidOperationException("unexpected right state"),
            reason => reason);
        await _loginAttemptLimiter.RecordFailureAsync(req.Email, token);
        UserRoutingLogging.LogLoginFailure(_logger, req.Email, failure);
        auth.SetResult("failure");
        return (TypedResults.Forbid(), EmptyClaims);
    }

    /// <summary>
    ///     Signs up and returns the authentication result together with the user's claims.
    /// </summary>
    public async Task<(IResult, UserClaims)> DoPostUserSignupActionAsync(AppDbContext dbRepo, Request req,
        CancellationToken token)
    {
        using var auth = AuthOperation.Start(_metrics, "signup");
        UserRoutingLogging.LogSignupAttempt(_logger, req.Email);
        if (!req.IsValid())
        {
            UserRoutingLogging.LogSignupInvalidRequest(_logger, req.Email);
            auth.SetResult("invalid");
            return (TypedResults.BadRequest(), EmptyClaims);
        }

        var result = (await dbRepo.CreateUserAsync(req, passwordSvc, token)).Match<(IResult, UserClaims)>(
            uc =>
            {
                UserRoutingLogging.LogSignupSuccess(_logger, req.Email, uc.Id);
                auth.SetResult("success");
                return (TypedResults.Redirect(Post.RoutingConstants.BLOG_PREFIX), uc);
            },
            failCode =>
            {
                UserRoutingLogging.LogSignupFailure(_logger, req.Email, failCode);
                auth.SetResult("failure");
                return (TypedResults.BadRequest(failCode), EmptyClaims);
            });
        return result;
    }

    /// <summary>
    /// Commits a modification of user details.
    /// </summary>
    public async Task<Results<RedirectHttpResult, BadRequest, ForbidHttpResult>>
    DoPostUserModifyActionAsync(Guid uid, Request details, AppDbContext dbRepo, CancellationToken token)
    {
        UserRoutingLogging.LogUserDetailsUpdate(_logger, uid);
        var updateResult = await dbRepo.UpdateUserAsync(uid, details, passwordSvc, token);
        // unwrap from monad to nullable so that we get the desired type inference
        var failure = updateResult.ToNullable();
        if (failure is null)
            UserRoutingLogging.LogUserDetailsUpdateSuccess(_logger, uid);
        else
            UserRoutingLogging.LogUserDetailsUpdateFailure(_logger, uid, failure.Value);

        return failure switch
        {
            null =>
                TypedResults.Redirect(Post.RoutingConstants.BLOG_PREFIX),
            Failure.NotPermitted =>
                TypedResults.Forbid(),
            Failure.NotFound or Failure.Conflict or Failure.TooLong or Failure.BadRequest =>
                TypedResults.BadRequest(),
            _ => throw new ArgumentOutOfRangeException(null, "unexpected failure code")
        };
    }
}

internal sealed class LoginLockoutResult(TimeSpan retryAfter) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        httpContext.Response.Headers.RetryAfter =
            ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        httpContext.Response.ContentType = "text/plain; charset=utf-8";
        return httpContext.Response.WriteAsync("Too many login attempts. Please try again later.");
    }
}

internal static partial class UserRoutingLogging
{
    [LoggerMessage(LogLevel.Information, "login: attempt email={email}")]
    internal static partial void LogLoginAttempt(ILogger logger, string email);

    [LoggerMessage(LogLevel.Information, "login: success email={email} uid={uid}")]
    internal static partial void LogLoginSuccess(ILogger logger, string email, Guid uid);

    [LoggerMessage(LogLevel.Information, "login: failure email={email} reason={failure}")]
    internal static partial void LogLoginFailure(ILogger logger, string email, Failure failure);

    [LoggerMessage(LogLevel.Information, "login: invalid request email={email}")]
    internal static partial void LogLoginInvalidRequest(ILogger logger, string email);

    [LoggerMessage(LogLevel.Warning,
        "login: lockout active email={email} retry_after_seconds={retryAfterSeconds}")]
    internal static partial void LogLoginLockedOut(ILogger logger, string email, long retryAfterSeconds);

    [LoggerMessage(LogLevel.Information, "signup: attempt email={email}")]
    internal static partial void LogSignupAttempt(ILogger logger, string email);

    [LoggerMessage(LogLevel.Information, "signup: success email={email} uid={uid}")]
    internal static partial void LogSignupSuccess(ILogger logger, string email, Guid uid);

    [LoggerMessage(LogLevel.Information, "signup: failure email={email} reason={failure}")]
    internal static partial void LogSignupFailure(ILogger logger, string email, Failure failure);

    [LoggerMessage(LogLevel.Information, "signup: invalid request email={email}")]
    internal static partial void LogSignupInvalidRequest(ILogger logger, string email);

    [LoggerMessage(LogLevel.Information, "user: signout: uid={uid}")]
    internal static partial void LogSignout(ILogger logger, Guid uid);

    [LoggerMessage(LogLevel.Information, "user details: read: uid={uid}")]
    internal static partial void LogUserDetailsRead(ILogger logger, Guid uid);

    [LoggerMessage(LogLevel.Debug, "user details: read success: uid={uid}")]
    internal static partial void LogUserDetailsReadSuccess(ILogger logger, Guid uid);

    [LoggerMessage(LogLevel.Debug, "user details: read failure: uid={uid}")]
    internal static partial void LogUserDetailsReadFailure(ILogger logger, Guid uid);

    [LoggerMessage(LogLevel.Information, "user details: update: uid={uid}")]
    internal static partial void LogUserDetailsUpdate(ILogger logger, Guid uid);

    [LoggerMessage(LogLevel.Information, "user details: update success: uid={uid}")]
    internal static partial void LogUserDetailsUpdateSuccess(ILogger logger, Guid uid);

    [LoggerMessage(LogLevel.Information, "user details: update failure: uid={uid} reason={failure}")]
    internal static partial void LogUserDetailsUpdateFailure(ILogger logger, Guid uid, Failure failure);

    [LoggerMessage(LogLevel.Information,
        "user admin list: actor={uid} role_filters={roleFilters} returned={returned} has_more={hasMore}")]
    internal static partial void LogAdminUserList(ILogger logger, Guid uid, int roleFilters, int returned,
        bool hasMore);

    [LoggerMessage(LogLevel.Information, "user: delete: actor={uid} target={email}")]
    internal static partial void LogUserDelete(ILogger logger, Guid uid, string email);

    [LoggerMessage(LogLevel.Debug, "user: delete result: {result}")]
    internal static partial void LogUserDeleteResult(ILogger logger, IResult result);

    [LoggerMessage(LogLevel.Information, "user roles: read: actor={uid} target={email}")]
    internal static partial void LogUserRolesRead(ILogger logger, Guid uid, string? email);

    [LoggerMessage(LogLevel.Debug, "user roles: read result: {result}")]
    internal static partial void LogUserRolesReadResult(ILogger logger, IResult result);

    [LoggerMessage(LogLevel.Information, "user roles: replace: actor={uid} target={email}")]
    internal static partial void LogUserRolesReplace(ILogger logger, Guid uid, string email);

    [LoggerMessage(LogLevel.Debug, "user roles: replace result: {status}")]
    internal static partial void LogUserRolesReplaceResult(ILogger logger, Option<Failure> status);

    [LoggerMessage(LogLevel.Information, "user role history: read: actor={uid} target={email}")]
    internal static partial void LogUserRoleHistoryRead(ILogger logger, Guid uid, string? email);

    [LoggerMessage(LogLevel.Debug, "user role history: read result: {result}")]
    internal static partial void LogUserRoleHistoryReadResult(ILogger logger, IResult result);
}
