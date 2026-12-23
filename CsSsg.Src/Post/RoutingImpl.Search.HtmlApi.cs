using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;

using CsSsg.Src.Auth;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.Search;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Slices.Post;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Post;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl
{
    private static void AddBlogSearchHtmlRoute(WebApplication app)
    {
        app.MapGet(SEARCH_PATH, SearchPostsHtmlAsync)
            .UseCookieAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewPosts);
    }

    private static async Task<IResult> SearchPostsHtmlAsync(
        ClaimsPrincipal? auth, PostSearchService search, CancellationToken token,
        [FromQuery] string? q = null, [FromQuery] int limit = 0,
        [FromQuery(Name = "from")] string? cursor = null)
    {
        var result = await search.SearchAsync(auth, q, limit, cursor, token);
        return result.Match<IResult>(
            response =>
            {
                var entries = response.Results
                    .Select(hit => new SearchResultEntry(
                        hit.Title,
                        LinkForName(hit.Slug),
                        hit.AuthorHandle,
                        hit.Tags,
                        hit.LastModified,
                        hit.RevisionCount))
                    .ToList();
                var header = _makeHeader(auth?.TryGetUid().HasValue ?? false) with
                {
                    SearchQuery = response.Query
                };
                var viewModel = new SearchResults(
                    header,
                    response.Query,
                    entries,
                    BuildSearchNextPageUrl(response.Query, response.Next, limit));
                return TypedResults.RazorSlice<SearchResultsView, SearchResults>(viewModel);
            },
            failure => failure.AsResult());
    }

    private static string? BuildSearchNextPageUrl(string query, string? nextCursor, int limit)
    {
        if (nextCursor is null)
            return null;
        var url = $"{SEARCH_PATH}?q={Uri.EscapeDataString(query)}" +
                  $"&from={Uri.EscapeDataString(nextCursor)}";
        if (limit > 0)
            url += $"&limit={limit.ToString(CultureInfo.InvariantCulture)}";
        return url;
    }
}
