using System.Net;
using HtmlAgilityPack;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.User;
using CsSsg.Test.User;
using static CsSsg.Test.User.AdminRoleTestSupport;

using CsSsg.Test.HtmlApi.Fixture;
using CsSsg.Test.HtmlApi.Html;
using CsSsg.Test.HtmlApi.Http;
using static CsSsg.Test.HtmlApi.Http.RequestUtils;

using Request = CsSsg.Src.User.Request;

namespace CsSsg.Test.HtmlApi.User;

public partial class ApiTests
{
    private async Task<(Request Admin, string Cookie)> _createAdminAsync()
    {
        var admin = _nextDetails();
        _ = await _signupAndGetCookieAsync(admin);
        await _grantRoleAsync(admin.Email, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var cookie = await _loginAndGetCookieAsync(admin);
        return (admin, cookie);
    }

    private Task<HttpResponseMessage> _getAdminUsersAsync(string cookie, string query = "")
        => _client.GetWithOptionsAsync("/admin/users" + query, new GetOptions { Cookie = cookie },
            token: TestContext.Current.CancellationToken);

    private async Task<HtmlDocument> _getAdminUsersDocAsync(string cookie, string query = "")
    {
        var response = await _getAdminUsersAsync(cookie, query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Loaders.LoadHtml(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static List<string> _adminListedEmails(HtmlDocument doc)
        => doc.DocumentNode
            .SelectNodes("//li[contains(@class, 'admin-user-entry')]//h3")
            ?.Select(n => n.InnerText.Trim())
            .ToList() ?? [];

    private static async Task<string> _getHtmlAsync(HttpResponseMessage response)
        => await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task TestAdminUsersPage_RequiresAuthenticationAndAdminRole()
    {
        var response = await _client.GetAsync("/admin/users", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        var user = _nextDetails();
        var cookie = await _signupAndGetCookieAsync(user);
        response = await _getAdminUsersAsync(cookie);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var (_, adminCookie) = await _createAdminAsync();
        response = await _getAdminUsersAsync(adminCookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var missingDetails = await _client.GetWithOptionsAsync(
            "/user/details?user=" + Uri.EscapeDataString("missing@example.com"),
            new GetOptions { Cookie = adminCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, missingDetails.StatusCode);
    }

    [Fact]
    public async Task TestAdminUsersPage_ListsUsersAndHighlightsRoles()
    {
        var target = _nextDetails();
        _ = await _signupAndGetCookieAsync(target);
        var tag = $"tag-{Guid.NewGuid():N}";
        await _grantRoleAsync(target.Email, (RoleNamespace.Edit, tag));
        var (_, adminCookie) = await _createAdminAsync();

        var doc = await _getAdminUsersDocAsync(adminCookie);
        var html = doc.DocumentNode.OuterHtml;

        Assert.Contains(target.Email, html);
        Assert.Contains($"edit:{tag}", html);
        Assert.Contains("role-token--view", html);
        Assert.Contains("role-token--edit", html);

        var editToken = doc.DocumentNode.SelectSingleNode(
            $"//*[contains(@class, 'role-token--edit') and contains(., 'edit:{tag}')]");
        Assert.NotNull(editToken);
        Assert.Equal("edit", editToken!.GetAttributeValue("data-role-namespace", ""));

        var filterLink = doc.DocumentNode.SelectSingleNode(
            $"//a[contains(@class, 'role-token--edit') and contains(., 'edit:{tag}')]");
        Assert.NotNull(filterLink);
        Assert.Equal("/admin/users?role=" + Uri.EscapeDataString($"edit:{tag}"),
            filterLink!.GetAttributeValue("href", ""));

        var targetQuery = "?user=" + Uri.EscapeDataString(target.Email);
        Assert.NotNull(doc.DocumentNode.SelectSingleNode($"//a[@href='/user/details{targetQuery}']"));
        Assert.NotNull(doc.DocumentNode.SelectSingleNode($"//a[@href='/user/details/roles{targetQuery}']"));
        Assert.NotNull(doc.DocumentNode.SelectSingleNode($"//a[@href='/user/details/roles/history{targetQuery}']"));

        var detailsResponse = await _client.GetWithOptionsAsync("/user/details" + targetQuery,
            new GetOptions { Cookie = adminCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, detailsResponse.StatusCode);
        Assert.Contains(target.Email, await _getHtmlAsync(detailsResponse));

        var rolesResponse = await _client.GetWithOptionsAsync("/user/details/roles" + targetQuery,
            new GetOptions { Cookie = adminCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, rolesResponse.StatusCode);
        Assert.Contains($"edit:{tag}", await _getHtmlAsync(rolesResponse));

        var historyResponse = await _client.GetWithOptionsAsync("/user/details/roles/history" + targetQuery,
            new GetOptions { Cookie = adminCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, historyResponse.StatusCode);
        Assert.Contains("Role history", await _getHtmlAsync(historyResponse));
    }

    [Fact]
    public async Task TestAdminUsersPage_FiltersByRoleTokens()
    {
        var tag1 = $"r1-{Guid.NewGuid():N}";
        var tag2 = $"r2-{Guid.NewGuid():N}";
        var first = _nextDetails();
        var second = _nextDetails();
        var both = _nextDetails();
        foreach (var user in new[] { first, second, both })
            _ = await _signupAndGetCookieAsync(user);
        await _grantRoleAsync(first.Email, (RoleNamespace.View, tag1));
        await _grantRoleAsync(second.Email, (RoleNamespace.View, tag2));
        await _grantRoleAsync(both.Email, (RoleNamespace.View, tag1));
        await _grantRoleAsync(both.Email, (RoleNamespace.View, tag2));
        var (_, adminCookie) = await _createAdminAsync();

        var firstDoc = await _getAdminUsersDocAsync(adminCookie,
            "?role=" + Uri.EscapeDataString($"view:{tag1}"));
        var firstEmails = _adminListedEmails(firstDoc);
        Assert.Contains(first.Email, firstEmails);
        Assert.Contains(both.Email, firstEmails);
        Assert.DoesNotContain(second.Email, firstEmails);

        var bothDoc = await _getAdminUsersDocAsync(adminCookie,
            "?role=" + Uri.EscapeDataString($"VIEW:{tag1.ToUpperInvariant()} view:{tag2}"));
        var bothEmails = _adminListedEmails(bothDoc);
        Assert.Equal(new[] { both.Email }, bothEmails);

        var unknownDoc = await _getAdminUsersDocAsync(adminCookie,
            "?role=" + Uri.EscapeDataString($"view:missing-{Guid.NewGuid():N}"));
        Assert.Empty(_adminListedEmails(unknownDoc));
        Assert.Contains("No users match", unknownDoc.DocumentNode.InnerText);
    }

    [Fact]
    public async Task TestAdminUsersPage_InvalidFiltersReturnBadRequest()
    {
        var (_, adminCookie) = await _createAdminAsync();
        var manyRoles = string.Join(' ', Enumerable.Range(0, 21).Select(i => $"view:r{i}"));
        var queries = new[]
        {
            "?role=" + Uri.EscapeDataString("bad:role"),
            "?role=" + Uri.EscapeDataString("view:"),
            "?role=" + Uri.EscapeDataString(manyRoles),
            "?limit=0",
            "?limit=201",
            "?limit=abc",
            "?after=" + new string('a', 257)
        };
        foreach (var query in queries)
        {
            var response = await _getAdminUsersAsync(adminCookie, query);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task TestAdminUsersPage_PaginatesByEmailWithinFilter()
    {
        var tag = $"page-{Guid.NewGuid():N}";
        var users = new List<Request>();
        for (var i = 0; i < 3; i++)
        {
            var user = _nextDetails();
            users.Add(user);
            _ = await _signupAndGetCookieAsync(user);
            await _grantRoleAsync(user.Email, (RoleNamespace.View, tag));
        }
        var (_, adminCookie) = await _createAdminAsync();
        var filterQuery = "?role=" + Uri.EscapeDataString($"view:{tag}");
        var firstDoc = await _getAdminUsersDocAsync(adminCookie, filterQuery + "&limit=2");
        var firstPage = _adminListedEmails(firstDoc);

        Assert.Equal(2, firstPage.Count);
        var expected = users.Select(u => u.Email).ToHashSet();
        Assert.All(firstPage, email => Assert.Contains(email, expected));

        var nextLink = firstDoc.DocumentNode.SelectSingleNode("//a[contains(@class, 'next-page')]");
        Assert.NotNull(nextLink);
        var nextHref = WebUtility.HtmlDecode(nextLink!.GetAttributeValue("href", ""));
        Assert.Contains("limit=2", nextHref);
        Assert.Contains("after=", nextHref);
        Assert.Contains("role=", nextHref);

        var nextResponse = await _client.GetWithOptionsAsync(nextHref,
            new GetOptions { Cookie = adminCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, nextResponse.StatusCode);
        var secondDoc = Loaders.LoadHtml(await _getHtmlAsync(nextResponse));
        var secondPage = _adminListedEmails(secondDoc);
        Assert.Single(secondPage);
        Assert.Equal(expected, firstPage.Concat(secondPage).ToHashSet());
        Assert.Null(secondDoc.DocumentNode.SelectSingleNode("//a[contains(@class, 'next-page')]"));
    }

    [Fact]
    public async Task TestAdminUsersLink_IsOnlyShownToAdmins()
    {
        var user = _nextDetails();
        var userCookie = await _signupAndGetCookieAsync(user);
        var response = await _client.GetWithOptionsAsync("/user", new GetOptions { Cookie = userCookie },
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var userDoc = Loaders.LoadHtml(await _getHtmlAsync(response));
        Assert.Null(userDoc.DocumentNode.SelectSingleNode("//form[@action='/admin/users']"));

        var (_, adminCookie) = await _createAdminAsync();
        response = await _client.GetWithOptionsAsync("/user", new GetOptions { Cookie = adminCookie },
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var adminDoc = Loaders.LoadHtml(await _getHtmlAsync(response));
        Assert.NotNull(adminDoc.DocumentNode.SelectSingleNode("//form[@action='/admin/users']"));
    }

    [Fact]
    public async Task TestRoleHighlights_AreUsedOnExistingRoleViews()
    {
        var target = _nextDetails();
        _ = await _signupAndGetCookieAsync(target);
        var tag = $"hl-{Guid.NewGuid():N}";
        await _grantRoleAsync(target.Email, (RoleNamespace.Edit, tag));
        var (_, adminCookie) = await _createAdminAsync();
        var targetQuery = "?user=" + Uri.EscapeDataString(target.Email);

        foreach (var path in new[]
                 {
                     "/user/details" + targetQuery,
                     "/user/details/roles" + targetQuery,
                     "/user/details/roles/history" + targetQuery
                 })
        {
            var response = await _client.GetWithOptionsAsync(path, new GetOptions { Cookie = adminCookie },
                token: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await _getHtmlAsync(response);
            Assert.Contains($"edit:{tag}", html);
            Assert.Contains("role-token--edit", html);
            Assert.Contains("data-role-namespace=\"edit\"", html);
        }
    }

    [Fact]
    public async Task TestAdminUsersPage_ReflectsRoleChangeAndDeletion()
    {
        var target = _nextDetails();
        _ = await _signupAndGetCookieAsync(target);
        var oldTag = $"old-{Guid.NewGuid():N}";
        var newTag = $"new-{Guid.NewGuid():N}";
        await _grantRoleAsync(target.Email, (RoleNamespace.View, oldTag));
        var (_, adminCookie) = await _createAdminAsync();
        var oldFilter = "?role=" + Uri.EscapeDataString($"view:{oldTag}");
        var newFilter = "?role=" + Uri.EscapeDataString($"view:{newTag}");

        var oldDoc = await _getAdminUsersDocAsync(adminCookie, oldFilter);
        Assert.Contains(target.Email, _adminListedEmails(oldDoc));

        await _setUserRolesAsync(adminCookie, target.Email, $"view:{newTag}");
        oldDoc = await _getAdminUsersDocAsync(adminCookie, oldFilter);
        Assert.DoesNotContain(target.Email, _adminListedEmails(oldDoc));
        var newDoc = await _getAdminUsersDocAsync(adminCookie, newFilter);
        Assert.Contains(target.Email, _adminListedEmails(newDoc));

        var deleteResponse = await _client.PostProtectedFormAsync(
            "/user/details?user=" + Uri.EscapeDataString(target.Email),
            "value=Confirm delete".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["old_email"] = target.Email,
                ["cb_delete"] = "on"
            }, adminCookie, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, deleteResponse.StatusCode);

        newDoc = await _getAdminUsersDocAsync(adminCookie, newFilter);
        Assert.DoesNotContain(target.Email, _adminListedEmails(newDoc));
    }

    [Fact]
    public async Task TestUsage_IsShownForOwnPagesAndAdminQueries()
    {
        var target = _nextDetails();
        var targetCookie = await _signupAndGetCookieAsync(target);
        await using (var db = _dbFixture.CreateContext())
            await UsageSeed.SeedUsageAsync(db, target.Email, ["abc", "e\u0301"], [7],
                TestContext.Current.CancellationToken);
        var (_, adminCookie) = await _createAdminAsync();

        var ownHome = await _client.GetWithOptionsAsync("/user", new GetOptions { Cookie = targetCookie },
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ownHome.StatusCode);
        var ownHomeText = Loaders.LoadHtml(await _getHtmlAsync(ownHome)).DocumentNode.InnerText;
        Assert.Contains("Articles: 1", ownHomeText);
        Assert.Contains("Article characters: 5", ownHomeText);
        Assert.Contains("Article storage bytes: 6", ownHomeText);
        Assert.Contains("Media: 1", ownHomeText);
        Assert.Contains("Media storage bytes: 7", ownHomeText);

        var ownDetails = await _client.GetWithOptionsAsync("/user/details",
            new GetOptions { Cookie = targetCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ownDetails.StatusCode);
        var ownDetailsText = Loaders.LoadHtml(await _getHtmlAsync(ownDetails)).DocumentNode.InnerText;
        Assert.Contains("Article storage bytes: 6", ownDetailsText);

        var adminListDoc = await _getAdminUsersDocAsync(adminCookie);
        var targetNode = adminListDoc.DocumentNode.SelectSingleNode(
            $"//li[contains(@class, 'admin-user-entry') and .//h3[normalize-space(.)='{target.Email}']]");
        Assert.NotNull(targetNode);
        Assert.Contains("Article characters: 5", targetNode!.InnerText);
        Assert.Contains("Media storage bytes: 7", targetNode.InnerText);

        var targetQuery = "?user=" + Uri.EscapeDataString(target.Email);
        var adminDetails = await _client.GetWithOptionsAsync("/user/details" + targetQuery,
            new GetOptions { Cookie = adminCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, adminDetails.StatusCode);
        var adminDetailsText = Loaders.LoadHtml(await _getHtmlAsync(adminDetails)).DocumentNode.InnerText;
        Assert.Contains("Article storage bytes: 6", adminDetailsText);
        Assert.Contains("Media storage bytes: 7", adminDetailsText);
    }
}
