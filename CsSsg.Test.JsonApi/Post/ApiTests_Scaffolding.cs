using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Post;
using static CsSsg.Src.Post.IManageCommand;
using CsSsg.Src.User;
using Request = CsSsg.Src.User.Request;

using CsSsg.Test.Fixtures;
using CsSsg.Test.JsonApi.Fixture;
using CsSsg.Test.JsonApi.Http;
using static CsSsg.Test.JsonApi.Http.RequestUtils;

namespace CsSsg.Test.JsonApi.Post;

public partial class ApiTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>, IClassFixture<GarageFixture>
{
    #region scaffolding

    private readonly ILogger<ApiTests> _logger;
    private readonly HttpClient _client;
    private readonly PostgresFixture _dbFixture;

    // this must be static for adequate sharing as xunit seems to be producing multiple instances
    private static int _userCounter;
    private static int _postCounter;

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

    private static int _nextUserId => Interlocked.Increment(ref _userCounter);
    private static int _nextPostId => Interlocked.Increment(ref _postCounter);

    private record struct LoggedInUser(Request Details, string Bearer);

    private async Task<LoggedInUser> _nextSignedUpUserAsync()
    {
        var user = _nextDetails();
        var response = await _client.ApiPostJsonAsync("/auth/signup", user,
            token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.ReadAsJsonAsync<LoginResponse>(TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(body.Token));
        return new LoggedInUser(user, body.Token);
    }

    private Request _nextDetails()
    {
        var next = _nextUserId;
        var nextUserId = $"{next:00}";
        _logger.LogInformation("Create user {nextUserId}", nextUserId);
        return new Request(Email: $"{nextUserId}@test!json!post", Password: $"test{nextUserId}");
    }

    private async Task _setVisibilityAsync(string bearer, string slug, PostVisibility visibility)
    {
        var cmd = new SetTags(new PostTags { Visibility = visibility });
        var response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slug}/tags", bearer, cmd,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task<PostContents> _getPostContentsAsync(string? bearer, string slug)
    {
        var response = await _client.ApiGetWithOptionsAsync($"/blog/{slug}", new GetOptions { Bearer = bearer },
            token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsJsonAsync<PostContents>(TestContext.Current.CancellationToken)
               ?? throw new InvalidOperationException("missing post contents");
    }

    #endregion
}
