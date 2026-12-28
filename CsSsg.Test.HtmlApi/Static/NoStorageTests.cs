using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Db;
using CsSsg.Src.Program;
using CsSsg.Src.User;

using CsSsg.Test.Fixtures;
using CsSsg.Test.HtmlApi.Fixture;
using CsSsg.Test.HtmlApi.Http;
using CsSsg.Test.StreamSupport;
using CsSsg.Test.User;
using static CsSsg.Test.HtmlApi.Http.RequestUtils;

namespace CsSsg.Test.HtmlApi.Static;

public class NoStorageTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>,
    IClassFixture<GarageFixture>
{
    private sealed class NoStorageWebAppFactory(
        ITestOutputHelper outputHelper, PostgresFixture dbFixture, PasswordHashingFixture hashingFixture,
        GarageFixture garageFixture)
        : WebAppFactoryBase(outputHelper, dbFixture, hashingFixture, garageFixture)
    {
        protected override string FeatureFlags => Features.HtmlApi;

        protected override void ConfigureServices(IServiceCollection services)
        {
            services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo("./keys"))
                .SetApplicationName("csssg-htmlapitest-nostorage");
        }
    }

    private readonly ILogger<NoStorageTests> _logger;
    private readonly HttpClient _client;
    private readonly PostgresFixture _dbFixture;
    private static int _userCounter;

    public NoStorageTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture,
        GarageFixture garageFixture, ITestOutputHelper outputHelper)
    {
        _dbFixture = fixture;
        var factory = new NoStorageWebAppFactory(outputHelper, fixture, hashingFixture, garageFixture);
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });
        _logger = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper))
            .CreateLogger<NoStorageTests>();
    }

    private static Request NextUserDetails()
    {
        var next = Interlocked.Increment(ref _userCounter);
        return new Request($"{next:00}@test!nostorage-static", $"testnostorage{next}");
    }

    private async Task<(Request User, string Session)> SignupAdminAsync()
    {
        var user = NextUserDetails();
        var response = await _client.PostProtectedFormAsync(
            "/auth/login", "name=signupButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["email"] = user.Email,
                ["password"] = user.Password
            }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        await using (var db = _dbFixture.CreateContext())
            await AdminRoleTestSupport.GrantRoleAsync(db, user.Email,
                (RoleNamespace.Special, AdminRoleTestSupport.TAG_ADMIN_CONTENT),
                TestContext.Current.CancellationToken);
        response = await _client.PostProtectedFormAsync(
            "/auth/login", "name=loginButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["email"] = user.Email,
                ["password"] = user.Password
            }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var session = response.TryGetSessionCookie();
        Assert.NotNull(session);
        return (user, session);
    }

    [Fact]
    public async Task TestStaticUploadAndFetchWithoutStorageHandlerReturn503()
    {
        var (user, session) = await SignupAdminAsync();
        await using var stream = new RepeatingByteStream(65, 1);
        var uploadResponse = await _client.PostProtectedMultipartFormAsync(
            "/static/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("missing.css", new TestMedia("text/css", stream))
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, uploadResponse.StatusCode);

        await using (var db = _dbFixture.CreateContext())
        {
            var token = TestContext.Current.CancellationToken;
            var uid = await db.Users.Where(u => u.Email == user.Email).Select(u => u.Id).SingleAsync(token);
            var assetId = Guid.CreateVersion7();
            var revisionId = Guid.CreateVersion7();
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO static_assets (id, slug, author_id) VALUES ({assetId}, 'missing.css', {uid})",
                token);
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO static_revisions
                     (id, asset_id, content_length, content_type, location)
                 VALUES ({revisionId}, {assetId}, 1, 'text/css', 's3:static:{revisionId:D}')
                 """, token);
        }

        var fetch = await _client.GetAsync("/static/missing.css", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, fetch.StatusCode);
        _logger.LogInformation("verified no-handler static behavior");
    }
}
