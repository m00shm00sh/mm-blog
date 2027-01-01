using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using AppDbContext = CsSsg.Src.Db.AppDbContext;
using CsSsg.Src.Post;
using IRevision = CsSsg.Src.Post.IRevisionWithAuthor;
using Request = CsSsg.Src.User.Request;

using CsSsg.Test.Fixtures;
using LibApiTests = CsSsg.Test.Post.ApiTests;
using CsSsg.Test.SharedTypes;
using CsSsg.Test.StreamSupport;

using CsSsg.Test.HtmlApi.Fixture;
using CsSsg.Test.HtmlApi.Html;
using CsSsg.Test.HtmlApi.Http;
using static CsSsg.Test.HtmlApi.Http.RequestUtils;

namespace CsSsg.Test.HtmlApi.Media;

public class ApiTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>, IClassFixture<GarageFixture>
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
    private static int _nextFileId => Interlocked.Increment(ref _postCounter);

    private record struct LoggedInUser(Request Details, string SessionCookie);

    private async Task<LoggedInUser> _nextSignedUpUserAsync()
    {
        var user = _nextDetails();
        var response = await _client.PostProtectedFormAsync(
            "/auth/login", "name=signupButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["email"] = user.Email,
                ["password"] = user.Password,
            }, token: TestContext.Current.CancellationToken);
        var sessionCookie = response.TryGetSessionCookie();
        Assert.False(string.IsNullOrEmpty(sessionCookie));
        return new LoggedInUser(user, sessionCookie);
    }

    private Request _nextDetails()
    {
        var next = _nextUserId;
        var nextUserId = $"{next:00}";
        _logger.LogInformation("Create user {nextUserId}", nextUserId);
        return new Request(Email: $"{nextUserId}@test!html!media", Password: $"test{nextUserId}");
    }

    #endregion

    #region Create and view media

    [Fact]
    public async Task TestCreateMedia_RequiresAuth()
    {
        var response = await _client.GetAsync("/media/-new", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, skipCsrf: true, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName()!;
        // check against incorrect slugification
        Assert.Equal(1, slug.Where(c => c == '.').Length());
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia_ThenCheckListing()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName()!;
        var mediaListUrl = "/media";

        response = await _client.GetWithOptionsAsync(mediaListUrl, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        var html = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var listing = html.DocumentNode.SelectSingleNode("//article//ul[@id='listing']");
        var node = listing?.SelectSingleNode($"//li/section/a[@href='{fetchUrl}']/..");
        Assert.NotNull(node);
        Assert.NotNull(node.SelectSingleNode($"//h3[.='{slug}']"));
        Assert.NotNull(node.SelectSingleNode("//div[contains(., 'Content-type: a/a')]"));
        Assert.NotNull(node.SelectSingleNode("//div[contains(., 'Size: 1')]"));
        Assert.NotNull(node.SelectSingleNode("//div[contains(., 'Total size: 1')]"));
        Assert.NotNull(node.SelectSingleNode("//div[contains(., 'Revision count: 1')]"));
        Assert.Null(node.SelectSingleNode("//div[.='Unlisted: Yes']"));
    }

    [Fact]
    public async Task TestSignup_ThenMediaListing_LinksToCreateMedia()
    {
        var token = TestContext.Current.CancellationToken;
        var (_, session) = await _nextSignedUpUserAsync();

        var response = await _client.GetWithOptionsAsync("/media",
            new GetOptions { Cookie = session }, token: token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var doc = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(token));

        var uploadLink = doc.DocumentNode.SelectSingleNode(
            "//article//a[normalize-space(.)='Upload new']");
        Assert.NotNull(uploadLink);
        Assert.Equal("/media/-new", uploadLink.GetAttributeValue("href", ""));
        Assert.NotNull(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/media']"));
        Assert.Null(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/media/-list']"));

        response = await _client.GetWithOptionsAsync(uploadLink.GetAttributeValue("href", ""),
            new GetOptions { Cookie = session }, token: token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [InlineData(false, HttpStatusCode.NotModified)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [Theory]
    public async Task TestSignup_ThenCreateMedia_ThenViewIt_SkipsConditionally(bool publicFetch,
        HttpStatusCode expStatus)
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);

        _logger.LogInformation("fetch entry");
        response = await _client.GetWithOptionsAsync(fetchUrl, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var lastModified = response.Content.Headers.LastModified;
        _logger.LogInformation("fetch entry conditionally");
        response = await _client.GetWithOptionsAsync(fetchUrl, new GetOptions
        {
            Cookie = !publicFetch ? session : null,
            IfModifiedSince = lastModified
        }, token: TestContext.Current.CancellationToken);
        Assert.Equal(expStatus, response.StatusCode);
    }

    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [Theory]
    public async Task TestSignup_ThenCreateMedia_ThenViewIt(bool publicFetch, HttpStatusCode expStatus)
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);

        _logger.LogInformation("fetch entry");
        response = await _client.GetWithOptionsAsync(fetchUrl, new GetOptions
        {
            Cookie = !publicFetch ? session : null
        }, token: TestContext.Current.CancellationToken);

        if ((int)expStatus is >= 200 and <= 299)
        {
            response.EnsureSuccessStatusCode();

            var cType = response.Content.Headers.ContentType?.ToString();
            var bodyResponse = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
            stream.Seekable = true;
            stream.Seek(0, SeekOrigin.Begin);
            var expResponse = await stream.SaveToArrayAsync(TestContext.Current.CancellationToken);
            Assert.Equal(cType, file.ContentType);
            Assert.Equal(expResponse, bodyResponse);
        }
        else
            Assert.Equal(expStatus, response.StatusCode);
    }

    // this verifies that the name slug regex is working adequately
    [Fact]
    public async Task TestSignup_ThenCreateDuplicateMedia_ThenViewIt()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        stream.Seekable = true;
        stream.Seek(0, SeekOrigin.Begin);
        response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        response = await _client.GetWithOptionsAsync(fetchUrl, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia_ThenFetchAfterOutOfBandUpdate_Recovers()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();
        Assert.NotNull(slug);

        _logger.LogInformation("Prime access cache");
        response = await _client.GetWithOptionsAsync(fetchUrl, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        _logger.LogInformation("Advance pver out-of-band to leave the cached permissions stale");
        await using (var db = _dbFixture.CreateContext())
        {
            await db.Media
                .Where(m => m.Slug == slug)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.PVer, m => m.PVer + 1), cancellationToken: TestContext.Current.CancellationToken);
        }

        _logger.LogInformation("Fetch media with stale permissions");
        response = await _client.GetWithOptionsAsync(fetchUrl, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia_ThenManageAfterOutOfBandDelete_ReturnsNotFound()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();
        Assert.NotNull(slug);

        // a content GET primes access-media/{slug} but not the revisions metadata cache used by the manage page
        _logger.LogInformation("Prime access cache");
        response = await _client.GetWithOptionsAsync(fetchUrl, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        _logger.LogInformation("Delete media out-of-band without invalidating the access cache");
        await using (var db = _dbFixture.CreateContext())
        {
            await db.Media.Where(m => m.Slug == slug).ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
        }

        _logger.LogInformation("Manage page for deleted media with stale permissions");
        response = await _client.GetWithOptionsAsync($"{fetchUrl}/manage", new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    #endregion

    #region Update media

    [Fact]
    public async Task TestSignup_ThenCreateMedia_ThenUpdateItWithoutAuth_Fails()
    {
        // we start from an empty slate so need to create a post to have a slug to call update on
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var slug = response.Headers.Location?.OriginalString.SlugName();
        Assert.NotNull(slug);

        _logger.LogInformation("Attempt to publicly fetch update page");
        response = await _client.GetAsync($"/media/{slug}/edit", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia_ThenUpdateIt_RequiresAntiforgery()
    {
        // we start from an empty slate so need to create a post to have a slug to call update on
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var slug = response.Headers.Location?.OriginalString.SlugName();
        Assert.NotNull(slug);

        _logger.LogInformation("Attempt to publicly commit update without csrf");
        await using var stream2 = new RepeatingByteStream(2, 2);
        file = new TestMedia("a/a", stream2);
        response = await _client.PostProtectedMultipartFormAsync(
            $"/media/{slug}/edit", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, skipCsrf: true, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia_ThenUpdateIt()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var slug = response.Headers.Location?.OriginalString.SlugName();
        Assert.NotNull(slug);

        _logger.LogInformation("Update");
        await using var stream2 = new RepeatingByteStream(2, 2);
        file = new TestMedia("a/a", stream2);
        response = await _client.PostProtectedMultipartFormAsync(
            $"/media/{slug}/edit", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia_ThenUpdateIt_ThenCheckListing()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();
        Assert.NotNull(slug);

        _logger.LogInformation("Update");
        await using var stream2 = new RepeatingByteStream(2, 2);
        file = new TestMedia("a/a", stream2);
        response = await _client.PostProtectedMultipartFormAsync(
            $"/media/{slug}/edit", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var listingUrl = "/media";
        response = await _client.GetWithOptionsAsync(listingUrl, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        var html = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var listing = html.DocumentNode.SelectSingleNode("//article//ul[@id='listing']");
        var node = listing?.SelectSingleNode($"//li/section/a[@href='{fetchUrl}']/..");
        Assert.NotNull(node);
        Assert.NotNull(node.SelectSingleNode("//div[contains(., 'Size: 2')]"));
        Assert.NotNull(node.SelectSingleNode("//div[contains(., 'Total size: 3')]"));
        Assert.NotNull(node.SelectSingleNode("//div[contains(., 'Revision count: 2')]"));
        Assert.Null(node.SelectSingleNode("//div[.='Unlisted: Yes']"));

        response = await _client.GetWithOptionsAsync($"/media/{slug}/manage",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var manageHtml = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken));
        Assert.NotNull(manageHtml.DocumentNode.SelectSingleNode("//span[contains(., 'Total size: 3')]"));
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia_ThenUpdateIt_ThenViewRevisions()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        var name = $"smiley{_nextFileId}.a";
        var slugRef = RefBox.Create("");

        var objs = await AsyncEnumerable.Range(1, 2).Select(async (r, _, _) =>
        {
            switch (r)
            {
                case 1:
                    _logger.LogInformation("Create media");
                    var stream = new RepeatingByteStream(1, 1);
                    var file = new TestMedia("a/a", stream);
                    var response = await _client.PostProtectedMultipartFormAsync(
                        "/media/-new", "name=submitButton".AsFormSubmitSelector(),
                        new Dictionary<string, IMultipartEntry>
                        {
                            ["upload"] = new MultipartFile(name, file)
                        }, session, token: TestContext.Current.CancellationToken);
                    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                    var fetchUrl = response.Headers.Location?.OriginalString;
                    Assert.NotNull(fetchUrl);
                    var slug = fetchUrl.SlugName();
                    Assert.NotNull(slug);
                    slugRef.Value = slug;
                    stream.Seekable = true;
                    stream.Seek(0, SeekOrigin.Begin);
                    return file;
                case 2:
                    _logger.LogInformation("Update");
                    slug = slugRef.AssertedValue(string.IsNullOrEmpty, invert: true);
                    var stream2 = new RepeatingByteStream(2, 2);
                    var file2 = new TestMedia("a/a", stream2);
                    response = await _client.PostProtectedMultipartFormAsync(
                        $"/media/{slug}/edit", "name=submitButton".AsFormSubmitSelector(),
                        new Dictionary<string, IMultipartEntry>
                        {
                            ["upload"] = new MultipartFile(name, file2)
                        }, session, token: TestContext.Current.CancellationToken);
                    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                    stream2.Seekable = true;
                    stream2.Seek(0, SeekOrigin.Begin);
                    return file2;
                default:
                    throw new InvalidOperationException($"unexpected case {r}");
            }
        }).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var tab = new[]
        {
            new { RevisionNumber = 1, ExpStatusCode = HttpStatusCode.OK },
            new { RevisionNumber = 3, ExpStatusCode = HttpStatusCode.NotFound }
        };

        await Assert.AllAsync(tab, async arg =>
        {
            var slug = slugRef.AssertedValue(string.IsNullOrEmpty, invert: true);
            var fetchUrl = $"/media/{slug}?revision={arg.RevisionNumber}";
            var response = await _client.GetWithOptionsAsync(fetchUrl, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);

            switch (arg.ExpStatusCode)
            {
                case HttpStatusCode.OK:
                    response.EnsureSuccessStatusCode();

                    var cType = response.Content.Headers.ContentType?.ToString();
                    var bodyResponse = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                    var o = objs[arg.RevisionNumber - 1];
                    var expResponse = await o.ContentStream.SaveToArrayAsync(TestContext.Current.CancellationToken);
                    Assert.Equal(cType, o.ContentType);
                    Assert.Equal(expResponse, bodyResponse);
                    break;
                default:
                    Assert.Equal(arg.ExpStatusCode, response.StatusCode);
                    break;
            }
        });
    }

    [Fact]
    public async Task TestSignup_ThenCreateMedia_ThenUpdateIt_ThenViewIt()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();
        Assert.NotNull(slug);

        _logger.LogInformation("Update");
        await using var stream2 = new RepeatingByteStream(2, 2);
        file = new TestMedia("a/a", stream2);
        response = await _client.PostProtectedMultipartFormAsync(
            $"/media/{slug}/edit", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        response = await _client.GetWithOptionsAsync(fetchUrl, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        var cType = response.Content.Headers.ContentType?.ToString();
        var bodyResponse = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        stream2.Seekable = true;
        stream2.Seek(0, SeekOrigin.Begin);
        var expResponse = await stream2.SaveToArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(cType, file.ContentType);
        Assert.Equal(expResponse, bodyResponse);
    }

    #endregion

    #region Manage page tests

    [Fact]
    public async Task TestCreateMedia_ThenAccessManagePage_FailsForPublic()
    {
        var (_, session1) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session1, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName()!;

        _logger.LogInformation("Attempt to fetch manage page");
        var newSlug = $"<Hello -{_nextFileId}>";
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Rename".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newname"] = newSlug
            }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateMedia_ThenMakeItUnlisted_ThenViewItsManagePagePublicly()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Change entry permissions");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Change tags".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["visibility"] = "unlisted"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        _logger.LogInformation("Fetch manage page publicly");
        response = await _client.GetAsync($"/media/{slug}/manage", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Null(html.DocumentNode.SelectSingleNode("//div[contains(@class, 'manage-actions-container')]"));
    }

    #endregion

    #region Rename media tests

    [Fact]
    public async Task TestCreateMedia_ThenRenameIt()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Rename entry");
        var newSlug = $"smiley{_nextFileId}.a.b";
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Rename".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newname"] = newSlug
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        fetchUrl = response.Headers.Location?.OriginalString;
        slug = fetchUrl?.SlugName();
        Assert.True(slug?.EndsWith("-a.b"));
    }

    [Fact]
    public async Task TestCreateMedia_ThenRenameIt_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Rename entry");
        var newSlug = $"smiley{_nextFileId}.a.b";
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Rename".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newname"] = newSlug
            }, session, skipCsrf: true, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateMedia_ThenRename_ThenFetchIt_FailsForOldName()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Rename entry");
        var newSlug = $"smiley{_nextFileId}.a.b";
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Rename".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newname"] = newSlug
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        response = await _client.GetAsync($"/media/{slug}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateMedia_ThenRenameIt_ThenViewIt()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Rename entry");
        var newSlug = $"smiley{_nextFileId}.a.b";
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Rename".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newname"] = newSlug
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        fetchUrl = response.Headers.Location?.OriginalString;

        _logger.LogInformation("fetch entry");
        response = await _client.GetWithOptionsAsync(fetchUrl!, new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    #endregion

    #region Change media tags tests

    [Fact]
    public async Task TestCreateMedia_ThenMakeItUnlisted()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Change entry permissions");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Change tags".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["visibility"] = "unlisted"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateMedia_ThenMakeItUnlisted_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Change entry permissions");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Change tags".AsFormSubmitSelector(),
            new Dictionary<string, string>(), session, skipCsrf: true, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateMedia_ThenMakeItUnlisted_ThenViewItPublicly()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Change entry permissions");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Change tags".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["visibility"] = "unlisted"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        _logger.LogInformation("Fetch entry publicly");
        response = await _client.GetAsync($"/media/{slug}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateMedia_ThenMakeItUnlisted_ThenMakeItPrivateAgain()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Change entry permissions");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Change tags".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["visibility"] = "unlisted"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        _logger.LogInformation("Reset entry permissions");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Change tags".AsFormSubmitSelector(),
            new Dictionary<string, string>(), session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        _logger.LogInformation("Attempt to fetch entry publicly");
        response = await _client.GetAsync($"/media/{slug}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateMedia_ThenSetTags_ThenFilterByExtraTags()
    {
        var (_, session) = await _nextSignedUpUserAsync();
        ICollection<string> auxTags = ["X"];

        _logger.LogInformation("Create media and apply permissions");
        var entries = await AsyncEnumerable.Range(0, 2).Select(async (i, _, _) =>
        {
            await using var stream = new RepeatingByteStream(1, 1);
            var file = new TestMedia("a/a", stream);
            var name = $"smiley{_nextFileId}.a";
            var response = await _client.PostProtectedMultipartFormAsync(
                "/media/-new", "name=submitButton".AsFormSubmitSelector(),
                new Dictionary<string, IMultipartEntry>
                {
                    ["upload"] = new MultipartFile(name, file)
                }, session, token: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

            var fetchUrl = response.Headers.Location?.OriginalString;
            var slug = fetchUrl?.SlugName();
            Assert.NotNull(slug);

            if (i % 2 == 1)
            {
                _logger.LogInformation("Change entry permissions");
                response = await _client.PostProtectedFormAsync(
                    $"/media/{slug}/manage", "value=Change tags".AsFormSubmitSelector(),
                    new Dictionary<string, string>
                    {
                        ["tags"] = string.Join(" ", auxTags)
                    }, session, token: TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            }

            return slug;
        }).ToListAsync(TestContext.Current.CancellationToken);

        var listingUrl = "/media";
        var response = await _client.GetWithOptionsAsync(listingUrl, new GetOptions { Cookie = session },
            auxTags.Select(s => ("xtags", s)), TestContext.Current.CancellationToken);
        var html = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var listing = html.DocumentNode.SelectSingleNode("//article//ul[@id='listing']");

        Assert.NotNull(listing?.SelectSingleNode($"//h3[.='{entries[1]}']"));
        Assert.Null(listing.SelectSingleNode($"//h3[.='{entries[0]}']"));
    }

    #endregion

    #region Change media author tests

    [Fact]
    public async Task TestCreateMedia_ThenChangeAuthor()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Sign up next user");
        var (u2, _) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Change author");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Set new author".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newauthor"] = u2.Email
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateMedia_ThenChangeAuthor_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Sign up next user");
        var (u2, _) = await _nextSignedUpUserAsync();
        _logger.LogInformation("Attempt to change author");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Set new author".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newauthor"] = u2.Email
            }, session, skipCsrf: true, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateMedia_ThenChangeAuthor_FailsForInvalidNewAuthor()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Attempt to change author");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Set new author".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newauthor"] = "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateMedia_ThenChangeAuthor_TransfersOwnership()
    {
        var (_, session1) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session1, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Sign up next user");
        var (u2, session2) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Change author");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Set new author".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newauthor"] = u2.Email
            }, session1, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        _logger.LogInformation("Fetch");
        response = await _client.GetWithOptionsAsync($"/media/{slug}", new GetOptions { Cookie = session1 }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        response = await _client.GetWithOptionsAsync($"/media/{slug}", new GetOptions { Cookie = session2 }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    #endregion

    #region Delete media tests

    [Fact]
    public async Task TestCreateMedia_ThenDeleteIt()
    {
        var (_, session) = await _nextSignedUpUserAsync();
        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Delete media");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Confirm delete".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["cb_delete"] = "on"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateMedia_ThenDeleteIt_RequiresConfirmation()
    {
        var (_, session) = await _nextSignedUpUserAsync();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Delete");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Confirm delete".AsFormSubmitSelector(),
            new Dictionary<string, string>(), session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("delete confirmation", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateMedia_ThenDeleteIt_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync();
        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Attempt to delete");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Confirm delete".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["cb_delete"] = "on"
            }, session, skipCsrf: true, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateMedia_ThenDeleteIt_DeletesIt()
    {
        var (_, session) = await _nextSignedUpUserAsync();
        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fetchUrl = response.Headers.Location?.OriginalString;
        Assert.NotNull(fetchUrl);
        var slug = fetchUrl.SlugName();

        _logger.LogInformation("Delete post");
        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Confirm delete".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["cb_delete"] = "on"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        _logger.LogInformation("Attempt to fetch");
        response = await _client.GetWithOptionsAsync($"/media/{slug}", new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    #endregion
    
    [Fact]
    public async Task TestCreateMedia_ThenPruneRevisions()
    {
        var (_, session) = await _nextSignedUpUserAsync();
        await using var stream = new RepeatingByteStream(1, 1);
        var name = $"smiley{_nextFileId}.a";
        var response = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, new TestMedia("a/a", stream))
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var slug = response.Headers.Location?.OriginalString?.SlugName();
        Assert.NotNull(slug);
        await using var stream2 = new RepeatingByteStream(2, 2);
        response = await _client.PostProtectedMultipartFormAsync(
            $"/media/{slug}/edit", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile(name, new TestMedia("a/a", stream2))
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var manage = await _client.GetWithOptionsAsync($"/media/{slug}/manage",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, manage.StatusCode);
        Assert.Contains("name=\"cb_prune\"", await manage.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken));
        var oldRevision = await _client.GetWithOptionsAsync($"/media/{slug}?revision=1",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        oldRevision.EnsureSuccessStatusCode();

        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Confirm prune".AsFormSubmitSelector(),
            new Dictionary<string, string>(), session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("prune confirmation", await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken));

        response = await _client.PostProtectedFormAsync(
            $"/media/{slug}/manage", "value=Confirm prune".AsFormSubmitSelector(),
            new Dictionary<string, string> { ["cb_prune"] = "on" }, session,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        oldRevision = await _client.GetWithOptionsAsync($"/media/{slug}?revision=1",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, oldRevision.StatusCode);
        var latest = await _client.GetWithOptionsAsync($"/media/{slug}",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        latest.EnsureSuccessStatusCode();

        await using var db = _dbFixture.CreateContext();
        var revisions = await db.MediaRevisions
            .Where(r => r.Media.Slug == slug)
            .Select(r => new { r.Location, r.RevisionNumber })
            .ToListAsync(TestContext.Current.CancellationToken);
        var kept = Assert.Single(revisions);
        Assert.Equal(2, kept.RevisionNumber);
        var journal = await db.InflightBlobs.AsNoTracking()
            .Where(b => b.Location != kept.Location)
            .Select(b => new { b.Location, b.State })
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Contains(journal, b => b.State == CsSsg.Src.Db.InflightBlobState.PendingDelete);
    }

    #region Mixed revision types

    [MemberData(nameof(LibApiTests.RevisionSequencePermutations), MemberType = typeof(LibApiTests))]
    [Theory]
    public async Task TestCreatePost_ThenPerformMixedOperationsToGetPolymorphicRevisionHistory(
        IList<LibApiTests.RevisionType> revisionSequence)
    {
        var baseContext = new Post.ApiTests.RevisionMakerContextForWebApitest(_logger, _client);
        LibApiTests.RevisionType[] seq = [default, ..revisionSequence];

        await LibApiTests.PolymorphicRevisionHistoryWorker(baseContext, CreateNextUser, MakeMediaRevision, seq,
            FetchMediaRevisionMetadata, null);
        return;

        async Task<(string, LibApiTests.IRevisionMakerUserSession)> CreateNextUser(LibApiTests.IRevisionMakerContext ctx)
        {
            var (email, cookie) = await _nextSignedUpUserAsync();
            var userSession = new Post.ApiTests.RevisionMakerHtmlApitestUserContext(cookie);
            return (email.Email, userSession);
        }

        static async Task<IRevision> MakeMediaRevision(LibApiTests.RevisionMakerSession sess,
            LibApiTests.RevisionType revT, int revIdx)
        {
            var (logger, client) = (Post.ApiTests.RevisionMakerContextForWebApitest)sess.Context;
            var uSess = (Post.ApiTests.RevisionMakerHtmlApitestUserContext)sess.UserSession;
            var cookie = uSess.Cookie;
            var userEmail = sess.UserEmail;
            var slugRef = sess.SlugRef;

            if (revIdx == 0)
            {
                logger.LogInformation("Create media");
                await using var stream = new RepeatingByteStream(1, 1);
                var file = new TestMedia("a/a", stream);
                var name = $"smiley{_nextFileId}.a";
                var response = await client.PostProtectedMultipartFormAsync(
                    "/media/-new", "name=submitButton".AsFormSubmitSelector(),
                    new Dictionary<string, IMultipartEntry>
                    {
                        ["upload"] = new MultipartFile(name, file)
                    }, cookie, token: TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                var fetchUrl = response.Headers.Location?.OriginalString;
                var slugName = fetchUrl?.SlugName();
                Assert.NotNull(slugName);
                slugRef.Value = slugName;

                return new Revision
                {
                    AuthorHandle = userEmail,
                    Number = 1
                };
            }

            var slug = slugRef.AssertedValue(string.IsNullOrEmpty, invert: true);
            switch (revT)
            {
                case LibApiTests.RevisionType.Content:
                {
                    logger.LogInformation("Update");
                    await using var stream2 = new RepeatingByteStream(2, 2);
                    var file = new TestMedia("a/a", stream2);
                    var response = await client.PostProtectedMultipartFormAsync(
                        $"/media/{slug}/edit", "name=submitButton".AsFormSubmitSelector(),
                        new Dictionary<string, IMultipartEntry>
                        {
                            ["upload"] = new MultipartFile("--unused--", file)
                        }, cookie, token: TestContext.Current.CancellationToken);
                    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

                    return new Revision
                    {
                        AuthorHandle = userEmail,
                        Number = revIdx + 1
                    };
                }
                case LibApiTests.RevisionType.Tag:
                {
                    logger.LogInformation("Change tags");
                    var response = await client.PostProtectedFormAsync(
                        $"/media/{slug}/manage", "value=Change tags".AsFormSubmitSelector(),
                        new Dictionary<string, string>
                        {
                            ["tags"] = string.Join(" ", $"X{revIdx+1}")
                        }, cookie, token: TestContext.Current.CancellationToken);
                    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

                    return new TagRevision
                    {
                        AuthorHandle = userEmail,
                        Number = revIdx + 1
                    };
                }
            }

            throw new ArgumentOutOfRangeException(nameof(revT), revT, "unhandled case");
        }

        static async Task<IEnumerable<IRevision>> FetchMediaRevisionMetadata(LibApiTests.RevisionMakerSession sess)
        {
            var (logger, client) = (Post.ApiTests.RevisionMakerContextForWebApitest)sess.Context;
            var uSess = (Post.ApiTests.RevisionMakerHtmlApitestUserContext)sess.UserSession;
            var cookie = uSess.Cookie;
            var slug = sess.SlugRef.Value;

            logger.LogInformation("Fetch stats");
            var response = await client.GetWithOptionsAsync($"/media/{slug}/manage",
                new GetOptions { Cookie = cookie }, token: TestContext.Current.CancellationToken);
            var html = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(
                TestContext.Current.CancellationToken));

            var revNodes = html.DocumentNode.SelectNodes("//tr[contains(@class, 'revision-row')]");

            var revisions = revNodes
                ?.Select(IRevision (node) =>
                {
                    var revNumNode = node.SelectSingleNode(".//td[contains(@class, 'revision-number')]")
                                     ?? throw new InvalidOperationException(
                                         "unexpected: no match for td.revision-number");
                    var revComNode = node.SelectSingleNode(".//td[contains(@class, 'revision-common')]")
                                     ?? throw new InvalidOperationException(
                                         "unexpected: no match for td.revision-common");
                    var entryNode = node.SelectSingleNode(".//div[contains(@class, 'revision-entry')]")
                                    ?? throw new InvalidOperationException(
                                        "unexpected: no match for div.revision-entry");
                    var classes = entryNode.Attributes["class"]?.Value?.Split(' ') ?? [];
                    var revNum = int.Parse(revNumNode.InnerText);
                    var comText = revComNode.InnerText;
                    var author = Regex.Match(comText, @"Author: (.*)\s*$").Groups[1].Value;
                    var isTagEntry = classes.Contains("tag-revision");
                    var isContentEntry = classes.Contains("content-revision");
                    if (!(isTagEntry ^ isContentEntry))
                        throw new InvalidOperationException("invalid: both or neither of: media tag");
                    if (isTagEntry)
                    {
                        // we don't save the deleted and added values when creating the expected revision so don't
                        // bother listifying and just do count to verify there's at least one element in the tag delta
                        var nDeleted = entryNode.SelectNodes(".//div[contains(@class, 'deleted-tags-container')]//span")
                            ?.Select(dn => dn.InnerText)
                            .Count() ?? 0;
                        var nAdded = entryNode.SelectNodes(".//div[contains(@class, 'added-tags-container')]//span")
                            ?.Select(dn => dn.InnerText)
                            .Count() ?? 0;
                        if (nDeleted + nAdded == 0)
                            throw new InvalidOperationException("unexpected: no deleted or added tag nodes detected");
                        return new TagRevision
                        {
                            AuthorHandle = author,
                            Number = revNum,
                        };
                    }

                    // likewise here we don't check for content-length
                    return new Revision
                    {
                        AuthorHandle = author,
                        Number = revNum,
                    };
                }).ToList() ?? [];

            return revisions;
        }
    }

    #endregion
}

internal static class MediaSupport
{
    extension(string? s)
    {
        public string? SlugName()
        {
            if (s == null) return null;
            var components = s.Split('/');
            Assert.Equal(3, components.Length);
            Assert.Equal("media", components[1]);
            return components[2];
        }
    }
}