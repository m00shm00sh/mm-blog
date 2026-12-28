using System.Net;

using CsSsg.Src.Db;
using CsSsg.Src.User;

using CsSsg.Test.Fixtures;
using CsSsg.Test.HtmlApi.Http;
using CsSsg.Test.User;
using static CsSsg.Test.HtmlApi.Http.RequestUtils;

namespace CsSsg.Test.HtmlApi.Fixture;

internal static class StaticTestSupport
{
    private static int _userCounter;

    private static Request NextUserDetails()
    {
        var next = Interlocked.Increment(ref _userCounter);
        return new Request($"{next:00}@test!static", $"teststatic{next}");
    }

    internal static async Task<(Request User, string Session)> SignupAsync(HttpClient client)
    {
        var user = NextUserDetails();
        var response = await client.PostProtectedFormAsync(
            "/auth/login", "name=signupButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["email"] = user.Email,
                ["password"] = user.Password
            }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var session = response.TryGetSessionCookie();
        Assert.NotNull(session);
        return (user, session);
    }

    internal static async Task<(Request User, string Session)> SignupAdminAsync(HttpClient client,
        PostgresFixture dbFixture, bool tinyUploadLimit = false)
    {
        var (user, _) = await SignupAsync(client);
        await using (var db = dbFixture.CreateContext())
        {
            await AdminRoleTestSupport.GrantRoleAsync(db, user.Email,
                (RoleNamespace.Special, AdminRoleTestSupport.TAG_ADMIN_CONTENT),
                TestContext.Current.CancellationToken);
            if (tinyUploadLimit)
                await AdminRoleTestSupport.GrantRoleAsync(db, user.Email,
                    (RoleNamespace.Special, "big-upload/1"), TestContext.Current.CancellationToken);
        }
        var response = await client.PostProtectedFormAsync(
            "/auth/login", "name=loginButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["email"] = user.Email,
                ["password"] = user.Password
            }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var session = response.TryGetSessionCookie();
        Assert.NotNull(session);
        return (user, session);
    }
}
