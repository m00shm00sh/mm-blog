using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

using CsSsg.Src.ApiKeys;
using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.RateLimiting;
using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.ApiKeys;

public class BulkOperationLimitFilterTests
{
    [Fact]
    public async Task TestFilter_RejectsPayloadAbovePermitCap()
    {
        var context = _context(maxBatchSize: 2);
        var filterContext = new TestEndpointFilterInvocationContext(context);
        filterContext.Arguments.Add(new List<int> { 1, 2, 3 });

        var result = await new BulkOperationLimitFilter<int>().InvokeAsync(filterContext,
            _ => ValueTask.FromResult<object?>("next"));

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
    }

    [Fact]
    public async Task TestFilter_AllowsPayloadAtOrBelowCap()
    {
        var context = _context(maxBatchSize: 3);
        var filterContext = new TestEndpointFilterInvocationContext(context);
        filterContext.Arguments.Add(new List<int> { 1, 2, 3 });

        var result = await new BulkOperationLimitFilter<int>().InvokeAsync(filterContext,
            _ => ValueTask.FromResult<object?>("next"));

        Assert.Equal("next", result);
    }

    [Fact]
    public async Task TestFilter_SkipsRequestsWithoutApiKeyOrCap()
    {
        var noKey = new DefaultHttpContext();
        var noKeyContext = new TestEndpointFilterInvocationContext(noKey);
        noKeyContext.Arguments.Add(new List<int> { 1, 2, 3 });
        Assert.Equal("next", await new BulkOperationLimitFilter<int>().InvokeAsync(noKeyContext,
            _ => ValueTask.FromResult<object?>("next")));

        var noCapContext = _context(maxBatchSize: null);
        var noCapFilterContext = new TestEndpointFilterInvocationContext(noCapContext);
        noCapFilterContext.Arguments.Add(new List<int> { 1, 2, 3 });
        Assert.Equal("next", await new BulkOperationLimitFilter<int>().InvokeAsync(noCapFilterContext,
            _ => ValueTask.FromResult<object?>("next")));
    }

    private static DefaultHttpContext _context(int? maxBatchSize)
    {
        var context = new DefaultHttpContext
        {
            User = new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity(ApiKeyAuthenticationDefaults.Scheme))
        };
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(
                new EnableRateLimitingAttribute(RateLimitBuckets.BulkListing)),
            "bulk-test"));
        context.Items[ApiKeyContext.ItemKey] = new ApiKeyContext(
            Guid.NewGuid(),
            "test",
            "cssg_test",
            Guid.NewGuid(),
            new Dictionary<string, ApiKeyPermitPolicy>(StringComparer.OrdinalIgnoreCase)
            {
                [RateLimitBuckets.BulkListing] = new(
                    RateLimitBuckets.BulkListing,
                    ApiKeyPermitMode.Limit,
                    10,
                    60,
                    maxBatchSize)
            });
        return context;
    }
}
