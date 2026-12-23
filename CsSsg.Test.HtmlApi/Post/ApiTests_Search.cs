using System.Net;
using CsSsg.Test.HtmlApi.Http;
using static CsSsg.Src.Post.IManageCommand;

namespace CsSsg.Test.HtmlApi.Post;

public partial class ApiTests
{
    [Fact]
    public async Task TestHtmlSearch_ReturnsProperSubsetOfCreatedPosts()
    {
        var token = TestContext.Current.CancellationToken;
        var (user, session) = await _nextSignedUpUserAsync();
        var term = $"htmlsubset{_nextPostId}";
        var matchingTitle = await _createSearchablePostAsync(
            session, $"Alpha {term}", "unrelated body", token);
        var matchingBody = await _createSearchablePostAsync(
            session, "Second post", $"body contains {term} here", token);
        var nonMatching = new List<string>
        {
            await _createSearchablePostAsync(session, "Third post", "no match here", token),
            await _createSearchablePostAsync(session, "Fourth post", "also unrelated", token),
            await _createSearchablePostAsync(session, "Fifth post", "still unrelated", token)
        };

        var doc = await _getHtmlAsync($"/search?q={Uri.EscapeDataString(term)}", session);
        var hrefs = doc.DocumentNode.SelectNodes("//ul[@id='search-results']//a")
            ?.Select(node => node.GetAttributeValue("href", ""))
            .ToList() ?? [];
        Assert.Equal(
            new[] { $"/blog/{matchingTitle}", $"/blog/{matchingBody}" }
                .OrderBy(s => s, StringComparer.Ordinal),
            hrefs.OrderBy(s => s, StringComparer.Ordinal));
        Assert.DoesNotContain(hrefs, href => nonMatching.Any(slug => href == $"/blog/{slug}"));
        var topNode = doc.DocumentNode.SelectSingleNode(
            $"//ul[@id='search-results']//a[@href='/blog/{matchingTitle}']/..");
        Assert.NotNull(topNode);
        Assert.Contains($"Alpha {term}", topNode.InnerText);
        Assert.Contains($"Author: {user.Email}", topNode.InnerText);
        Assert.Null(doc.DocumentNode.SelectSingleNode("//a[normalize-space(.)='Next page']"));
    }

    [Fact]
    public async Task TestHtmlSearch_ReflectsVisibilityChange()
    {
        var token = TestContext.Current.CancellationToken;
        var (_, session) = await _nextSignedUpUserAsync();
        var term = $"htmlvisibility{_nextPostId}";
        var slug = await _createSearchablePostAsync(session, $"Visibility {term}", "body", token);

        var beforeDoc = await _getHtmlAsync($"/search?q={Uri.EscapeDataString(term)}");
        Assert.Null(beforeDoc.DocumentNode.SelectSingleNode("//ul[@id='search-results']"));
        await _setVisibilityAsync(session, slug, PostVisibility.Public);
        var afterDoc = await _getHtmlAsync($"/search?q={Uri.EscapeDataString(term)}");
        Assert.NotNull(afterDoc.DocumentNode.SelectSingleNode(
            $"//ul[@id='search-results']//a[@href='/blog/{slug}']"));
        await _setVisibilityAsync(session, slug, PostVisibility.Tags);
        var resetDoc = await _getHtmlAsync($"/search?q={Uri.EscapeDataString(term)}");
        Assert.Null(resetDoc.DocumentNode.SelectSingleNode("//ul[@id='search-results']"));
    }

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
