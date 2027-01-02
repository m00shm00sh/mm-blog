using System.Net;
using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Db;

using CsSsg.Test.Fixtures;
using CsSsg.Test.User;
using static CsSsg.Test.User.AdminRoleTestSupport;

using CsSsg.Test.HtmlApi.Fixture;
using CsSsg.Test.HtmlApi.Html;
using CsSsg.Test.HtmlApi.Http;

using Request = CsSsg.Src.User.Request;

namespace CsSsg.Test.HtmlApi.ApiKeys;

public class ApiTests_ApiKeyManagement : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>, IClassFixture<GarageFixture>
{
    private readonly ILogger<ApiTests_ApiKeyManagement> _logger;
    private readonly HttpClient _client;
    private readonly PostgresFixture _dbFixture;
    private static int _userCounter;

    public ApiTests_ApiKeyManagement(PostgresFixture fixture, PasswordHashingFixture hashingFixture, GarageFixture garageFixture,
        ITestOutputHelper outputHelper)
    {
        _dbFixture = fixture;
        var factory = new WebAppFactory(outputHelper, fixture, hashingFixture, garageFixture);
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });
        _logger = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper))
            .CreateLogger<ApiTests_ApiKeyManagement>();
    }

    private static int _nextUserId => Interlocked.Increment(ref _userCounter);

    private Request _nextDetails()
    {
        var next = _nextUserId;
        var user = new Request($"{next:00}@test!html!apikeys", $"test{next}");
        _logger.LogInformation("Create user {email}", user.Email);
        return user;
    }

    private async Task<string> _signupAndGetCookieAsync(Request user)
    {
        var response = await _client.PostProtectedFormAsync(
            "/auth/login", "name=signupButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["email"] = user.Email,
                ["password"] = user.Password
            }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var cookie = response.TryGetSessionCookie();
        Assert.NotNull(cookie);
        return cookie;
    }

    private async Task<string> _loginAndGetCookieAsync(Request user)
    {
        var response = await _client.PostProtectedFormAsync(
            "/auth/login", "name=loginButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["email"] = user.Email,
                ["password"] = user.Password
            }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var cookie = response.TryGetSessionCookie();
        Assert.NotNull(cookie);
        return cookie;
    }

    private async Task _grantAdminUsersAsync(string email)
    {
        await using var db = _dbFixture.CreateContext();
        await AdminRoleTestSupport.GrantRoleAsync(db, email,
            (RoleNamespace.Special, TAG_ADMIN_USERS), TestContext.Current.CancellationToken);
    }

    private Task<HttpResponseMessage> _getAsync(string uri, string cookie)
        => _client.GetWithOptionsAsync(uri, new GetOptions { Cookie = cookie },
            token: TestContext.Current.CancellationToken);

    private Task<HttpResponseMessage> _postFormAsync(string getUri, string postUri,
        IEnumerable<KeyValuePair<string, string>> fields, string cookie, bool skipCsrf = false)
        => _client.PostProtectedFormAsync(getUri, postUri, fields, cookie, skipCsrf: skipCsrf,
            token: TestContext.Current.CancellationToken);

    private static List<KeyValuePair<string, string>> _createFields(string ownerEmail, string name,
        params (string Field, string Value)[] extra)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("owner_email", ownerEmail),
            new("name", name)
        };
        fields.AddRange(extra.Select(pair => new KeyValuePair<string, string>(pair.Field, pair.Value)));
        return fields;
    }

    private async Task<CsSsg.Src.Db.ApiKey> _findKeyAsync(Guid id)
    {
        await using var db = _dbFixture.CreateContext();
        return await db.ApiKeys.AsNoTracking()
            .Include(key => key.Permits)
            .SingleAsync(key => key.Id == id, TestContext.Current.CancellationToken);
    }

    private static string _extractToken(string html)
    {
        var match = Regex.Match(html, "<code id=\"api-key-token\">([^<]+)</code>");
        Assert.True(match.Success, "missing token in created page");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static Guid _extractKeyId(string html)
    {
        var match = Regex.Match(html, "/user/api-keys/([0-9a-fA-F-]{36})");
        Assert.True(match.Success, "missing key detail link in created page");
        return Guid.Parse(match.Groups[1].Value);
    }

    [Fact]
    public async Task TestApiKeyPages_RequireAuth()
    {
        var list = await _client.GetAsync("/user/api-keys", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);

        var post = await _client.PostEmptyAsync("/user/api-keys", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);

        var detail = await _client.GetAsync($"/user/api-keys/{Guid.NewGuid()}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, detail.StatusCode);
    }

    [Fact]
    public async Task TestCreateKey_ShowsTokenOnceAndPersistsMetadata()
    {
        var user = _nextDetails();
        var cookie = await _signupAndGetCookieAsync(user);

        var page = await _getAsync("/user/api-keys", cookie);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var pageHtml = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Create API key", pageHtml);
        Assert.Contains("value=\"view-media\"", pageHtml);
        Assert.Contains("value=\"bulk-listing\"", pageHtml);
        Assert.Contains("value=\"bulk-search\"", pageHtml);
        Assert.DoesNotContain("value=\"api-key-management\"", pageHtml);
        Assert.DoesNotContain("api-key-token", pageHtml);

        var home = await _getAsync("/user", cookie);
        Assert.Contains("/user/api-keys", await home.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var name = $"reader-{Guid.NewGuid():N}";
        var response = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, name,
                ("permit", "view-media"),
                ("permit", "view-posts"),
                ("permit_limit_view-posts", "10"),
                ("window_seconds_view-posts", "60"),
                ("max_batch_size_view-posts", "5")), cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("no-cache", response.Headers.Pragma.ToString());
        Assert.Contains("no-referrer", response.Headers.GetValues("Referrer-Policy"));
        var createdHtml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var token = _extractToken(createdHtml);
        Assert.StartsWith("cssg_", token, StringComparison.Ordinal);
        var keyId = _extractKeyId(createdHtml);

        await using (var db = _dbFixture.CreateContext())
        {
            var key = await db.ApiKeys.AsNoTracking().Include(k => k.Permits)
                .SingleAsync(k => k.Id == keyId, TestContext.Current.CancellationToken);
            Assert.Equal(name, key.Name);
            Assert.Equal(2, key.Permits.Count);
            var limited = Assert.Single(key.Permits, p => p.Permit == "view-posts");
            Assert.Equal(ApiKeyPermitMode.Limit, limited.PermitMode);
            Assert.Equal(10, limited.PermitLimit);
            Assert.Equal(60, limited.WindowSeconds);
            Assert.Equal(5, limited.MaxBatchSize);
        }

        var list = await _getAsync("/user/api-keys", cookie);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listHtml = await list.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(name, listHtml);
        Assert.Contains("active", listHtml);
        Assert.Contains("view-media: inherit", listHtml);
        Assert.Contains("view-posts: 10 requests/60s, max batch 5", listHtml);
        Assert.DoesNotContain(token, listHtml);
        Assert.DoesNotContain("api-key-token", listHtml);

        var detail = await _getAsync($"/user/api-keys/{keyId}", cookie);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var detailHtml = await detail.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(name, detailHtml);
        Assert.Contains(user.Email, detailHtml);
        Assert.DoesNotContain(token, detailHtml);
        Assert.DoesNotContain("api-key-token", detailHtml);
    }

    [Fact]
    public async Task TestCreateKey_ValidatesFormAndLimits()
    {
        var user = _nextDetails();
        var cookie = await _signupAndGetCookieAsync(user);

        var missingPermit = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "no-permit"), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, missingPermit.StatusCode);

        var unknownPermit = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "unknown-permit", ("permit", "api-key-management")), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, unknownPermit.StatusCode);

        var partialLimit = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "partial", ("permit", "view-posts"),
                ("permit_limit_view-posts", "10")), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, partialLimit.StatusCode);

        var invalidExpiry = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "bad-expiry", ("permit", "view-media"),
                ("expires_at", "not-a-date")), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, invalidExpiry.StatusCode);

        var looser = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "looser", ("permit", "view-posts"),
                ("permit_limit_view-posts", "301"), ("window_seconds_view-posts", "60")), cookie);
        Assert.Equal(HttpStatusCode.Forbidden, looser.StatusCode);

        var noCsrf = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "no-csrf", ("permit", "view-media")), cookie, skipCsrf: true);
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);

        await using var db = _dbFixture.CreateContext();
        Assert.False(await db.ApiKeys.AnyAsync(key => key.Name == "looser",
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateKey_ValidatesNamePermitsAndExpiry()
    {
        var user = _nextDetails();
        var cookie = await _signupAndGetCookieAsync(user);

        var missingName = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "", ("permit", "view-media")), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, missingName.StatusCode);

        var longName = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, new string('a', 129), ("permit", "view-media")), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, longName.StatusCode);

        var duplicatePermit = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "duplicate", ("permit", "view-media"), ("permit", "view-media")),
            cookie);
        Assert.Equal(HttpStatusCode.BadRequest, duplicatePermit.StatusCode);

        var invalidLimit = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "invalid-limit", ("permit", "view-media"),
                ("permit_limit_view-media", "0"), ("window_seconds_view-media", "60")), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, invalidLimit.StatusCode);

        var invalidBatch = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "invalid-batch", ("permit", "view-media"),
                ("max_batch_size_view-media", "abc")), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, invalidBatch.StatusCode);

        var pastExpiry = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "past-expiry", ("permit", "view-media"),
                ("expires_at", "2000-01-01T00:00:00Z")), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, pastExpiry.StatusCode);

        var valid = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "expires-later", ("permit", ""), ("permit", "view-media"),
                ("expires_at", "2099-01-01T00:00:00Z")), cookie);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        var keyId = _extractKeyId(await valid.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var key = await _findKeyAsync(keyId);
        Assert.NotNull(key.ExpiresAt);
        Assert.Equal(2099, key.ExpiresAt!.Value.Year);

        var invalidReplace = await _postFormAsync($"/user/api-keys/{keyId}",
            $"/user/api-keys/{keyId}/permits",
            [new KeyValuePair<string, string>("owner_email", user.Email)], cookie);
        Assert.Equal(HttpStatusCode.BadRequest, invalidReplace.StatusCode);
    }

    [Fact]
    public async Task TestReplacePermitsAndRevokeKey()
    {
        var user = _nextDetails();
        var cookie = await _signupAndGetCookieAsync(user);
        var create = await _postFormAsync("/user/api-keys", "/user/api-keys",
            _createFields(user.Email, "change-me", ("permit", "view-media")), cookie);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var createdHtml = await create.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var keyId = _extractKeyId(createdHtml);
        var detailUri = $"/user/api-keys/{keyId}";

        var detail = await _getAsync(detailUri, cookie);
        var detailDoc = Loaders.LoadHtml(
            await detail.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.NotNull(detailDoc.DocumentNode.SelectSingleNode(
            "//input[@name='permit' and @value='view-media' and @checked]"));

        var replace = await _postFormAsync(detailUri, detailUri + "/permits",
            [
                new KeyValuePair<string, string>("owner_email", user.Email),
                new KeyValuePair<string, string>("permit", "view-posts"),
                new KeyValuePair<string, string>("permit_limit_view-posts", "10"),
                new KeyValuePair<string, string>("window_seconds_view-posts", "60"),
                new KeyValuePair<string, string>("max_batch_size_view-posts", "2")
            ], cookie);
        Assert.Equal(HttpStatusCode.Redirect, replace.StatusCode);
        Assert.Equal(detailUri, replace.Headers.Location?.OriginalString);
        var replaced = await _findKeyAsync(keyId);
        var permit = Assert.Single(replaced.Permits);
        Assert.Equal("view-posts", permit.Permit);
        Assert.Equal(ApiKeyPermitMode.Limit, permit.PermitMode);
        Assert.Equal(2, permit.MaxBatchSize);

        var looserReplace = await _postFormAsync(detailUri, detailUri + "/permits",
            [
                new KeyValuePair<string, string>("owner_email", user.Email),
                new KeyValuePair<string, string>("permit", "view-posts"),
                new KeyValuePair<string, string>("permit_limit_view-posts", "999"),
                new KeyValuePair<string, string>("window_seconds_view-posts", "60")
            ], cookie);
        Assert.Equal(HttpStatusCode.Forbidden, looserReplace.StatusCode);
        Assert.Equal(10, (await _findKeyAsync(keyId)).Permits.Single().PermitLimit);

        var missingConfirm = await _postFormAsync(detailUri, detailUri + "/revoke",
            [new KeyValuePair<string, string>("owner_email", user.Email)], cookie);
        Assert.Equal(HttpStatusCode.BadRequest, missingConfirm.StatusCode);

        var revoke = await _postFormAsync(detailUri, detailUri + "/revoke",
        [
            new KeyValuePair<string, string>("owner_email", user.Email),
            new KeyValuePair<string, string>("cb_revoke", "on")
        ], cookie);
        Assert.Equal(HttpStatusCode.Redirect, revoke.StatusCode);
        Assert.Equal("/user/api-keys", revoke.Headers.Location?.OriginalString);
        var revoked = await _findKeyAsync(keyId);
        Assert.NotNull(revoked.RevokedAt);

        var revokedDetail = await _getAsync(detailUri, cookie);
        var revokedHtml = await revokedDetail.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("revoked", revokedHtml);
        Assert.DoesNotContain("Replace permits", revokedHtml);
        Assert.DoesNotContain("Revoke key", revokedHtml);
    }

    [Fact]
    public async Task TestAdminCanManageAnotherUsersKeys()
    {
        var admin = _nextDetails();
        var target = _nextDetails();
        var other = _nextDetails();
        _ = await _signupAndGetCookieAsync(admin);
        _ = await _signupAndGetCookieAsync(target);
        var otherCookie = await _signupAndGetCookieAsync(other);
        await _grantAdminUsersAsync(admin.Email);
        var adminCookie = await _loginAndGetCookieAsync(admin);

        var targetQuery = "?user=" + Uri.EscapeDataString(target.Email);
        var forbiddenList = await _getAsync("/user/api-keys" + targetQuery, otherCookie);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenList.StatusCode);

        var targetDetails = await _getAsync("/user/details" + targetQuery, adminCookie);
        var targetDetailsHtml = await targetDetails.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("/user/api-keys?user=" + Uri.EscapeDataString(target.Email), targetDetailsHtml);

        var adminList = await _getAsync("/user/api-keys" + targetQuery, adminCookie);
        Assert.Equal(HttpStatusCode.OK, adminList.StatusCode);
        Assert.Contains(target.Email,
            await adminList.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var create = await _postFormAsync("/user/api-keys" + targetQuery, "/user/api-keys",
            _createFields(target.Email, "admin-made",
                ("permit", "view-posts"),
                ("permit_limit_view-posts", "500"),
                ("window_seconds_view-posts", "60")), adminCookie);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var createdHtml = await create.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var keyId = _extractKeyId(createdHtml);
        Assert.Contains("?user=" + Uri.EscapeDataString(target.Email), createdHtml);

        await using (var db = _dbFixture.CreateContext())
        {
            var key = await db.ApiKeys.AsNoTracking().SingleAsync(k => k.Id == keyId,
                TestContext.Current.CancellationToken);
            var targetUid = await db.Users.Where(u => u.Email == target.Email)
                .Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
            var adminUid = await db.Users.Where(u => u.Email == admin.Email)
                .Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(targetUid, key.UserId);
            Assert.Equal(adminUid, key.CreatedById);
        }

        var forbiddenCreate = await _postFormAsync("/user/api-keys" + targetQuery, "/user/api-keys",
            _createFields(target.Email, "forbidden", ("permit", "view-media")), otherCookie);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenCreate.StatusCode);

        var keyBase = $"/user/api-keys/{keyId}";
        var detailUri = keyBase + targetQuery;
        var adminDetail = await _getAsync(detailUri, adminCookie);
        Assert.Equal(HttpStatusCode.OK, adminDetail.StatusCode);

        var nonAdminDetail = await _getAsync(detailUri, otherCookie);
        Assert.Equal(HttpStatusCode.Forbidden, nonAdminDetail.StatusCode);

        var wrongOwner = await _getAsync($"{keyBase}?user=" +
                                         Uri.EscapeDataString(other.Email), adminCookie);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);

        var wrongOwnerPermits = await _postFormAsync(keyBase, keyBase + "/permits",
            [
                new KeyValuePair<string, string>("owner_email", other.Email),
                new KeyValuePair<string, string>("permit", "view-media")
            ], adminCookie);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwnerPermits.StatusCode);

        var wrongOwnerRevoke = await _postFormAsync(keyBase, keyBase + "/revoke",
            [
                new KeyValuePair<string, string>("owner_email", other.Email),
                new KeyValuePair<string, string>("cb_revoke", "on")
            ], adminCookie);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwnerRevoke.StatusCode);

        var unknownTarget = await _getAsync("/user/api-keys?user=missing%40example.com", adminCookie);
        Assert.Equal(HttpStatusCode.NotFound, unknownTarget.StatusCode);

        var replace = await _postFormAsync(detailUri, keyBase + "/permits",
            [
                new KeyValuePair<string, string>("owner_email", target.Email),
                new KeyValuePair<string, string>("permit", "view-media")
            ], adminCookie);
        Assert.Equal(HttpStatusCode.Redirect, replace.StatusCode);
        Assert.Equal(detailUri, replace.Headers.Location?.OriginalString);
        Assert.Equal("view-media", Assert.Single((await _findKeyAsync(keyId)).Permits).Permit);

        var revoke = await _postFormAsync(detailUri, keyBase + "/revoke",
            [
                new KeyValuePair<string, string>("owner_email", target.Email),
                new KeyValuePair<string, string>("cb_revoke", "on")
            ], adminCookie);
        Assert.Equal(HttpStatusCode.Redirect, revoke.StatusCode);
        Assert.Equal("/user/api-keys" + targetQuery, revoke.Headers.Location?.OriginalString);
        Assert.NotNull((await _findKeyAsync(keyId)).RevokedAt);
    }
}
