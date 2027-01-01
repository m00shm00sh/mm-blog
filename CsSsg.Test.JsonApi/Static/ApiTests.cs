using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using CsSsg.Src.ApiKeys;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.Post;
using CsSsg.Src.Static;
using CsSsg.Src.User;

using CsSsg.Test.Fixtures;
using CsSsg.Test.JsonApi.Fixture;
using CsSsg.Test.JsonApi.Http;
using static CsSsg.Test.JsonApi.Http.RequestUtils;
using static CsSsg.Test.User.AdminRoleTestSupport;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;

using CsSsg.Test.StreamSupport;

namespace CsSsg.Test.JsonApi.Static;

public class ApiTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture, GarageFixture garageFixture,
    ITestOutputHelper outputHelper)
    : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>, IClassFixture<GarageFixture>
{
    private readonly HttpClient _client = new WebAppFactory(outputHelper, fixture, hashingFixture, garageFixture)
        .CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });

    private static int _userCounter;

    private static Request NextDetails()
    {
        var next = Interlocked.Increment(ref _userCounter);
        return new Request($"{next:00}@test!json!static", $"teststatic{next}");
    }

    private async Task<(Request Details, string Bearer)> SignupAsync(bool adminContent)
    {
        var details = NextDetails();
        var signup = await _client.ApiPostJsonAsync("/auth/signup", details,
            token: TestContext.Current.CancellationToken);
        signup.EnsureSuccessStatusCode();
        if (adminContent)
        {
            await using var db = fixture.CreateContext();
            await GrantRoleAsync(db, details.Email, (RoleNamespace.Special, TAG_ADMIN_CONTENT),
                TestContext.Current.CancellationToken);
        }

        var login = await _client.ApiPostJsonAsync("/auth/login", details,
            token: TestContext.Current.CancellationToken);
        login.EnsureSuccessStatusCode();
        var body = await login.ReadAsJsonAsync<LoginResponse>(TestContext.Current.CancellationToken);
        return (details, body.Token);
    }

    private async Task<string> CreateKeyAsync(string bearer, params string[] permits)
    {
        var response = await _client.ApiPostJsonWithBearerAsync("/user/api-keys", bearer,
            new CreateApiKeyRequest("static-test", Permits:
                [.. permits.Select(permit => new ApiKeyPermitInput(permit))]),
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.ReadAsJsonAsync<CreatedApiKey>(TestContext.Current.CancellationToken);
        return created!.Token;
    }

    private async Task<HttpResponseMessage> SendApiKeyJsonAsync(HttpMethod method, string path, string apiKey,
        object? body = null)
    {
        var request = new HttpRequestMessage(method, "/api/v1" + path);
        request.Headers.Add("X-Api-Key", apiKey);
        if (body is not null)
            request.Content = JsonContent.Create(body, mediaType: null, JSON_OPTIONS);
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private async Task<HttpResponseMessage> UploadStaticAsync(HttpMethod method, string path, string apiKey,
        string filename, string contentType, byte[] data)
    {
        var request = new HttpRequestMessage(method, "/api/v1" + path);
        request.Headers.Add("X-Api-Key", apiKey);
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        {
            FileNameStar = filename
        };
        request.Content = content;
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private async Task<HttpResponseMessage> BulkUploadAsync(string action, string apiKey,
        params (string Id, string Slug, string Filename, string ContentType, byte[] Data)[] items)
    {
        var manifest = new BulkRequest<BulkStaticManifestItem>
        {
            Items = [.. items.Select(item => new BulkStaticManifestItem(item.Id,
                new BulkTarget(Slug: item.Slug)))]
        };
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(JsonSerializer.Serialize(manifest, JSON_OPTIONS), Encoding.UTF8,
            "application/json"), "manifest");
        foreach (var item in items)
        {
            var file = new ByteArrayContent(item.Data);
            file.Headers.ContentType = new MediaTypeHeaderValue(item.ContentType);
            form.Add(file, item.Id, item.Filename);
        }

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/bulk/static/" + action)
        {
            Content = form
        };
        request.Headers.Add("X-Api-Key", apiKey);
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static JsonElement DataOf(BulkResultEntry result)
        => JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(result.Data));

    [Fact]
    public async Task TestStaticSingle_UploadListStatsUpdateRenameDelete()
    {
        var (_, bearer) = await SignupAsync(adminContent: true);
        var key = await CreateKeyAsync(bearer, "static-uploads", "static-writes", "view-static",
            "view-static-history", "view-static-objects");

        byte[] red = [.. "body{color:red}"u8];
        var create = await UploadStaticAsync(HttpMethod.Post, "/static", key, "index.css", "text/css", red);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.ReadAsJsonAsync<StaticUploadResult>(TestContext.Current.CancellationToken);
        Assert.Equal(new StaticUploadResult("index.css", true), created);

        var fetch = await _client.GetAsync("/api/v1/static/index.css", TestContext.Current.CancellationToken);
        fetch.EnsureSuccessStatusCode();
        Assert.Equal("text/css", fetch.Content.Headers.ContentType?.MediaType);
        Assert.Equal(red,
            await fetch.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));

        var listingResponse = await SendApiKeyJsonAsync(HttpMethod.Get, "/static", key);
        listingResponse.EnsureSuccessStatusCode();
        var listingJson = await listingResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("index.css", listingJson);

        var statsResponse = await SendApiKeyJsonAsync(HttpMethod.Get, "/static/index.css/stats", key);
        statsResponse.EnsureSuccessStatusCode();
        var statsJson = await statsResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"revision_count\":1", statsJson);
        Assert.Contains("text/css", statsJson);

        var overwrite = await UploadStaticAsync(HttpMethod.Post, "/static", key, "index.css", "text/css",
            [.. "body{color:blue}"u8]);
        Assert.Equal(HttpStatusCode.OK, overwrite.StatusCode);
        var overwritten = await overwrite.ReadAsJsonAsync<StaticUploadResult>(
            TestContext.Current.CancellationToken);
        Assert.Equal(new StaticUploadResult("index.css", false), overwritten);

        byte[] green = [.. "body{color:green}"u8];
        var update = await UploadStaticAsync(HttpMethod.Put, "/static/index.css", key, "ignored.css",
            "text/css", green);
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);

        var rev1 = await _client.GetAsync("/api/v1/static/index.css?revision=1",
            TestContext.Current.CancellationToken);
        Assert.Equal(red,
            await rev1.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        var latest = await _client.GetAsync("/api/v1/static/index.css",
            TestContext.Current.CancellationToken);
        Assert.Equal(green,
            await latest.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));

        var rename = await SendApiKeyJsonAsync(HttpMethod.Post, "/static/index.css/rename", key,
            new IManageCommand.Rename("style.css"));
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        var renameJson = await rename.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("style.css", renameJson);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.GetAsync("/api/v1/static/index.css", TestContext.Current.CancellationToken)).StatusCode);
        var renamedFetch = await _client.GetAsync("/api/v1/static/style.css",
            TestContext.Current.CancellationToken);
        renamedFetch.EnsureSuccessStatusCode();

        var other = await UploadStaticAsync(HttpMethod.Post, "/static", key, "other.css", "text/css",
            [.. "other"u8]);
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
        var conflict = await SendApiKeyJsonAsync(HttpMethod.Post, "/static/style.css/rename", key,
            new IManageCommand.Rename("other.css"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        var delete = await SendApiKeyJsonAsync(HttpMethod.Delete, "/static/other.css", key);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.GetAsync("/api/v1/static/other.css", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendApiKeyJsonAsync(HttpMethod.Delete, "/static/other.css", key)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendApiKeyJsonAsync(HttpMethod.Get, "/static/other.css/stats", key)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendApiKeyJsonAsync(HttpMethod.Post, "/static/missing.css/rename", key,
                new IManageCommand.Rename("new.css"))).StatusCode);
    }

    [Fact]
    public async Task TestStaticSingle_RequiresAdminRoleAndPermits()
    {
        var (_, adminBearer) = await SignupAsync(adminContent: true);
        var (_, userBearer) = await SignupAsync(adminContent: false);

        var wrongPermitKey = await CreateKeyAsync(adminBearer, "view-static");
        var upload = await UploadStaticAsync(HttpMethod.Post, "/static", wrongPermitKey, "a.css", "text/css",
            [.. "a"u8]);
        Assert.Equal(HttpStatusCode.Forbidden, upload.StatusCode);

        var adminViaJwt = await _client.ApiPostFileWithBearerAsync("/static", adminBearer, "jwt.css",
            new TestMedia("text/css", new MemoryStream([.. "jwt"u8])),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, adminViaJwt.StatusCode);

        var nonAdminKey = await CreateKeyAsync(userBearer, "static-uploads", "view-static");
        var nonAdminUpload = await UploadStaticAsync(HttpMethod.Post, "/static", nonAdminKey, "b.css",
            "text/css", [.. "b"u8]);
        Assert.Equal(HttpStatusCode.Forbidden, nonAdminUpload.StatusCode);
        var nonAdminList = await SendApiKeyJsonAsync(HttpMethod.Get, "/static", nonAdminKey);
        Assert.Equal(HttpStatusCode.Forbidden, nonAdminList.StatusCode);

        var adminList = await SendApiKeyJsonAsync(HttpMethod.Get, "/static", wrongPermitKey);
        Assert.Equal(HttpStatusCode.OK, adminList.StatusCode);

        var uploadKey = await CreateKeyAsync(adminBearer, "static-uploads");
        var noDisposition = new HttpRequestMessage(HttpMethod.Post, "/api/v1/static")
        {
            Content = new ByteArrayContent([.. "x"u8])
            {
                Headers = { ContentType = new MediaTypeHeaderValue("text/css") }
            }
        };
        noDisposition.Headers.Add("X-Api-Key", uploadKey);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.SendAsync(noDisposition, TestContext.Current.CancellationToken)).StatusCode);
        var noContentType = new HttpRequestMessage(HttpMethod.Post, "/api/v1/static")
        {
            Content = new ByteArrayContent([.. "x"u8])
            {
                Headers = { ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "x.css" } }
            }
        };
        noContentType.Headers.Add("X-Api-Key", uploadKey);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.SendAsync(noContentType, TestContext.Current.CancellationToken)).StatusCode);
        var missingUpdate = new HttpRequestMessage(HttpMethod.Put, "/api/v1/static/missing.css")
        {
            Content = new ByteArrayContent([.. "x"u8])
            {
                Headers = { ContentType = new MediaTypeHeaderValue("text/css") }
            }
        };
        missingUpdate.Headers.Add("X-Api-Key", uploadKey);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.SendAsync(missingUpdate, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task TestStaticBulk_UpsertFetchListRenameConflictDelete()
    {
        var (_, bearer) = await SignupAsync(adminContent: true);
        var key = await CreateKeyAsync(bearer, "static-uploads", "static-writes", "view-static",
            "view-static-history", "view-static-objects");

        var upload = await BulkUploadAsync("upsert", key,
            ("one", "a.css", "a.css", "text/css", [.. "a1"u8]),
            ("two", "b.js", "b.js", "application/javascript", [.. "b1"u8]));
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var uploadBody = await upload.ReadAsJsonAsync<BulkResponse>(TestContext.Current.CancellationToken);
        Assert.Equal(2, uploadBody!.Summary.Succeeded);
        Assert.All(uploadBody.Results, result => Assert.Equal(StatusCodes.Status201Created, result.Status));
        Assert.Equal("a.css", DataOf(uploadBody.Results[0]).GetProperty("slug").GetString());
        Assert.True(DataOf(uploadBody.Results[0]).GetProperty("created").GetBoolean());

        var overwrite = await BulkUploadAsync("upsert", key,
            ("one", "a.css", "a.css", "text/css", [.. "a2"u8]));
        var overwriteBody = await overwrite.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var overwriteResult = Assert.Single(overwriteBody!.Results);
        Assert.Equal(StatusCodes.Status200OK, overwriteResult.Status);
        Assert.False(DataOf(overwriteResult).GetProperty("created").GetBoolean());

        var update = await BulkUploadAsync("update", key,
            ("one", "a.css", "a.css", "text/css", [.. "a3"u8]));
        var updateBody = await update.ReadAsJsonAsync<BulkResponse>(TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status204NoContent, Assert.Single(updateBody!.Results).Status);

        var fetchRequest = new BulkRequest<BulkItem<BulkStaticFetchInput?>>
        {
            Items =
            [
                new BulkItem<BulkStaticFetchInput?>("meta", new BulkTarget(Slug: "a.css"),
                    new BulkStaticFetchInput(IncludeContent: false, IncludeRevisions: true)),
                new BulkItem<BulkStaticFetchInput?>("body", new BulkTarget(Slug: "a.css", Revision: 1),
                    new BulkStaticFetchInput(IncludeContent: true))
            ]
        };
        var metadataResponse = await SendApiKeyJsonAsync(HttpMethod.Post, "/bulk/static/fetch", key,
            new BulkRequest<BulkItem<BulkStaticFetchInput?>>
            {
                Items = [fetchRequest.Items![0]]
            });
        metadataResponse.EnsureSuccessStatusCode();
        var metadataBody = await metadataResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var metadataResult = Assert.Single(metadataBody!.Results);
        Assert.Equal(StatusCodes.Status200OK, metadataResult.Status);
        Assert.Equal(3, DataOf(metadataResult).GetProperty("revision_count").GetInt32());
        Assert.Equal(3, DataOf(metadataResult).GetProperty("revisions").GetArrayLength());

        var contentResponse = await SendApiKeyJsonAsync(HttpMethod.Post, "/bulk/static/fetch", key,
            new BulkRequest<BulkItem<BulkStaticFetchInput?>>
            {
                Items = [fetchRequest.Items![1]]
            });
        contentResponse.EnsureSuccessStatusCode();
        Assert.StartsWith("multipart/mixed", contentResponse.Content.Headers.ContentType?.MediaType,
            StringComparison.Ordinal);
        var multipartBody = await contentResponse.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken);
        Assert.Contains("a1", multipartBody);
        Assert.Contains("Content-ID: <body>", multipartBody);
        var contentRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/bulk/static/fetch")
        {
            Content = JsonContent.Create(new BulkRequest<BulkItem<BulkStaticFetchInput?>>
            {
                Items = [fetchRequest.Items[1]]
            }, mediaType: null, JSON_OPTIONS)
        };
        contentRequest.Headers.Add("X-Api-Key", key);
        contentRequest.Headers.Accept.ParseAdd("application/json");
        Assert.Equal(HttpStatusCode.NotAcceptable,
            (await _client.SendAsync(contentRequest, TestContext.Current.CancellationToken)).StatusCode);
        var updateMissing = await BulkUploadAsync("update", key,
            ("one", "missing.css", "missing.css", "text/css", [.. "x"u8]));
        var updateMissingBody = await updateMissing.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.Single(updateMissingBody!.Results).Status);

        var listResponse = await SendApiKeyJsonAsync(HttpMethod.Post, "/bulk/static/list", key,
            new BulkRequest<BulkItem<BulkStaticListInput?>>
            {
                Items = [new BulkItem<BulkStaticListInput?>("list", Input: new BulkStaticListInput(Limit: 10))]
            });
        listResponse.EnsureSuccessStatusCode();
        var listBody = await listResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status200OK, Assert.Single(listBody!.Results).Status);
        var listedSlugs = DataOf(listBody.Results[0]).EnumerateArray()
            .Select(item => item.GetProperty("slug").GetString())
            .ToList();
        Assert.Contains("a.css", listedSlugs);
        Assert.Contains("b.js", listedSlugs);

        var rename = await SendApiKeyJsonAsync(HttpMethod.Post, "/bulk/static/rename", key,
            new BulkRequest<BulkItem<IManageCommand.Rename>>
            {
                Items =
                [
                    new BulkItem<IManageCommand.Rename>("rename", new BulkTarget(Slug: "a.css"),
                        new IManageCommand.Rename("c.css")),
                    new BulkItem<IManageCommand.Rename>("conflict", new BulkTarget(Slug: "b.js"),
                        new IManageCommand.Rename("c.css"))
                ]
            });
        rename.EnsureSuccessStatusCode();
        var renameBody = await rename.ReadAsJsonAsync<BulkResponse>(TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status200OK, renameBody!.Results[0].Status);
        Assert.Equal("c.css", DataOf(renameBody.Results[0]).GetProperty("slug").GetString());
        Assert.Equal(StatusCodes.Status409Conflict, renameBody.Results[1].Status);
        Assert.Equal("conflict", renameBody.Results[1].Error?.Code);

        var delete = await SendApiKeyJsonAsync(HttpMethod.Post, "/bulk/static/delete", key,
            new BulkRequest<BulkItem<JsonElement?>>
            {
                Items = [new BulkItem<JsonElement?>("del", new BulkTarget(Slug: "c.css"))]
            });
        delete.EnsureSuccessStatusCode();
        var deleteBody = await delete.ReadAsJsonAsync<BulkResponse>(TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status204NoContent, Assert.Single(deleteBody!.Results).Status);
    }

    [Fact]
    public async Task TestStaticBulk_EnvelopeValidationAndAdminRequirement()
    {
        var (_, bearer) = await SignupAsync(adminContent: true);
        var key = await CreateKeyAsync(bearer, "static-uploads", "view-static");
        var (_, userBearer) = await SignupAsync(adminContent: false);
        var userKey = await CreateKeyAsync(userBearer, "static-uploads", "view-static");

        var wrongType = await SendApiKeyJsonAsync(HttpMethod.Post, "/bulk/static/upsert", key,
            new BulkRequest<BulkItem<JsonElement?>> { Items = [] });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, wrongType.StatusCode);

        var missingManifest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/bulk/static/upsert")
        {
            Content = new MultipartFormDataContent
            {
                { new StringContent("value"), "other" }
            }
        };
        missingManifest.Headers.Add("X-Api-Key", key);
        var missingManifestResponse = await _client.SendAsync(missingManifest,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingManifestResponse.StatusCode);

        var badManifest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/bulk/static/upsert")
        {
            Content = new MultipartFormDataContent
            {
                { new StringContent("not-json", Encoding.UTF8, "application/json"), "manifest" }
            }
        };
        badManifest.Headers.Add("X-Api-Key", key);
        var badManifestResponse = await _client.SendAsync(badManifest,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badManifestResponse.StatusCode);

        var nonAdmin = await BulkUploadAsync("upsert", userKey,
            ("one", "denied.css", "denied.css", "text/css", [.. "x"u8]));
        Assert.Equal(HttpStatusCode.Forbidden, nonAdmin.StatusCode);

        var mismatchedForm = new MultipartFormDataContent();
        mismatchedForm.Add(new StringContent(
            JsonSerializer.Serialize(new BulkRequest<BulkStaticManifestItem>
            {
                Items = [new BulkStaticManifestItem("one", new BulkTarget(Slug: "x.css"))]
            }, JSON_OPTIONS), Encoding.UTF8, "application/json"), "manifest");
        mismatchedForm.Add(new ByteArrayContent([.. "x"u8]), "other", "x.css");
        var mismatched = new HttpRequestMessage(HttpMethod.Post, "/api/v1/bulk/static/upsert")
        {
            Content = mismatchedForm
        };
        mismatched.Headers.Add("X-Api-Key", key);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.SendAsync(mismatched, TestContext.Current.CancellationToken)).StatusCode);

        var listBody = new BulkRequest<BulkItem<BulkStaticListInput?>>
        {
            Items = [new BulkItem<BulkStaticListInput?>("bad", Input: new BulkStaticListInput(BeforeOrAt: "bad"))]
        };
        var listResponse = await SendApiKeyJsonAsync(HttpMethod.Post, "/bulk/static/list", key, listBody);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var listResult = await listResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.Single(listResult!.Results).Status);
    }

    [Fact]
    public async Task TestStatic_PruneRevisions()
    {
        var (_, bearer) = await SignupAsync(adminContent: true);
        var filename = $"prune-{Guid.NewGuid():N}.css";
        var create = await _client.ApiPostFileWithBearerAsync("/static", bearer, filename,
            new TestMedia("text/css", new MemoryStream([.. "old"u8])),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var uploaded = await create.ReadAsJsonAsync<StaticUploadResult>(TestContext.Current.CancellationToken);
        Assert.NotNull(uploaded);
        var slug = uploaded.Slug;
        var update = await _client.ApiPutFileWithBearerAsync($"/static/{slug}", bearer,
            new TestMedia("text/css", new MemoryStream([.. "new"u8])),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);
        var oldRevision = await _client.GetAsync($"/api/v1/static/{slug}?revision=1",
            TestContext.Current.CancellationToken);
        oldRevision.EnsureSuccessStatusCode();

        var (_, nonAdminBearer) = await SignupAsync(adminContent: false);
        var forbidden = await _client.ApiPostEmptyWithBearerAsync($"/static/{slug}/prune", nonAdminBearer,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var unauthorized = await _client.ApiPostEmptyWithBearerAsync($"/static/{slug}/prune", "",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var prune = await _client.ApiPostEmptyWithBearerAsync($"/static/{slug}/prune", bearer,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, prune.StatusCode);
        oldRevision = await _client.GetAsync($"/api/v1/static/{slug}?revision=1",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, oldRevision.StatusCode);
        var latest = await _client.GetAsync($"/api/v1/static/{slug}",
            TestContext.Current.CancellationToken);
        latest.EnsureSuccessStatusCode();
        var missing = await _client.ApiPostEmptyWithBearerAsync($"/static/missing-{Guid.NewGuid():N}.css/prune",
            bearer, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

}
