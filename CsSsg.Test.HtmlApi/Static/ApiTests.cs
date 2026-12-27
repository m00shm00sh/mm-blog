using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Db;
using CsSsg.Src.User;

using CsSsg.Test.Fixtures;
using CsSsg.Test.HtmlApi.Fixture;
using CsSsg.Test.HtmlApi.Http;
using CsSsg.Test.StreamSupport;
using CsSsg.Test.User;
using static CsSsg.Test.HtmlApi.Http.RequestUtils;

namespace CsSsg.Test.HtmlApi.Static;

public class ApiTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>,
    IClassFixture<GarageFixture>
{
    private readonly ILogger<ApiTests> _logger;
    private readonly HttpClient _client;
    private readonly PostgresFixture _dbFixture;

    private static int _userCounter;

    public ApiTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture, GarageFixture garageFixture,
        ITestOutputHelper outputHelper)
    {
        _dbFixture = fixture;
        var factory = new WebAppFactory(outputHelper, fixture, hashingFixture, garageFixture);
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });
        _logger = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper)).CreateLogger<ApiTests>();
    }

    private static Request _nextDetails()
    {
        var next = Interlocked.Increment(ref _userCounter);
        return new Request($"{next:00}@test!static", $"teststatic{next}");
    }

    private async Task<(Request User, string Session)> _signupAsync()
    {
        var user = _nextDetails();
        var response = await _client.PostProtectedFormAsync(
            "/auth/login", "name=signupButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["email"] = user.Email,
                ["password"] = user.Password
            }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var session = response.TryGetSessionCookie();
        Assert.NotNull(session);
        return (user, session!);
    }

    private async Task<(Request User, string Session)> _signupAdminAsync()
    {
        var (user, _) = await _signupAsync();
        await using (var db = _dbFixture.CreateContext())
            await AdminRoleTestSupport.GrantRoleAsync(db, user.Email,
                (RoleNamespace.Special, AdminRoleTestSupport.TAG_ADMIN_CONTENT),
                TestContext.Current.CancellationToken);
        var response = await _client.PostProtectedFormAsync(
            "/auth/login", "name=loginButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["email"] = user.Email,
                ["password"] = user.Password
            }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var session = response.TryGetSessionCookie();
        Assert.NotNull(session);
        return (user, session!);
    }

    [Fact]
    public async Task TestStatic_RequiresAdminForUpload()
    {
        var response = await _client.GetAsync("/static/-new", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        var (_, session) = await _signupAsync();
        response = await _client.GetWithOptionsAsync("/static/-new",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestStatic_AdminUpload_ReadPublicWithRevisionAndIfModifiedSince()
    {
        var (_, session) = await _signupAdminAsync();
        await using var stream = new RepeatingByteStream(65, 4);
        var file = new TestMedia("text/css", stream);
        var uploadResponse = await _client.PostProtectedMultipartFormAsync(
            "/static/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("index.css", file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, uploadResponse.StatusCode);
        Assert.Equal("/static/index.css", uploadResponse.Headers.Location?.OriginalString);

        _logger.LogInformation("Fetch static asset anonymously");
        var response = await _client.GetAsync("/static/index.css", TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/css", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 65, 65, 65, 65 },
            await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        var lastModified = response.Content.Headers.LastModified;
        Assert.NotNull(lastModified);

        response = await _client.GetWithOptionsAsync("/static/index.css",
            new GetOptions { IfModifiedSince = lastModified }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);

        response = await _client.GetAsync("/static/index.css?revision=1", TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        response = await _client.GetAsync("/static/index.css?revision=2", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        response = await _client.GetWithOptionsAsync("/static",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var listing = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("index.css", listing);
    }
}
