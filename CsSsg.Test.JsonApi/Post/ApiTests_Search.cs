using System.Net;
using CsSsg.Src.Post;
using CsSsg.Src.Search;
using CsSsg.Test.JsonApi.Http;
using static CsSsg.Src.Post.IManageCommand;

namespace CsSsg.Test.JsonApi.Post;

public partial class ApiTests
{
    [Fact]
    public async Task TestSearch_ReturnsProperSubsetOfCreatedPosts()
    {
        var token = TestContext.Current.CancellationToken;
        var (user, bearer) = await _nextSignedUpUserAsync();
        var term = $"subset{_nextPostId}";
        var matchingTitle = await _createSearchPostAsync(
            bearer, $"Alpha {term}", "unrelated body", token);
        var matchingBody = await _createSearchPostAsync(
            bearer, "Second post", $"body contains {term} here", token);
        var nonMatching = new List<string>
        {
            await _createSearchPostAsync(bearer, "Third post", "no match here", token),
            await _createSearchPostAsync(bearer, "Fourth post", "also unrelated", token),
            await _createSearchPostAsync(bearer, "Fifth post", "still unrelated", token)
        };

        var results = await _searchJsonAsync(bearer, term, token: token);
        Assert.Equal(
            new[] { matchingTitle, matchingBody }.OrderBy(s => s, StringComparer.Ordinal),
            results.Results.Select(r => r.Slug).OrderBy(s => s, StringComparer.Ordinal));
        Assert.DoesNotContain(results.Results, r => nonMatching.Contains(r.Slug));
        var top = results.Results.First(r => r.Slug == matchingTitle);
        Assert.Multiple(
            () => Assert.Equal($"Alpha {term}", top.Title),
            () => Assert.Equal(user.Email, top.AuthorHandle),
            () => Assert.Equal(1, top.RevisionCount),
            () => Assert.True(top.Score > 0));
        Assert.Null(results.Next);
    }

    [Fact]
    public async Task TestSearch_ReflectsVisibilityChange()
    {
        var token = TestContext.Current.CancellationToken;
        var (_, bearer) = await _nextSignedUpUserAsync();
        var term = $"visibility{_nextPostId}";
        var slug = await _createSearchPostAsync(bearer, $"Visibility {term}", "body", token);

        Assert.Empty((await _searchJsonAsync(null, term, token: token)).Results);
        await _setVisibilityAsync(bearer, slug, PostVisibility.Public);
        Assert.Equal([slug], (await _searchJsonAsync(null, term, token: token)).Results.Select(r => r.Slug));
        await _setVisibilityAsync(bearer, slug, PostVisibility.Tags);
        Assert.Empty((await _searchJsonAsync(null, term, token: token)).Results);
    }

    [Fact]
    public async Task TestSearch_FindsVisiblePostsAndPaginates()
    {
        var token = TestContext.Current.CancellationToken;
        var (_, bearer) = await _nextSignedUpUserAsync();
        var term = $"searchterm{_nextPostId}";

        var publicSlug1 = await _createSearchPostAsync(bearer, $"Public {term} one", $"body {term} one", token);
        var publicSlug2 = await _createSearchPostAsync(bearer, $"Public {term} two", $"body {term} two", token);
        var privateSlug = await _createSearchPostAsync(bearer, $"Private {term}", $"hidden {term}", token);
        await _setVisibilityAsync(bearer, publicSlug1, PostVisibility.Public);
        await _setVisibilityAsync(bearer, publicSlug2, PostVisibility.Public);

        var anonymousFirst = await _searchJsonAsync(null, term, limit: 1, token: token);
        Assert.Single(anonymousFirst.Results);
        Assert.NotNull(anonymousFirst.Next);
        Assert.DoesNotContain(anonymousFirst.Results, r => r.Slug == privateSlug);

        var anonymousSecond = await _searchJsonAsync(null, term, limit: 1, cursor: anonymousFirst.Next,
            token: token);
        Assert.Single(anonymousSecond.Results);
        Assert.Null(anonymousSecond.Next);
        Assert.Equal(
            new[] { publicSlug1, publicSlug2 }.OrderBy(s => s, StringComparer.Ordinal),
            anonymousFirst.Results.Concat(anonymousSecond.Results).Select(r => r.Slug)
                .OrderBy(s => s, StringComparer.Ordinal));

        var authorResults = await _searchJsonAsync(bearer, term, limit: 20, token: token);
        Assert.Contains(authorResults.Results, r => r.Slug == privateSlug);

        var invalidCursor = await _client.ApiGetWithOptionsAsync("/search", new GetOptions { Bearer = bearer },
            [("q", term), ("from", "not-a-cursor")], token);
        Assert.Equal(HttpStatusCode.BadRequest, invalidCursor.StatusCode);
    }

    private async Task<string> _createSearchPostAsync(
        string bearer, string title, string body, CancellationToken token)
    {
        var response = await _client.ApiPostJsonWithBearerAsync(
            "/blog", bearer, new Contents(title, body), token: token);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsJsonAsync<string>(token)
               ?? throw new InvalidOperationException("missing post slug");
    }

    private async Task<PostSearchResponse> _searchJsonAsync(
        string? bearer, string term, int limit = 0, string? cursor = null,
        CancellationToken token = default)
    {
        var query = new List<(string, string)> { ("q", term) };
        if (limit > 0)
            query.Add(("limit", limit.ToString()));
        if (cursor is not null)
            query.Add(("from", cursor));
        var response = await _client.ApiGetWithOptionsAsync(
            "/search", new GetOptions { Bearer = bearer }, query, token);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsJsonAsync<PostSearchResponse>(token)
               ?? throw new InvalidOperationException("missing search response");
    }
}
