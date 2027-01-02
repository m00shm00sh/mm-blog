using System.Net;

using PostVisibility = CsSsg.Src.Post.IManageCommand.PostVisibility;

namespace CsSsg.Test.SharedTypes;

public static class HttpEndpointTestData
{
    private static readonly (PostVisibility Value, bool IsListed)[] VisibilityCases =
    [
        (PostVisibility.Public, true),
        (PostVisibility.Unlisted, false),
    ];

    public static IEnumerable<object[]> PublicViewCases()
    {
        yield return [false, HttpStatusCode.OK];
        yield return [true, HttpStatusCode.Forbidden];
    }

    public static IEnumerable<object[]> ConditionalViewCases()
    {
        yield return [false, HttpStatusCode.NotModified];
        yield return [true, HttpStatusCode.Forbidden];
    }

    public static IEnumerable<object[]> VisibilityValues()
    {
        foreach (var visibilityCase in VisibilityCases)
            yield return [visibilityCase.Value];
    }

    public static IEnumerable<object[]> VisibilityListingCases()
    {
        foreach (var visibilityCase in VisibilityCases)
            yield return [visibilityCase.Value, visibilityCase.IsListed];
    }

    public static IEnumerable<object[]> InvalidRevisionNumbers()
    {
        yield return [-1];
        yield return [2];
    }
}
