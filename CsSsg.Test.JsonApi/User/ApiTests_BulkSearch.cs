using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using CsSsg.Src.Bulk;
using CsSsg.Src.Post;
using CsSsg.Test.JsonApi.Http;
using static CsSsg.Test.JsonApi.Http.RequestUtils;

namespace CsSsg.Test.JsonApi.User;

public partial class ApiTests
{
    [Fact]
    public async Task TestBulkBlogSearch_ReturnsPerItemResultsAndValidatesInput()
    {
        var token = TestContext.Current.CancellationToken;
        var user = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, secret, ("bulk-search", null));
        var term = $"bulksearch{Guid.NewGuid():N}";
        var matchingSlug = await _createBulkSearchPostAsync(user.Bearer,
            $"Bulk {term}", "body", token);
        await _createBulkSearchPostAsync(user.Bearer, "Second bulk post", $"body {term}", token);
        await _createBulkSearchPostAsync(user.Bearer, "Unrelated bulk post", "nothing here", token);

        var request = new BulkRequest<BulkItem<BulkBlogSearchInput?>>
        {
            Items =
            [
                new BulkItem<BulkBlogSearchInput?>("search-1", Input: new BulkBlogSearchInput(term)),
                new BulkItem<BulkBlogSearchInput?>("search-2",
                    Input: new BulkBlogSearchInput(term, Limit: 1)),
                new BulkItem<BulkBlogSearchInput?>("search-3",
                    Input: new BulkBlogSearchInput("unrelatedtermdoesnotexist")),
                new BulkItem<BulkBlogSearchInput?>("search-4",
                    Input: new BulkBlogSearchInput(term, From: "not-a-cursor"))
            ]
        };
        var response = await _postBulkAsync("/bulk/blog/search", secret.Token, request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadAsJsonAsync<BulkResponse>(token);
        Assert.NotNull(body);
        Assert.Multiple(
            () => Assert.Equal(4, body.Summary.Total),
            () => Assert.Equal(3, body.Summary.Succeeded),
            () => Assert.Equal(1, body.Summary.Failed));

        var firstData = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(body.Results[0].Data, JSON_OPTIONS));
        var firstSlugs = firstData.GetProperty("results").EnumerateArray()
            .Select(result => result.GetProperty("slug").GetString())
            .ToList();
        Assert.Contains(matchingSlug, firstSlugs);
        Assert.Equal(2, firstSlugs.Count);

        var limitedData = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(body.Results[1].Data, JSON_OPTIONS));
        Assert.Single(limitedData.GetProperty("results").EnumerateArray());
        Assert.Equal(JsonValueKind.String, limitedData.GetProperty("next").ValueKind);

        var emptyData = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(body.Results[2].Data, JSON_OPTIONS));
        Assert.Empty(emptyData.GetProperty("results").EnumerateArray());

        Assert.Equal(StatusCodes.Status400BadRequest, body.Results[3].Status);
        Assert.Equal("bad_request", body.Results[3].Error!.Code);
    }

    [Fact]
    public async Task TestBulkBlogSearch_RequiresApiKeyAndPermit()
    {
        var token = TestContext.Current.CancellationToken;
        var user = await _signupUserAsync();
        var request = new BulkRequest<BulkItem<BulkBlogSearchInput?>>
        {
            Items = [new BulkItem<BulkBlogSearchInput?>("search", Input: new BulkBlogSearchInput("term"))]
        };
        var jwtResponse = await _client.ApiPostJsonWithBearerAsync("/bulk/blog/search", user.Bearer, request,
            token: token);
        Assert.Equal(HttpStatusCode.Unauthorized, jwtResponse.StatusCode);

        var wrongPermit = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, wrongPermit);
        var forbidden = await _postBulkAsync("/bulk/blog/search", wrongPermit.Token, request);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var legacyViewPosts = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, legacyViewPosts, ("view-posts", null));
        var legacyForbidden = await _postBulkAsync("/bulk/blog/search", legacyViewPosts.Token, request);
        Assert.Equal(HttpStatusCode.Forbidden, legacyForbidden.StatusCode);
    }

    [Fact]
    public async Task TestBulkBlogList_UsesDedicatedBulkListingPermit()
    {
        var token = TestContext.Current.CancellationToken;
        var user = await _signupUserAsync();
        await _createBulkSearchPostAsync(user.Bearer, "Bulk listing post", "body", token);
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, secret, ("bulk-listing", null));
        var request = new BulkRequest<BulkItem<BulkBlogListInput?>>
        {
            Items = [new BulkItem<BulkBlogListInput?>("list-1", Input: new BulkBlogListInput())]
        };

        var response = await _postBulkAsync("/bulk/blog/list", secret.Token, request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadAsJsonAsync<BulkResponse>(token);
        Assert.Equal(1, body!.Summary.Succeeded);
        Assert.Equal(StatusCodes.Status200OK, Assert.Single(body.Results).Status);

        var legacyViewPosts = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, legacyViewPosts, ("view-posts", null));
        var legacy = await _postBulkAsync("/bulk/blog/list", legacyViewPosts.Token, request);
        Assert.Equal(HttpStatusCode.Forbidden, legacy.StatusCode);
    }

    private async Task<string> _createBulkSearchPostAsync(
        string bearer, string title, string body, CancellationToken token)
    {
        var response = await _client.ApiPostJsonWithBearerAsync(
            "/blog", bearer, new Contents(title, body), token: token);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsJsonAsync<string>(token)
               ?? throw new InvalidOperationException("missing post slug");
    }
}
