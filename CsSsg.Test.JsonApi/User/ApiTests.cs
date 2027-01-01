using System.Net;
using Microsoft.EntityFrameworkCore;
using CsSsg.Src.Db;
using CsSsg.Src.User;
using KotlinScopeFunctions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

using Request = CsSsg.Src.User.Request;
using Role = (CsSsg.Src.Db.RoleNamespace, string);

using CsSsg.Test.Fixtures;
using CsSsg.Test.User;
using static CsSsg.Test.User.AdminRoleTestSupport;

using CsSsg.Test.JsonApi.Fixture;
using CsSsg.Test.JsonApi.Http;
using static CsSsg.Test.JsonApi.Http.RequestUtils;

namespace CsSsg.Test.JsonApi.User;

public partial class ApiTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>, IClassFixture<GarageFixture>
{
#region scaffolding
    private readonly ILogger<ApiTests> _logger;
    private readonly HttpClient _client;
    private readonly PostgresFixture _dbFixture;

    // this must be static for adequate sharing as xunit seems to be producing multiple instances
    private static int _userCounter;

    public ApiTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture, GarageFixture garageFixture,
        ITestOutputHelper outputHelper)
    {
        _dbFixture = fixture;
        var factory = new WebAppFactory(outputHelper, fixture, hashingFixture, garageFixture);
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions()
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });
        // the logger for the test function itself, not to be confused with the logger configured for asp.net up above
        _logger = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper)).CreateLogger<ApiTests>();
    }

    private static int _nextUserId =>  Interlocked.Increment(ref _userCounter);

    private Request _nextDetails()
    {
        var next = _nextUserId;
        var nextUserId = $"{next:00}";
        _logger.LogInformation("Create user {nextUserId}", nextUserId);
        var user = new Request(Email: $"{nextUserId}@test!json!user", Password: $"test{nextUserId}");
        return user;
    }

    private async Task<LoginResponse> _signupAsync(Request user)
    {
        var response = await _client.ApiPostJsonAsync("/auth/signup", user,
            token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsJsonAsync<LoginResponse>(TestContext.Current.CancellationToken);
    }

    private async Task<LoginResponse> _loginAsync(Request user)
    {
        var response = await _client.ApiPostJsonAsync("/auth/login", user,
            token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsJsonAsync<LoginResponse>(TestContext.Current.CancellationToken);
    }

    private async Task GrantRoleAsync(string email, Role role)
    {
        await using var db = _dbFixture.CreateContext();
        await AdminRoleTestSupport.GrantRoleAsync(db, email, role, TestContext.Current.CancellationToken);
    }
#endregion
#region Signup, login, signout
    [Fact]
    public async Task TestUserSignup()
    {
        var user = _nextDetails();
        var response = await _client.ApiPostJsonAsync("/auth/signup", user, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.ReadAsJsonAsync<LoginResponse>(TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(body.Token));
    }

    [Fact]
    public async Task TestUserSignup_PropagatesFailure()
    {
        var user = _nextDetails();
        user = user with { Email = "/" };
        var response = await _client.ApiPostJsonAsync("/auth/signup", user, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TestUserSignup_ThenLogin()
    {
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var response = await _client.ApiPostJsonAsync("/auth/signup", user, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        response = await _client.ApiPostJsonAsync("/auth/login", user, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.ReadAsJsonAsync<LoginResponse>(TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(body.Token));
    }

    [Fact]
    public async Task TestUserLogin_PropagatesFailure()
    {
        var user = _nextDetails();
        user = user with { Email = "/" };
        var response = await _client.ApiPostJsonAsync("/auth/login", user, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

#endregion
#region Delete user tests
    [Fact]
    public async Task TestSignup_ThenDelete_RequiresToken()
    {
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var response = await _client.ApiPostJsonAsync("/auth/signup", user, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.ReadAsJsonAsync<LoginResponse>(TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(body.Token));
        _logger.LogInformation("Attempt to delete user");
        response = await _client.ApiDeleteAsync($"/user/{user.Email}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestSignup_ThenDelete()
    {
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var response = await _client.ApiPostJsonAsync("/auth/signup", user, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.ReadAsJsonAsync<LoginResponse>(TestContext.Current.CancellationToken);
        var authToken = body.Token;
        Assert.False(string.IsNullOrWhiteSpace(authToken));
        _logger.LogInformation("Delete user");
        response = await _client.ApiDeleteWithBearerAsync($"/user/{user.Email}", authToken,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("The deleted user's old token is no longer accepted");
        response = await _client.ApiGetWithOptionsAsync("/media", new GetOptions { Bearer = authToken },
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
#endregion
#region Admin users
    [Fact]
    public async Task TestAdminUsers_ReplacesTargetRoles()
    {
        var admin = _nextDetails();
        var target = _nextDetails();
        _ = await _signupAsync(admin);
        _ = await _signupAsync(target);
        await GrantRoleAsync(admin.Email, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var adminLogin = await _loginAsync(admin);

        var replacements = new[]
        {
            new RoleAssignment("view", "public"),
            new RoleAssignment("edit", "editors")
        };
        var response = await _client.ApiPutJsonWithBearerAsync($"/user/{target.Email}/roles",
            adminLogin.Token, replacements, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        await using var db = _dbFixture.CreateContext();
        var roles = await AdminRoleTestSupport.GetRolesAsync(db, target.Email,
            TestContext.Current.CancellationToken);
        Assert.Contains((RoleNamespace.View, "public"), roles);
        Assert.Contains((RoleNamespace.Edit, "editors"), roles);
        Assert.DoesNotContain((RoleNamespace.Search, "public"), roles);
    }

    [Fact]
    public async Task TestRoleChange_InvalidatesTargetToken()
    {
        var admin = _nextDetails();
        var target = _nextDetails();
        _ = await _signupAsync(admin);
        var targetLogin = await _signupAsync(target);
        await GrantRoleAsync(admin.Email, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var adminLogin = await _loginAsync(admin);

        var response = await _client.ApiPutJsonWithBearerAsync($"/user/{target.Email}/roles",
            adminLogin.Token, new[] { new RoleAssignment("view", "public") },
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Try the target's old token after the role change");
        response = await _client.ApiGetWithOptionsAsync("/media",
            new GetOptions { Bearer = targetLogin.Token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        _logger.LogInformation("The target can log in again and use the refreshed token");
        targetLogin = await _loginAsync(target);
        response = await _client.ApiGetWithOptionsAsync("/media",
            new GetOptions { Bearer = targetLogin.Token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task TestUserRoles_RejectsNonAdmin()
    {
        var user = _nextDetails();
        var target = _nextDetails();
        var login = await _signupAsync(user);
        _ = await _signupAsync(target);

        var response = await _client.ApiPutJsonWithBearerAsync($"/user/{target.Email}/roles",
            login.Token, new[] { new RoleAssignment("view", "public") },
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
#endregion
#region User details
    [Fact]
    public async Task TestUserDetails_ReturnsCurrentUser()
    {
        var user = _nextDetails();
        var login = await _signupAsync(user);

        var response = await _client.ApiGetWithOptionsAsync("/user",
            new GetOptions { Bearer = login.Token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.ReadAsJsonAsync<UserDetails>(TestContext.Current.CancellationToken);
        Assert.Equal(user.Email, body.Email);
        Assert.Contains(new RoleAssignment("view", "public"), body.Roles);
        Assert.InRange(Math.Abs((body.CreatedAt.DateTime - DateTime.UtcNow).TotalHours), 0, 1);
        Assert.True(body.UpdatedAt >= body.CreatedAt);
        Assert.Equal(default, body.Usage);
    }

    [Fact]
    public async Task TestUserUsage_ReturnsOwnUsageAndAllowsAdminQueries()
    {
        var user = _nextDetails();
        var other = _nextDetails();
        var userLogin = await _signupAsync(user);
        _ = await _signupAsync(other);
        await using (var db = _dbFixture.CreateContext())
        {
            await UsageSeed.SeedUsageAsync(db, user.Email, ["abc", "e\u0301"], [7],
                TestContext.Current.CancellationToken);
            await UsageSeed.SeedUsageAsync(db, other.Email, ["xy"], [11, 13],
                TestContext.Current.CancellationToken);
        }

        var response = await _client.ApiGetWithOptionsAsync("/user",
            new GetOptions { Bearer = userLogin.Token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var details = await response.ReadAsJsonAsync<UserDetails>(TestContext.Current.CancellationToken);
        var expectedOwn = new UserUsage(1, 5, 6, 1, 7);
        Assert.Equal(expectedOwn, details.Usage);

        response = await _client.ApiGetWithOptionsAsync($"/user/{user.Email}/usage",
            new GetOptions { Bearer = userLogin.Token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        Assert.Equal(expectedOwn,
            await response.ReadAsJsonAsync<UserUsage>(TestContext.Current.CancellationToken));

        response = await _client.ApiGetWithOptionsAsync($"/user/{other.Email}/usage",
            new GetOptions { Bearer = userLogin.Token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        response = await _client.ApiGetWithOptionsAsync($"/user/missing-{Guid.NewGuid():N}@test.invalid/usage",
            new GetOptions(), token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        response = await _client.ApiGetWithOptionsAsync($"/user/missing-{Guid.NewGuid():N}@test.invalid/usage",
            new GetOptions { Bearer = userLogin.Token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var admin = _nextDetails();
        _ = await _signupAsync(admin);
        await GrantRoleAsync(admin.Email, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var adminLogin = await _loginAsync(admin);
        response = await _client.ApiGetWithOptionsAsync($"/user/{other.Email}/usage",
            new GetOptions { Bearer = adminLogin.Token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        Assert.Equal(new UserUsage(1, 2, 2, 1, 24),
            await response.ReadAsJsonAsync<UserUsage>(TestContext.Current.CancellationToken));

        response = await _client.ApiGetWithOptionsAsync($"/user/missing-{Guid.NewGuid():N}@test.invalid/usage",
            new GetOptions { Bearer = adminLogin.Token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestUserDetails_RequiresAuthentication()
    {
        var response = await _client.ApiGetWithOptionsAsync("/user", new GetOptions(),
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
#endregion
}