using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;

using CsSsg.Src.Auth;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.Search;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Post;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl
{
    private static void AddBlogSearchJsonRoute(RouteGroupBuilder apiGroup)
    {
        apiGroup.MapGet(SEARCH_PATH, SearchPostsJsonAsync)
            .UseApiKeyOrJwtAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewPosts)
            .Produces<PostSearchResponse>()
            .Produces(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> SearchPostsJsonAsync(
        ClaimsPrincipal? auth, PostSearchService search, CancellationToken token,
        [FromQuery] string? q = null, [FromQuery] int limit = 0,
        [FromQuery(Name = "from")] string? cursor = null)
    {
        var result = await search.SearchAsync(auth, q, limit, cursor, token);
        return result.Match<IResult>(
            TypedResults.Ok<PostSearchResponse>,
            FailureExtensions.AsResult);
    }
}
