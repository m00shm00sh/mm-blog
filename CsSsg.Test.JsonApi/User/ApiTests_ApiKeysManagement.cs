using System.Net;

using CsSsg.Src.ApiKeys;
using CsSsg.Src.Db;

using CsSsg.Test.JsonApi.Http;
using static CsSsg.Test.JsonApi.Http.RequestUtils;
using static CsSsg.Test.User.AdminRoleTestSupport;

namespace CsSsg.Test.JsonApi.User;

public partial class ApiTests
{
    [Fact]
    public async Task TestApiKeyManagement_SelfCreateListAndRevoke()
    {
        var user = await _signupUserAsync();
        var request = new CreateApiKeyRequest("reader",
            Permits: [new ApiKeyPermitInput("view-posts"), new ApiKeyPermitInput("view-media")]);

        var create = await _client.ApiPostJsonWithBearerAsync("/user/api-keys", user.Bearer, request,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.ReadAsJsonAsync<CreatedApiKey>(TestContext.Current.CancellationToken);
        Assert.StartsWith("cssg_", created!.Token, StringComparison.Ordinal);
        Assert.Equal(2, created.Key.Permits.Count);

        (await _getWithApiKeyAsync("/media", created.Token)).EnsureSuccessStatusCode();

        var list = await _client.ApiGetWithOptionsAsync("/user/api-keys",
            new GetOptions { Bearer = user.Bearer }, token: TestContext.Current.CancellationToken);
        list.EnsureSuccessStatusCode();
        var keys = await list.ReadAsJsonAsync<List<ApiKeyView>>(TestContext.Current.CancellationToken);
        var listed = Assert.Single(keys!);
        Assert.Equal(created.Key.Id, listed.Id);
        Assert.Null(listed.RevokedAt);

        var revoke = await _client.ApiDeleteWithBearerAsync($"/user/api-keys/{created.Key.Id}", user.Bearer,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);

        var revoked = await _getWithApiKeyAsync("/media", created.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);

        list = await _client.ApiGetWithOptionsAsync("/user/api-keys",
            new GetOptions { Bearer = user.Bearer }, token: TestContext.Current.CancellationToken);
        keys = await list.ReadAsJsonAsync<List<ApiKeyView>>(TestContext.Current.CancellationToken);
        Assert.NotNull(Assert.Single(keys!).RevokedAt);
    }

    [Fact]
    public async Task TestApiKeyManagement_PermitChangeInvalidatesAuthCache()
    {
        var user = await _signupUserAsync();
        var create = await _client.ApiPostJsonWithBearerAsync("/user/api-keys", user.Bearer,
            new CreateApiKeyRequest("media-key", Permits: [new ApiKeyPermitInput("view-media")]),
            token: TestContext.Current.CancellationToken);
        var created = await create.ReadAsJsonAsync<CreatedApiKey>(TestContext.Current.CancellationToken);
        (await _getWithApiKeyAsync("/media", created!.Token)).EnsureSuccessStatusCode();

        var replace = await _client.ApiPutJsonWithBearerAsync($"/user/api-keys/{created.Key.Id}/permits",
            user.Bearer, new ReplaceApiKeyPermitsRequest([new ApiKeyPermitInput("view-posts")]),
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, replace.StatusCode);

        var denied = await _getWithApiKeyAsync("/media", created.Token);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task TestApiKeyManagement_SelfCanSetOnlyStricterLimits()
    {
        var user = await _signupUserAsync();
        var stricter = new CreateApiKeyRequest("limited", Permits:
        [
            new ApiKeyPermitInput("view-posts", PermitLimit: 10, WindowSeconds: 60)
        ]);

        var response = await _client.ApiPostJsonWithBearerAsync("/user/api-keys", user.Bearer, stricter,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.ReadAsJsonAsync<CreatedApiKey>(TestContext.Current.CancellationToken);
        Assert.Equal(10, Assert.Single(created!.Key.Permits).PermitLimit);

        var looser = new CreateApiKeyRequest("looser-limit", Permits:
        [
            new ApiKeyPermitInput("view-posts", PermitLimit: 301, WindowSeconds: 60)
        ]);
        response = await _client.ApiPostJsonWithBearerAsync("/user/api-keys", user.Bearer, looser,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestApiKeyManagement_AdminCanCreateForAnotherUserWithLimits()
    {
        var admin = await _signupUserAsync();
        admin = await _grantRoleAndReloginAsync(admin, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var target = await _signupUserAsync();
        var request = new CreateApiKeyRequest("bulk", Permits:
        [
            new ApiKeyPermitInput("view-posts", PermitLimit: 10, WindowSeconds: 60, MaxBatchSize: 50)
        ]);

        var response = await _client.ApiPostJsonWithBearerAsync(
            $"/user/{WebUtility.UrlEncode(target.Details.Email)}/api-keys", admin.Bearer, request,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.ReadAsJsonAsync<CreatedApiKey>(TestContext.Current.CancellationToken);
        var permit = Assert.Single(created!.Key.Permits);
        Assert.Equal("limit", permit.Mode);
        Assert.Equal(10, permit.PermitLimit);
        Assert.Equal(50, permit.MaxBatchSize);

        var forbidden = await _client.ApiPostJsonWithBearerAsync(
            $"/user/{WebUtility.UrlEncode(target.Details.Email)}/api-keys", target.Bearer, request,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task TestApiKeyManagement_RejectsUnknownPermitAndApiKeyAuth()
    {
        var user = await _signupUserAsync();
        var invalid = new CreateApiKeyRequest("invalid", Permits: [new ApiKeyPermitInput("not-a-bucket")]);
        var response = await _client.ApiPostJsonWithBearerAsync("/user/api-keys", user.Bearer, invalid,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var secret = _newApiKeyToken();
        await _insertApiKeyAsync(user.Details.Email, secret, "other-user-actions");
        var apiKeyResponse = await _getWithApiKeyAsync("/user/api-keys", secret.Token);
        Assert.Equal(HttpStatusCode.Forbidden, apiKeyResponse.StatusCode);
    }

    [Fact]
    public async Task TestApiKeyManagement_GetAndAdminMutationEndpoints()
    {
        var token = TestContext.Current.CancellationToken;
        var user = await _signupUserAsync();
        var create = await _client.ApiPostJsonWithBearerAsync("/user/api-keys", user.Bearer,
            new CreateApiKeyRequest("reader", Permits: [new ApiKeyPermitInput("view-posts")]),
            token: token);
        var created = await create.ReadAsJsonAsync<CreatedApiKey>(token);
        var keyPath = $"/user/api-keys/{created!.Key.Id}";

        var get = await _client.ApiGetWithOptionsAsync(keyPath, new GetOptions { Bearer = user.Bearer },
            token: token);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var fetched = await get.ReadAsJsonAsync<ApiKeyView>(token);
        Assert.Equal(created.Key.Id, fetched!.Id);

        var missing = await _client.ApiGetWithOptionsAsync($"/user/api-keys/{Guid.NewGuid()}",
            new GetOptions { Bearer = user.Bearer }, token: token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var admin = await _signupUserAsync();
        admin = await _grantRoleAndReloginAsync(admin, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var target = await _signupUserAsync();
        var targetPath = "/user/" + WebUtility.UrlEncode(target.Details.Email) + "/api-keys";
        var adminCreate = await _client.ApiPostJsonWithBearerAsync(targetPath, admin.Bearer,
            new CreateApiKeyRequest("target-key", Permits: [new ApiKeyPermitInput("view-media")]),
            token: token);
        Assert.Equal(HttpStatusCode.Created, adminCreate.StatusCode);
        var targetKey = await adminCreate.ReadAsJsonAsync<CreatedApiKey>(token);
        var targetKeyPath = $"{targetPath}/{targetKey!.Key.Id}";

        var nonAdminList = await _client.ApiGetWithOptionsAsync(targetPath,
            new GetOptions { Bearer = target.Bearer }, token: token);
        Assert.Equal(HttpStatusCode.Forbidden, nonAdminList.StatusCode);
        var nonAdminRevoke = await _client.ApiDeleteWithBearerAsync(targetKeyPath, target.Bearer, token);
        Assert.Equal(HttpStatusCode.Forbidden, nonAdminRevoke.StatusCode);
        var nonAdminReplace = await _client.ApiPutJsonWithBearerAsync(targetKeyPath + "/permits",
            target.Bearer, new ReplaceApiKeyPermitsRequest([new ApiKeyPermitInput("view-posts")]),
            token: token);
        Assert.Equal(HttpStatusCode.Forbidden, nonAdminReplace.StatusCode);

        var unknownPath = "/user/" + WebUtility.UrlEncode("missing@example.com") + "/api-keys";
        var unknownList = await _client.ApiGetWithOptionsAsync(unknownPath,
            new GetOptions { Bearer = admin.Bearer }, token: token);
        Assert.Equal(HttpStatusCode.NotFound, unknownList.StatusCode);
        var unknownCreate = await _client.ApiPostJsonWithBearerAsync(unknownPath, admin.Bearer,
            new CreateApiKeyRequest("missing", Permits: [new ApiKeyPermitInput("view-media")]),
            token: token);
        Assert.Equal(HttpStatusCode.NotFound, unknownCreate.StatusCode);

        var adminList = await _client.ApiGetWithOptionsAsync(targetPath,
            new GetOptions { Bearer = admin.Bearer }, token: token);
        Assert.Equal(HttpStatusCode.OK, adminList.StatusCode);
        var listed = await adminList.ReadAsJsonAsync<List<ApiKeyView>>(token);
        Assert.Contains(listed!, key => key.Id == targetKey.Key.Id);

        var wrongOwnerPath = "/user/" + WebUtility.UrlEncode(user.Details.Email) + "/api-keys";
        var wrongOwnerRevoke = await _client.ApiDeleteWithBearerAsync(
            $"{wrongOwnerPath}/{targetKey.Key.Id}", admin.Bearer, token);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwnerRevoke.StatusCode);
        var wrongOwnerReplace = await _client.ApiPutJsonWithBearerAsync(
            $"{wrongOwnerPath}/{targetKey.Key.Id}/permits", admin.Bearer,
            new ReplaceApiKeyPermitsRequest([new ApiKeyPermitInput("view-posts")]), token: token);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwnerReplace.StatusCode);

        var adminReplace = await _client.ApiPutJsonWithBearerAsync(targetKeyPath + "/permits",
            admin.Bearer, new ReplaceApiKeyPermitsRequest([new ApiKeyPermitInput("view-posts")]),
            token: token);
        Assert.Equal(HttpStatusCode.NoContent, adminReplace.StatusCode);
        var adminRevoke = await _client.ApiDeleteWithBearerAsync(targetKeyPath, admin.Bearer, token);
        Assert.Equal(HttpStatusCode.NoContent, adminRevoke.StatusCode);
    }
}
