using System.Net;
using CsSsg.Test.HtmlApi.Html;
using CsSsg.Test.HtmlApi.Http;
using static CsSsg.Src.Post.IManageCommand;

namespace CsSsg.Test.HtmlApi.Post;

public partial class ApiTests
{
    [Fact]
    public async Task TestAnonymousPages_HideAuthenticatedNavLinks()
    {
        var token = TestContext.Current.CancellationToken;
        var (_, session) = await _nextSignedUpUserAsync();
        var slug = await _createNavTestPostAsync(session, token);
        await _setVisibilityAsync(session, slug, PostVisibility.Public);

        var response = await _client.GetAsync("/blog", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var blogDoc = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(token));
        AssertAnonymousNav(blogDoc);

        response = await _client.GetAsync($"/blog/{slug}", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var postDoc = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(token));
        AssertAnonymousNav(postDoc);

        response = await _client.GetAsync("/search", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var searchDoc = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(token));
        AssertAnonymousNav(searchDoc);
    }

    [Fact]
    public async Task TestAuthenticatedPages_ShowAuthenticatedNavLinks()
    {
        var token = TestContext.Current.CancellationToken;
        var (_, session) = await _nextSignedUpUserAsync();
        var slug = await _createNavTestPostAsync(session, token);

        var docs = new[]
        {
            await _getHtmlAsync("/blog", session),
            await _getHtmlAsync($"/blog/{slug}", session),
            await _getHtmlAsync("/search", session)
        };
        Assert.All(docs, doc =>
        {
            Assert.NotNull(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/blog/-new']"));
            Assert.NotNull(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/media']"));
            Assert.Null(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/media/-list']"));
            Assert.NotNull(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/user']"));
            Assert.Null(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/auth/login']"));
        });
    }

    private static void AssertAnonymousNav(HtmlAgilityPack.HtmlDocument doc)
    {
        Assert.NotNull(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/search']/input[@name='q']"));
        Assert.NotNull(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/blog']"));
        Assert.NotNull(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/auth/login']"));
        Assert.Null(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/blog/-new']"));
        Assert.Null(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/media']"));
        Assert.Null(doc.DocumentNode.SelectSingleNode("//nav//form[@action='/user']"));
    }

    private async Task<string> _createNavTestPostAsync(string session, CancellationToken token)
    {
        var response = await _client.PostProtectedFormAsync(
            "/blog/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["title"] = $"Nav test {_nextPostId}",
                ["contents"] = "# World"
            }, session, token: token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location?.OriginalString.SlugName()
               ?? throw new InvalidOperationException("missing post slug in redirect");
    }
}
