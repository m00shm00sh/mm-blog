using System.Net;

using CsSsg.Src.Db;
using CsSsg.Src.Post;
using static CsSsg.Src.Post.IManageCommand;

using CsSsg.Test.User;
using static CsSsg.Test.User.AdminRoleTestSupport;
using CsSsg.Test.HtmlApi.Http;
using static CsSsg.Test.HtmlApi.Http.RequestUtils;

namespace CsSsg.Test.HtmlApi.User;

public partial class ApiTests
{
    private async Task<string> _createPostAsync(string session, string title)
    {
        var response = await _client.PostProtectedFormAsync("/blog/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["title"] = title,
                ["contents"] = "# World"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return Contents.ComputeSlugName(title);
    }

    private async Task _setPostTagsAsync(string session, string slug, params string[] tags)
    {
        var response = await _client.PostProtectedFormAsync(
            $"/blog/{slug}/manage", "value=Change tags".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["visibility"] = PostVisibility.Tags.ToString().ToLowerInvariant(),
                ["tags"] = string.Join(" ", tags)
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private async Task _setUserRolesAsync(string adminSession, string email, string roles)
    {
        var response = await _client.PostProtectedFormAsync(
            $"/user/details?user={Uri.EscapeDataString(email)}", "value=Change roles".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["old_email"] = email,
                ["roles"] = roles
            }, adminSession, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task TestAdminUsers_RoleTagGrantsAndRevokesPostAccess()
    {
        var owner = _nextDetails();
        var reader = _nextDetails();
        var admin = _nextDetails();
        var ownerSession = await _signupAndGetCookieAsync(owner);
        var readerSession = await _signupAndGetCookieAsync(reader);
        var adminSession = await _signupAndGetCookieAsync(admin);

        var title = $"Hello _{Guid.NewGuid():N}";
        var slug = await _createPostAsync(ownerSession, title);
        await _setPostTagsAsync(ownerSession, slug, "T");

        var response = await _client.GetWithOptionsAsync($"/blog/{slug}",
            new GetOptions { Cookie = readerSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await _grantRoleAsync(admin.Email, (RoleNamespace.Special, TAG_ADMIN_USERS));
        adminSession = await _loginAndGetCookieAsync(admin);
        await _setUserRolesAsync(adminSession, reader.Email, "view:t");

        response = await _client.GetWithOptionsAsync($"/blog/{slug}",
            new GetOptions { Cookie = readerSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        readerSession = await _loginAndGetCookieAsync(reader);
        response = await _client.GetWithOptionsAsync($"/blog/{slug}",
            new GetOptions { Cookie = readerSession }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        await _setUserRolesAsync(adminSession, reader.Email, string.Empty);
        readerSession = await _loginAndGetCookieAsync(reader);
        response = await _client.GetWithOptionsAsync($"/blog/{slug}",
            new GetOptions { Cookie = readerSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestUserRolesPage_RequiresAuth()
    {
        var response = await _client.GetAsync("/user/details/roles",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestUserRolesPage_AllowsAnyAuthenticatedUser()
    {
        var viewer = _nextDetails();
        var target = _nextDetails();
        _ = await _signupAndGetCookieAsync(viewer);
        _ = await _signupAndGetCookieAsync(target);
        var viewerCookie = await _loginAndGetCookieAsync(viewer);

        var response = await _client.GetWithOptionsAsync(
            "/user/details/roles?user=" + Uri.EscapeDataString(target.Email),
            new GetOptions { Cookie = viewerCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var contents = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(target.Email, contents);
        Assert.Contains("view:public", contents);

        var selfResponse = await _client.GetWithOptionsAsync("/user/details/roles",
            new GetOptions { Cookie = viewerCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, selfResponse.StatusCode);
        var selfContents = await selfResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(viewer.Email, selfContents);
    }

    [Fact]
    public async Task TestUserRoleHistoryPage_AllowsSelfAndAdminButForbidsOtherUsers()
    {
        var admin = _nextDetails();
        var target = _nextDetails();
        var other = _nextDetails();
        _ = await _signupAndGetCookieAsync(target);
        _ = await _signupAndGetCookieAsync(other);
        _ = await _signupAndGetCookieAsync(admin);
        var otherCookie = await _loginAndGetCookieAsync(other);
        await _grantRoleAsync(admin.Email, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var adminCookie = await _loginAndGetCookieAsync(admin);

        var detailsUri = "/user/details?user=" + Uri.EscapeDataString(target.Email);
        var response = await _client.PostProtectedFormAsync(detailsUri, "value=Change roles".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["old_email"] = target.Email,
                ["roles"] = "view:history"
            }, adminCookie, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // the role change invalidated the target's previous cookie
        var targetCookie = await _loginAndGetCookieAsync(target);

        response = await _client.GetWithOptionsAsync("/user/details/roles/history",
            new GetOptions { Cookie = targetCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var contents = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("view:history", contents);

        var targetHistoryUri = "/user/details/roles/history?user=" + Uri.EscapeDataString(target.Email);
        response = await _client.GetWithOptionsAsync(targetHistoryUri,
            new GetOptions { Cookie = otherCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        response = await _client.GetWithOptionsAsync(targetHistoryUri,
            new GetOptions { Cookie = adminCookie }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
