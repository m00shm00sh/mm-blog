using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.ApiKeys;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.Post;
using CsSsg.Src.User;

using CsSsg.Test.JsonApi.Http;
using static CsSsg.Test.JsonApi.Http.RequestUtils;
using static CsSsg.Test.User.AdminRoleTestSupport;

namespace CsSsg.Test.JsonApi.User;

public partial class ApiTests
{
    [Fact]
    public async Task TestBulkBlog_ApiKeyCreateFetchDelete()
    {
        var user = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, secret,
            ("post-content-writes", null), ("view-posts", null), ("post-metadata-writes", null));

        var createRequest = new BulkRequest<BulkItem<Contents>>
        {
            Items =
            [
                new BulkItem<Contents>("create-1", Input: new Contents("Bulk Post", "# Body"))
            ]
        };
        var createResponse = await _postBulkAsync("/bulk/blog/create", secret.Token, createRequest);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var createBody = await createResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var created = Assert.Single(createBody!.Results);
        Assert.Equal(StatusCodes.Status201Created, created.Status);
        Assert.Equal("create-1", created.Id);
        Assert.Equal(1, createBody.Summary.Succeeded);
        var slug = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(created.Data))
            .GetProperty("slug").GetString()!;

        var fetchRequest = new BulkRequest<BulkItem<BulkBlogFetchInput?>>
        {
            Items = [new BulkItem<BulkBlogFetchInput?>("fetch-1", new BulkTarget(Slug: slug),
                new BulkBlogFetchInput(IncludeRevisions: false))]
        };
        var fetchResponse = await _postBulkAsync("/bulk/blog/fetch", secret.Token, fetchRequest);
        Assert.Equal(HttpStatusCode.OK, fetchResponse.StatusCode);
        var fetchBody = await fetchResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var fetched = Assert.Single(fetchBody!.Results);
        Assert.Equal(StatusCodes.Status200OK, fetched.Status);
        var content = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(fetched.Data));
        Assert.Equal("Bulk Post", content.GetProperty("title").GetString());
        Assert.Equal("# Body", content.GetProperty("body").GetString());

        var deleteRequest = new BulkRequest<BulkItem<JsonElement?>>
        {
            Items = [new BulkItem<JsonElement?>("delete-1", new BulkTarget(Slug: slug))]
        };
        var deleteResponse = await _postBulkAsync("/bulk/blog/delete", secret.Token, deleteRequest);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        var deleteBody = await deleteResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status204NoContent, Assert.Single(deleteBody!.Results).Status);

        var missingResponse = await _postBulkAsync("/bulk/blog/fetch", secret.Token, fetchRequest);
        var missingBody = await missingResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var missing = Assert.Single(missingBody!.Results);
        Assert.Equal(StatusCodes.Status404NotFound, missing.Status);
        Assert.Equal("not_found", missing.Error!.Code);
    }

    [Fact]
    public async Task TestBulkMedia_ApiKeyCreateFetchDelete()
    {
        var user = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, secret,
            ("media-uploads", null), ("view-media-objects", null), ("media-writes", null));

        var manifest = JsonSerializer.Serialize(new BulkRequest<BulkMediaManifestItem>
        {
            Items = [new BulkMediaManifestItem("file-1")]
        }, JSON_OPTIONS);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(manifest, Encoding.UTF8, "application/json"), "manifest");
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        form.Add(file, "file-1", "hello.txt");
        var createRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/bulk/media/create")
        {
            Content = form
        };
        createRequest.Headers.Add("X-Api-Key", secret.Token);
        var createResponse = await _client.SendAsync(createRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var createBody = await createResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var created = Assert.Single(createBody!.Results);
        Assert.Equal(StatusCodes.Status201Created, created.Status);
        var slug = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(created.Data))
            .GetProperty("slug").GetString()!;

        var fetchRequest = new BulkRequest<BulkItem<BulkMediaFetchInput?>>
        {
            Items =
            [
                new BulkItem<BulkMediaFetchInput?>("fetch-1", new BulkTarget(Slug: slug),
                    new BulkMediaFetchInput(IncludeContent: false, IncludeRevisions: true))
            ]
        };
        var fetchResponse = await _postBulkAsync("/bulk/media/fetch", secret.Token, fetchRequest);
        Assert.Equal(HttpStatusCode.OK, fetchResponse.StatusCode);
        var fetchBody = await fetchResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var fetched = Assert.Single(fetchBody!.Results);
        Assert.Equal(StatusCodes.Status200OK, fetched.Status);

        var deleteRequest = new BulkRequest<BulkItem<JsonElement?>>
        {
            Items = [new BulkItem<JsonElement?>("delete-1", new BulkTarget(Slug: slug))]
        };
        var deleteResponse = await _postBulkAsync("/bulk/media/delete", secret.Token, deleteRequest);
        var deleteBody = await deleteResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status204NoContent, Assert.Single(deleteBody!.Results).Status);
    }

    [Fact]
    public async Task TestBulkBlog_ApiKeyUpdateUpsertAndMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        var owner = await _signupUserAsync();
        var other = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(owner.Details.Email, secret,
            ("post-content-writes", null), ("post-metadata-writes", null), ("view-posts", null));

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var requestedSlug = $"bulk-upsert-{suffix}";
        var create = await _postBulkAsync("/bulk/blog/upsert", secret.Token,
            new BulkRequest<BulkItem<Contents>>
            {
                Items =
                [
                    new BulkItem<Contents>("create-1",
                        new BulkTarget(Slug: requestedSlug),
                        new Contents("Bulk Post", "# Body"))
                ]
            });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = Assert.Single((await create.ReadAsJsonAsync<BulkResponse>(token))!.Results);
        Assert.Equal(StatusCodes.Status201Created, created.Status);
        var createdData = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(created.Data, JSON_OPTIONS));
        var slug = createdData.GetProperty("slug").GetString()!;
        Assert.True(createdData.GetProperty("created").GetBoolean());

        var update = await _postBulkAsync("/bulk/blog/update", secret.Token,
            new BulkRequest<BulkItem<Contents>>
            {
                Items =
                [
                    new BulkItem<Contents>("update-1", new BulkTarget(Slug: slug),
                        new Contents("Bulk Updated", "# Updated"))
                ]
            });
        var updated = Assert.Single((await update.ReadAsJsonAsync<BulkResponse>(token))!.Results);
        Assert.Equal(StatusCodes.Status204NoContent, updated.Status);

        var upsertExisting = await _postBulkAsync("/bulk/blog/upsert", secret.Token,
            new BulkRequest<BulkItem<Contents>>
            {
                Items =
                [
                    new BulkItem<Contents>("upsert-1", new BulkTarget(Slug: slug),
                        new Contents("Bulk Upserted", "# Upserted"))
                ]
            });
        var upserted = Assert.Single(
            (await upsertExisting.ReadAsJsonAsync<BulkResponse>(token))!.Results);
        Assert.Equal(StatusCodes.Status200OK, upserted.Status);
        var upsertedData = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(upserted.Data, JSON_OPTIONS));
        Assert.False(upsertedData.GetProperty("created").GetBoolean());

        var rename = await _postBulkAsync("/bulk/blog/rename", secret.Token,
            new BulkRequest<BulkItem<IManageCommand.Rename>>
            {
                Items =
                [
                    new BulkItem<IManageCommand.Rename>("rename-1", new BulkTarget(Slug: slug),
                        new IManageCommand.Rename($"Bulk Renamed {suffix}"))
                ]
            });
        var renamed = Assert.Single((await rename.ReadAsJsonAsync<BulkResponse>(token))!.Results);
        Assert.Equal(StatusCodes.Status200OK, renamed.Status);
        var renamedSlug = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(renamed.Data, JSON_OPTIONS)).GetProperty("slug").GetString()!;

        var tags = await _postBulkAsync("/bulk/blog/tags", secret.Token,
            new BulkRequest<BulkItem<IManageCommand.SetTags>>
            {
                Items =
                [
                    new BulkItem<IManageCommand.SetTags>("tags-1", new BulkTarget(Slug: renamedSlug),
                        new IManageCommand.SetTags(new IManageCommand.PostTags
                        {
                            Visibility = IManageCommand.PostVisibility.Public
                        }))
                ]
            });
        Assert.Equal(StatusCodes.Status204NoContent,
            Assert.Single((await tags.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        var changeAuthor = await _postBulkAsync("/bulk/blog/chauthor", secret.Token,
            new BulkRequest<BulkItem<IManageCommand.SetAuthor>>
            {
                Items =
                [
                    new BulkItem<IManageCommand.SetAuthor>("author-1",
                        new BulkTarget(Slug: renamedSlug),
                        new IManageCommand.SetAuthor(other.Details.Email))
                ]
            });
        Assert.Equal(StatusCodes.Status204NoContent,
            Assert.Single((await changeAuthor.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        var fetch = await _postBulkAsync("/bulk/blog/fetch", secret.Token,
            new BulkRequest<BulkItem<BulkBlogFetchInput?>>
            {
                Items =
                [
                    new BulkItem<BulkBlogFetchInput?>("fetch-1", new BulkTarget(Slug: renamedSlug),
                        new BulkBlogFetchInput(IncludeRevisions: true))
                ]
            });
        var fetched = Assert.Single((await fetch.ReadAsJsonAsync<BulkResponse>(token))!.Results);
        Assert.Equal(StatusCodes.Status200OK, fetched.Status);
        var fetchedData = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(fetched.Data, JSON_OPTIONS));
        Assert.True(fetchedData.GetProperty("revisions").GetArrayLength() >= 2);

        var invalid = await _postBulkAsync("/bulk/blog/update", secret.Token,
            new BulkRequest<BulkItem<Contents>>
            {
                Items =
                [
                    new BulkItem<Contents>("invalid-1", new BulkTarget(Slug: renamedSlug), null),
                    new BulkItem<Contents>("invalid-2", null, new Contents("Missing target", "# Body"))
                ]
            });
        var invalidBody = await invalid.ReadAsJsonAsync<BulkResponse>(token);
        Assert.All(invalidBody!.Results, result =>
            Assert.Equal(StatusCodes.Status400BadRequest, result.Status));
    }

    [Fact]
    public async Task TestBulkMedia_ApiKeyUpdateEnvelopeAndMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        var owner = await _signupUserAsync();
        var other = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(owner.Details.Email, secret,
            ("media-uploads", null), ("media-writes", null), ("view-media", null),
            ("view-media-objects", null));

        async Task<HttpResponseMessage> SendManifestAsync(string route, BulkRequest<BulkMediaManifestItem> manifest,
            Dictionary<string, string> files, string? contentType = "text/plain")
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(JsonSerializer.Serialize(manifest, JSON_OPTIONS), Encoding.UTF8,
                "application/json"), "manifest");
            foreach (var (partName, content) in files)
            {
                var part = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
                if (contentType is not null)
                    part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
                form.Add(part, partName, partName + ".txt");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1" + route) { Content = form };
            request.Headers.Add("X-Api-Key", secret.Token);
            return await _client.SendAsync(request, token);
        }

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var filename = $"bulk-{suffix}.txt";
        var create = await SendManifestAsync("/bulk/media/create",
            new BulkRequest<BulkMediaManifestItem>
            {
                Items = [new BulkMediaManifestItem("file-1")]
            }, new Dictionary<string, string> { ["file-1"] = "hello" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = Assert.Single((await create.ReadAsJsonAsync<BulkResponse>(token))!.Results);
        Assert.Equal(StatusCodes.Status201Created, created.Status);
        var slug = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(created.Data, JSON_OPTIONS)).GetProperty("slug").GetString()!;

        var fetchContent = await _postBulkAsync("/bulk/media/fetch", secret.Token,
            new BulkRequest<BulkItem<BulkMediaFetchInput?>>
            {
                Items =
                [
                    new BulkItem<BulkMediaFetchInput?>("fetch-1", new BulkTarget(Slug: slug),
                        new BulkMediaFetchInput(IncludeContent: true, IncludeRevisions: true))
                ]
            });
        Assert.Equal(HttpStatusCode.OK, fetchContent.StatusCode);
        Assert.Equal("multipart/mixed", fetchContent.Content.Headers.ContentType?.MediaType);
        var multipartBody = await fetchContent.Content.ReadAsStringAsync(token);
        Assert.Contains("hello", multipartBody);
        Assert.Contains("fetch-1", multipartBody);

        using (var notAcceptable = new HttpRequestMessage(HttpMethod.Post, "/api/v1/bulk/media/fetch")
               {
                   Content = JsonContent.Create(new BulkRequest<BulkItem<BulkMediaFetchInput?>>
                   {
                       Items =
                       [
                           new BulkItem<BulkMediaFetchInput?>("fetch-1", new BulkTarget(Slug: slug),
                               new BulkMediaFetchInput(IncludeContent: true))
                       ]
                   }, options: JSON_OPTIONS)
               })
        {
            notAcceptable.Headers.Add("X-Api-Key", secret.Token);
            notAcceptable.Headers.Accept.ParseAdd("application/json");
            var rejected = await _client.SendAsync(notAcceptable, token);
            Assert.Equal(HttpStatusCode.NotAcceptable, rejected.StatusCode);
        }

        var update = await SendManifestAsync("/bulk/media/update",
            new BulkRequest<BulkMediaManifestItem>
            {
                Items = [new BulkMediaManifestItem("file-2", new BulkTarget(Slug: slug))]
            }, new Dictionary<string, string> { ["file-2"] = "updated" });
        Assert.Equal(StatusCodes.Status204NoContent,
            Assert.Single((await update.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        var upsertExisting = await SendManifestAsync("/bulk/media/upsert",
            new BulkRequest<BulkMediaManifestItem>
            {
                Items = [new BulkMediaManifestItem("file-3", new BulkTarget(Slug: slug))]
            }, new Dictionary<string, string> { ["file-3"] = "upserted" });
        Assert.Equal(StatusCodes.Status200OK,
            Assert.Single((await upsertExisting.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        var upsertNew = await SendManifestAsync("/bulk/media/upsert",
            new BulkRequest<BulkMediaManifestItem>
            {
                Items =
                [
                    new BulkMediaManifestItem("file-4",
                        new BulkTarget(Slug: $"bulk-new-{suffix}.txt"))
                ]
            }, new Dictionary<string, string> { ["file-4"] = "new-file" });
        var upserted = Assert.Single(
            (await upsertNew.ReadAsJsonAsync<BulkResponse>(token))!.Results);
        Assert.Equal(StatusCodes.Status201Created, upserted.Status);

        var rename = await _postBulkAsync("/bulk/media/rename", secret.Token,
            new BulkRequest<BulkItem<IManageCommand.Rename>>
            {
                Items =
                [
                    new BulkItem<IManageCommand.Rename>("rename-1", new BulkTarget(Slug: slug),
                        new IManageCommand.Rename($"renamed-{suffix}.txt"))
                ]
            });
        var renamed = Assert.Single((await rename.ReadAsJsonAsync<BulkResponse>(token))!.Results);
        Assert.Equal(StatusCodes.Status200OK, renamed.Status);
        var renamedSlug = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(renamed.Data, JSON_OPTIONS)).GetProperty("slug").GetString()!;

        var tags = await _postBulkAsync("/bulk/media/tags", secret.Token,
            new BulkRequest<BulkItem<IManageCommand.SetTags>>
            {
                Items =
                [
                    new BulkItem<IManageCommand.SetTags>("tags-1", new BulkTarget(Slug: renamedSlug),
                        new IManageCommand.SetTags(new IManageCommand.PostTags
                        {
                            Visibility = IManageCommand.PostVisibility.Unlisted
                        }))
                ]
            });
        Assert.Equal(StatusCodes.Status204NoContent,
            Assert.Single((await tags.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        var publicTags = await _postBulkAsync("/bulk/media/tags", secret.Token,
            new BulkRequest<BulkItem<IManageCommand.SetTags>>
            {
                Items =
                [
                    new BulkItem<IManageCommand.SetTags>("tags-2", new BulkTarget(Slug: renamedSlug),
                        new IManageCommand.SetTags(new IManageCommand.PostTags
                        {
                            Visibility = IManageCommand.PostVisibility.Public
                        }))
                ]
            });
        Assert.Equal(StatusCodes.Status400BadRequest,
            Assert.Single((await publicTags.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        var list = await _postBulkAsync("/bulk/media/list", secret.Token,
            new BulkRequest<BulkItem<BulkMediaListInput?>>
            {
                Items = [new BulkItem<BulkMediaListInput?>("list-1", Input: new BulkMediaListInput())]
            });
        Assert.Equal(StatusCodes.Status200OK,
            Assert.Single((await list.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        var changeAuthor = await _postBulkAsync("/bulk/media/chauthor", secret.Token,
            new BulkRequest<BulkItem<IManageCommand.SetAuthor>>
            {
                Items =
                [
                    new BulkItem<IManageCommand.SetAuthor>("author-1",
                        new BulkTarget(Slug: renamedSlug),
                        new IManageCommand.SetAuthor(other.Details.Email))
                ]
            });
        Assert.Equal(StatusCodes.Status204NoContent,
            Assert.Single((await changeAuthor.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        var delete = await _postBulkAsync("/bulk/media/delete", secret.Token,
            new BulkRequest<BulkItem<JsonElement?>>
            {
                Items =
                [
                    new BulkItem<JsonElement?>("delete-1",
                        new BulkTarget(Slug: $"bulk-new-{suffix}.txt"))
                ]
            });
        Assert.Equal(StatusCodes.Status204NoContent,
            Assert.Single((await delete.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        using var badEnvelope = new HttpRequestMessage(HttpMethod.Post, "/api/v1/bulk/media/create")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        badEnvelope.Headers.Add("X-Api-Key", secret.Token);
        var unsupported = await _client.SendAsync(badEnvelope, token);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, unsupported.StatusCode);
    }

    [Fact]
    public async Task TestBulkUserRolesReplaceAndDelete()
    {
        var token = TestContext.Current.CancellationToken;
        var admin = await _signupUserAsync();
        admin = await _grantRoleAndReloginAsync(admin, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var target = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(admin.Details.Email, secret,
            ("admin-role-actions", null), ("user-self-writes", null), ("view-roles", null));

        var replace = await _postBulkAsync("/bulk/user/roles/replace", secret.Token,
            new BulkRequest<BulkItem<RoleAssignment[]>>
            {
                Items =
                [
                    new BulkItem<RoleAssignment[]>("roles-1", new BulkTarget(Email: target.Details.Email),
                        [new RoleAssignment("view", "public"), new RoleAssignment("special", "create-post")]),
                    new BulkItem<RoleAssignment[]>("roles-2", null, []),
                    new BulkItem<RoleAssignment[]>("roles-3", new BulkTarget(Email: target.Details.Email), null)
                ]
            });
        var replaceBody = await replace.ReadAsJsonAsync<BulkResponse>(token);
        Assert.NotNull(replaceBody);
        Assert.Equal(StatusCodes.Status204NoContent, replaceBody!.Results[0].Status);
        Assert.Equal(StatusCodes.Status400BadRequest, replaceBody.Results[1].Status);
        Assert.Equal(StatusCodes.Status400BadRequest, replaceBody.Results[2].Status);

        var list = await _postBulkAsync("/bulk/user/roles/list", secret.Token,
            new BulkRequest<BulkItem<JsonElement?>>
            {
                Items =
                [
                    new BulkItem<JsonElement?>("list-1", new BulkTarget(Email: target.Details.Email)),
                    new BulkItem<JsonElement?>("list-2", new BulkTarget())
                ]
            });
        var listBody = await list.ReadAsJsonAsync<BulkResponse>(token);
        Assert.Equal(StatusCodes.Status200OK, listBody!.Results[0].Status);
        Assert.Equal(StatusCodes.Status400BadRequest, listBody.Results[1].Status);

        var delete = await _postBulkAsync("/bulk/user/delete", secret.Token,
            new BulkRequest<BulkItem<JsonElement?>>
            {
                Items = [new BulkItem<JsonElement?>("delete-1", new BulkTarget(Email: target.Details.Email))]
            });
        Assert.Equal(StatusCodes.Status204NoContent,
            Assert.Single((await delete.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);

        var missing = await _postBulkAsync("/bulk/user/delete", secret.Token,
            new BulkRequest<BulkItem<JsonElement?>>
            {
                Items = [new BulkItem<JsonElement?>("delete-2", new BulkTarget(Email: target.Details.Email))]
            });
        Assert.Equal(StatusCodes.Status404NotFound,
            Assert.Single((await missing.ReadAsJsonAsync<BulkResponse>(token))!.Results).Status);
    }

    [Fact]
    public async Task TestBulkUserRolesList_RequiresApiKeyAndAllowsAdminPermit()
    {
        var admin = await _signupUserAsync();
        admin = await _grantRoleAndReloginAsync(admin, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var request = new BulkRequest<BulkItem<JsonElement?>>
        {
            Items = [new BulkItem<JsonElement?>("roles-1", new BulkTarget(Email: admin.Details.Email))]
        };

        var jwtResponse = await _client.ApiPostJsonWithBearerAsync("/bulk/user/roles/list", admin.Bearer,
            request, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, jwtResponse.StatusCode);

        var keyResponse = await _client.ApiPostJsonWithBearerAsync("/user/api-keys", admin.Bearer,
            new CreateApiKeyRequest("admin-bulk", Permits: [new ApiKeyPermitInput("view-roles")]),
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, keyResponse.StatusCode);
        var created = await keyResponse.ReadAsJsonAsync<CreatedApiKey>(
            TestContext.Current.CancellationToken);

        var response = await _postBulkAsync("/bulk/user/roles/list", created!.Token, request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadAsJsonAsync<BulkResponse>(TestContext.Current.CancellationToken);
        var result = Assert.Single(body!.Results);
        Assert.Equal(StatusCodes.Status200OK, result.Status);
        Assert.Equal(1, body.Summary.Succeeded);
    }

    [Fact]
    public async Task TestBulkBlog_RequiresApiKeyWithApplicablePermit()
    {
        var user = await _signupUserAsync();
        var createRequest = new BulkRequest<BulkItem<Contents>>
        {
            Items = [new BulkItem<Contents>("jwt-1", Input: new Contents("JWT Bulk", "# Body"))]
        };

        var jwtResponse = await _client.ApiPostJsonWithBearerAsync("/bulk/blog/create", user.Bearer,
            createRequest, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, jwtResponse.StatusCode);

        var wrongPermit = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, wrongPermit, ("view-posts", null));
        var forbidden = await _postBulkAsync("/bulk/blog/create", wrongPermit.Token, createRequest);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task TestBulkBlog_ApiKeyMaxBatchSizeIsEnforced()
    {
        var user = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, secret, ("post-content-writes", 1));

        var createRequest = new BulkRequest<BulkItem<Contents>>
        {
            Items =
            [
                new BulkItem<Contents>("one", Input: new Contents("One", "# Body")),
                new BulkItem<Contents>("two", Input: new Contents("Two", "# Body"))
            ]
        };
        var response = await _postBulkAsync("/bulk/blog/create", secret.Token, createRequest);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private static TestApiKey _newBulkApiKeyToken()
    {
        var token = "cssg_bulk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return new TestApiKey(token, SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    private async Task _insertBulkApiKeyAsync(string email, TestApiKey secret,
        params (string Permit, int? MaxBatchSize)[] permits)
    {
        await using var db = _dbFixture.CreateContext();
        var uid = await db.Users.Where(user => user.Email == email)
            .Select(user => user.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        var key = new ApiKey
        {
            UserId = uid,
            Name = "bulk test key",
            KeyPrefix = "cssg_bulk",
            KeyHash = secret.Hash,
            Permits = permits.Select(permit => new ApiKeyPermit
            {
                Permit = permit.Permit,
                PermitMode = ApiKeyPermitMode.Inherit,
                MaxBatchSize = permit.MaxBatchSize
            }).ToList()
        };
        db.ApiKeys.Add(key);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task<HttpResponseMessage> _postBulkAsync<T>(string uri, string token, T body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1" + uri)
        {
            Content = JsonContent.Create(body, options: JSON_OPTIONS)
        };
        request.Headers.Add("X-Api-Key", token);
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
