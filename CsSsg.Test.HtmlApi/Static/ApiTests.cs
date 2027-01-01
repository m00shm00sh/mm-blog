using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

using CsSsg.Src.User;

using CsSsg.Test.Fixtures;
using CsSsg.Test.HtmlApi.Fixture;
using CsSsg.Test.HtmlApi.Http;
using CsSsg.Test.StreamSupport;
using static CsSsg.Test.HtmlApi.Http.RequestUtils;

namespace CsSsg.Test.HtmlApi.Static;

public class ApiTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>,
    IClassFixture<GarageFixture>
{
    private readonly ILogger<ApiTests> _logger;
    private readonly HttpClient _client;
    private readonly PostgresFixture _dbFixture;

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

    private Task<(Request User, string Session)> _signupAsync()
        => StaticTestSupport.SignupAsync(_client);

    private Task<(Request User, string Session)> _signupAdminAsync(bool tinyUploadLimit = false)
        => StaticTestSupport.SignupAdminAsync(_client, _dbFixture, tinyUploadLimit);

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
        Assert.Equal("AAAA"u8.ToArray(),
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
    [Fact]
    public async Task TestStatic_AdminUpdateRenameAndDelete()
    {
        var (_, session) = await _signupAdminAsync();
        await using var stream = new RepeatingByteStream(65, 2);
        var file = new TestMedia("text/css", stream);
        var uploadResponse = await _client.PostProtectedMultipartFormAsync(
            "/static/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("asset.css", file)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, uploadResponse.StatusCode);

        await using var replacement = new RepeatingByteStream(66, 2);
        var editResponse = await _client.PostProtectedMultipartFormAsync(
            "/static/asset.css/edit", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("asset.css", new TestMedia("text/css", replacement))
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, editResponse.StatusCode);

        var latest = await _client.GetAsync("/static/asset.css", TestContext.Current.CancellationToken);
        latest.EnsureSuccessStatusCode();
        Assert.Equal("BB"u8.ToArray(),
            await latest.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        var oldRevision = await _client.GetAsync("/static/asset.css?revision=1",
            TestContext.Current.CancellationToken);
        oldRevision.EnsureSuccessStatusCode();
        Assert.Equal("AA"u8.ToArray(),
            await oldRevision.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));

        var renameResponse = await _client.PostProtectedFormAsync(
            "/static/asset.css/manage", "value=Rename".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["newname"] = "style.css"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, renameResponse.StatusCode);
        Assert.Equal("/static/style.css", renameResponse.Headers.Location?.OriginalString);
        var oldSlug = await _client.GetAsync("/static/asset.css", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, oldSlug.StatusCode);

        var deleteResponse = await _client.PostProtectedFormAsync(
            "/static/style.css/manage", "value=Confirm delete".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["cb_delete"] = "on"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, deleteResponse.StatusCode);
        var deleted = await _client.GetAsync("/static/style.css", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
    }
    [Fact]
    public async Task TestStatic_NonAdminForbiddenAndMissingAdminPages404()
    {
        var (_, adminSession) = await _signupAdminAsync();
        await using var stream = new RepeatingByteStream(65, 1);
        var uploadResponse = await _client.PostProtectedMultipartFormAsync(
            "/static/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("protected.css", new TestMedia("text/css", stream))
            }, adminSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, uploadResponse.StatusCode);

        var (_, normalSession) = await _signupAsync();
        var list = await _client.GetWithOptionsAsync("/static",
            new GetOptions { Cookie = normalSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        var edit = await _client.GetWithOptionsAsync("/static/protected.css/edit",
            new GetOptions { Cookie = normalSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, edit.StatusCode);
        var manage = await _client.GetWithOptionsAsync("/static/protected.css/manage",
            new GetOptions { Cookie = normalSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, manage.StatusCode);

        await using var normalMediaStream = new RepeatingByteStream(67, 1);
        var normalMediaCreate = await _client.PostProtectedMultipartFormAsync(
            "/media/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("normal.png",
                    new TestMedia("image/png", normalMediaStream))
            }, normalSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, normalMediaCreate.StatusCode);
        var normalMediaUrl = normalMediaCreate.Headers.Location!.OriginalString;
        var normalManageResponses = await _client.GetWithOptionsAsync($"{normalMediaUrl}/manage",
            new GetOptions { Cookie = normalSession }, token: TestContext.Current.CancellationToken);
        var (normalManageDoc, normalManageAntiforgery) =
            await normalManageResponses.ParseAntiforgeryForm(token: TestContext.Current.CancellationToken);

        var formResponse = await _client.GetWithOptionsAsync("/media/-new",
            new GetOptions { Cookie = normalSession }, token: TestContext.Current.CancellationToken);
        var (formDoc, antiforgery) = await formResponse.ParseAntiforgeryForm(
            token: TestContext.Current.CancellationToken);
        await using var updateStream = new RepeatingByteStream(66, 1);
        var update = await _client.PostProtectedMultipartFormAsync(formDoc, antiforgery,
            "/static/protected.css", new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("protected.css",
                    new TestMedia("text/css", updateStream))
            }, normalSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, update.StatusCode);
        await using var normalCreateStream = new RepeatingByteStream(68, 1);
        var normalCreate = await _client.PostProtectedMultipartFormAsync(formDoc, antiforgery,
            "/static", new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("forbidden.css",
                    new TestMedia("text/css", normalCreateStream))
            }, normalSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, normalCreate.StatusCode);
        var rename = await _client.PostProtectedFormAsync(normalManageDoc, normalManageAntiforgery,
            "/static/protected.css/rename", new Dictionary<string, string>
            {
                ["newname"] = "renamed.css"
            }, normalSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, rename.StatusCode);
        var delete = await _client.PostProtectedFormAsync(normalManageDoc, normalManageAntiforgery,
            "/static/protected.css/delete", new Dictionary<string, string>
            {
                ["cb_delete"] = "on"
            }, normalSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        var prune = await _client.PostProtectedFormAsync(normalManageDoc, normalManageAntiforgery,
            "/static/protected.css/prune", new Dictionary<string, string>
            {
                ["cb_prune"] = "on"
            }, normalSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, prune.StatusCode);

        var missingEdit = await _client.GetWithOptionsAsync("/static/missing.css/edit",
            new GetOptions { Cookie = adminSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missingEdit.StatusCode);
        var missingManage = await _client.GetWithOptionsAsync("/static/missing.css/manage",
            new GetOptions { Cookie = adminSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missingManage.StatusCode);
        var missingPublic = await _client.GetAsync("/static/missing.css",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missingPublic.StatusCode);

        var adminCreatePage = await _client.GetWithOptionsAsync("/static/-new",
            new GetOptions { Cookie = adminSession }, token: TestContext.Current.CancellationToken);
        var (adminFormDoc, adminAntiforgery) = await adminCreatePage.ParseAntiforgeryForm(
            token: TestContext.Current.CancellationToken);
        await using var missingUpdateStream = new RepeatingByteStream(69, 1);
        var missingUpdate = await _client.PostProtectedMultipartFormAsync(adminFormDoc, adminAntiforgery,
            "/static/missing.css", new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("missing.css",
                    new TestMedia("text/css", missingUpdateStream))
            }, adminSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missingUpdate.StatusCode);

        var adminManagePage = await _client.GetWithOptionsAsync("/static/protected.css/manage",
            new GetOptions { Cookie = adminSession }, token: TestContext.Current.CancellationToken);
        var (adminManageDoc, adminManageAntiforgery) = await adminManagePage.ParseAntiforgeryForm(
            token: TestContext.Current.CancellationToken);
        var missingRename = await _client.PostProtectedFormAsync(adminManageDoc, adminManageAntiforgery,
            "/static/missing.css/rename", new Dictionary<string, string>
            {
                ["newname"] = "renamed.css"
            }, adminSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missingRename.StatusCode);
        var missingDelete = await _client.PostProtectedFormAsync(adminManageDoc, adminManageAntiforgery,
            "/static/missing.css/delete", new Dictionary<string, string>
            {
                ["cb_delete"] = "on"
            }, adminSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missingDelete.StatusCode);
        var missingPrune = await _client.PostProtectedFormAsync(adminManageDoc, adminManageAntiforgery,
            "/static/missing.css/prune", new Dictionary<string, string>
            {
                ["cb_prune"] = "on"
            }, adminSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missingPrune.StatusCode);
    }

    [Fact]
    public async Task TestStatic_PruneRevisions()
    {
        var (_, session) = await _signupAdminAsync();
        await using var stream = new RepeatingByteStream(65, 2);
        var uploadResponse = await _client.PostProtectedMultipartFormAsync(
            "/static/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("prune.css", new TestMedia("text/css", stream))
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, uploadResponse.StatusCode);
        await using var replacement = new RepeatingByteStream(66, 2);
        var editResponse = await _client.PostProtectedMultipartFormAsync(
            "/static/prune.css/edit", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("prune.css", new TestMedia("text/css", replacement))
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, editResponse.StatusCode);

        var manage = await _client.GetWithOptionsAsync("/static/prune.css/manage",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, manage.StatusCode);
        Assert.Contains("name=\"cb_prune\"", await manage.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken));
        var oldRevision = await _client.GetAsync("/static/prune.css?revision=1",
            TestContext.Current.CancellationToken);
        oldRevision.EnsureSuccessStatusCode();

        var missingConfirm = await _client.PostProtectedFormAsync(
            "/static/prune.css/manage", "value=Confirm prune".AsFormSubmitSelector(),
            new Dictionary<string, string>(), session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingConfirm.StatusCode);
        Assert.Contains("prune confirmation", await missingConfirm.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken));

        var response = await _client.PostProtectedFormAsync(
            "/static/prune.css/manage", "value=Confirm prune".AsFormSubmitSelector(),
            new Dictionary<string, string> { ["cb_prune"] = "on" }, session,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        oldRevision = await _client.GetAsync("/static/prune.css?revision=1",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, oldRevision.StatusCode);
        var latest = await _client.GetAsync("/static/prune.css", TestContext.Current.CancellationToken);
        latest.EnsureSuccessStatusCode();
        await using var db = _dbFixture.CreateContext();
        var kept = await db.StaticRevisions.AsNoTracking()
            .Where(r => r.Asset.Slug == "prune.css")
            .Select(r => new { r.Location, r.RevisionNumber })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, kept.RevisionNumber);
        var journal = await db.InflightBlobs.AsNoTracking()
            .Where(b => b.Location != kept.Location)
            .Select(b => new { b.Location, b.State })
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Contains(journal, b => b.State == CsSsg.Src.Db.InflightBlobState.PendingDelete);
    }

    [Fact]
    public async Task TestStatic_UploadTooLongReturnsBadRequest()
    {
        var (_, session) = await _signupAdminAsync(tinyUploadLimit: true);
        await using var tooBig = new RepeatingByteStream(65, 2);
        var createResponse = await _client.PostProtectedMultipartFormAsync(
            "/static/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("tiny.css", new TestMedia("text/css", tooBig))
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, createResponse.StatusCode);

        await using var allowed = new RepeatingByteStream(65, 1);
        var createOk = await _client.PostProtectedMultipartFormAsync(
            "/static/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("tiny.css", new TestMedia("text/css", allowed))
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, createOk.StatusCode);

        await using var tooBigEdit = new RepeatingByteStream(66, 2);
        var editResponse = await _client.PostProtectedMultipartFormAsync(
            "/static/tiny.css/edit", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, IMultipartEntry>
            {
                ["upload"] = new MultipartFile("tiny.css", new TestMedia("text/css", tooBigEdit))
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, editResponse.StatusCode);
    }
}
