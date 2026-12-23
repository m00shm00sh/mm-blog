using System.Net;
using CsSsg.Src.Post;
using CsSsg.Test.HtmlApi.Http;
using static CsSsg.Src.Post.IManageCommand;
using static CsSsg.Test.HtmlApi.Http.RequestUtils;

namespace CsSsg.Test.HtmlApi.Post;

public partial class ApiTests
{
    [Fact]
    public async Task TestHtmlSearch_ShowsSearchBarAndRespectsVisibility()
    {
        var token = TestContext.Current.CancellationToken;
        var (_, session) = await _nextSignedUpUserAsync();
        var term = $"htmlsearch{_nextPostId}";

        var publicSlug = await _createSearchablePostAsync(session, $"Public {term}", $"body {term}", token);
        var privateSlug = await _createSearchablePostAsync(session, $"Private {term}", $"hidden {term}", token);
        await _setVisibilityAsync(session, publicSlug, PostVisibility.Public);

        var blogDoc = await _getHtmlAsync("/blog", session);
        var searchForm = blogDoc.DocumentNode.SelectSingleNode("//nav//form[@action='/search']/input[@name='q']");
        Assert.NotNull(searchForm);

        var anonymousDoc = await _getHtmlAsync($"/search?q={Uri.EscapeDataString(term)}");
        Assert.NotNull(anonymousDoc.DocumentNode.SelectSingleNode(
            $"//ul[@id='search-results']//a[@href='/blog/{publicSlug}']"));
        Assert.Null(anonymousDoc.DocumentNode.SelectSingleNode(
            $"//ul[@id='search-results']//a[@href='/blog/{privateSlug}']"));
        var queryInput = anonymousDoc.DocumentNode.SelectSingleNode(
            "//nav//form[@action='/search']/input[@name='q']");
        Assert.Equal(term, queryInput?.GetAttributeValue("value", ""));

        var authorDoc = await _getHtmlAsync($"/search?q={Uri.EscapeDataString(term)}", session);
        Assert.NotNull(authorDoc.DocumentNode.SelectSingleNode(
            $"//ul[@id='search-results']//a[@href='/blog/{publicSlug}']"));
        Assert.NotNull(authorDoc.DocumentNode.SelectSingleNode(
            $"//ul[@id='search-results']//a[@href='/blog/{privateSlug}']"));

        var invalidCursor = await _client.GetWithOptionsAsync(
            $"/search?q={Uri.EscapeDataString(term)}&from=not-a-cursor",
            token: token);
        Assert.Equal(HttpStatusCode.BadRequest, invalidCursor.StatusCode);
    }

    [Fact]
    public async Task TestHtmlSearch_ShowsNextPageLink()
    {
        var token = TestContext.Current.CancellationToken;
        var (_, session) = await _nextSignedUpUserAsync();
        var term = $"htmlpaging{_nextPostId}";
        var slug1 = await _createSearchablePostAsync(session, $"Paging {term} one", $"body {term}", token);
        var slug2 = await _createSearchablePostAsync(session, $"Paging {term} two", $"body {term}", token);
        await _setVisibilityAsync(session, slug1, PostVisibility.Public);
        await _setVisibilityAsync(session, slug2, PostVisibility.Public);

        var firstDoc = await _getHtmlAsync($"/search?q={Uri.EscapeDataString(term)}&limit=1");
        Assert.Equal(1, firstDoc.DocumentNode.SelectNodes("//ul[@id='search-results']/li")?.Count ?? 0);
        var nextLink = firstDoc.DocumentNode.SelectSingleNode("//a[normalize-space(.)='Next page']");
        Assert.NotNull(nextLink);
        var nextUrl = WebUtility.HtmlDecode(nextLink.GetAttributeValue("href", ""));
        Assert.StartsWith("/search?", nextUrl);

        var secondDoc = await _getHtmlAsync(nextUrl);
        Assert.Equal(1, secondDoc.DocumentNode.SelectNodes("//ul[@id='search-results']/li")?.Count ?? 0);
        Assert.Null(secondDoc.DocumentNode.SelectSingleNode("//a[normalize-space(.)='Next page']"));
    }

    private async Task<string> _createSearchablePostAsync(
        string session, string title, string body, CancellationToken token)
    {
        var response = await _client.PostProtectedFormAsync(
            "/blog/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["title"] = title,
                ["contents"] = body
            }, session, token: token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location?.OriginalString.SlugName()
               ?? throw new InvalidOperationException("missing post slug in redirect");
    }
}
