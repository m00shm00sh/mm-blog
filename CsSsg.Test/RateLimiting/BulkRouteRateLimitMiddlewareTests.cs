using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

using CsSsg.Src.Bulk;
using CsSsg.Src.RateLimiting;

using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.RateLimiting;

public class BulkRouteRateLimitMiddlewareTests
{
    private const string RouteKey = "POST /api/v1/bulk/blog/create";

    [Fact]
    public async Task Invoke_CallsNextWhenRateLimitingDisabled()
    {
        var options = new RateLimitOptions { Enabled = false };
        var context = ContextWithMetadata();
        var called = false;
        var middleware = Middleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, new InMemoryRateLimitGate(), options,
            DefaultRateLimitSubjectResolver.Instance, TestMetrics.Create());

        Assert.True(called);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task Invoke_CallsNextWhenEndpointHasNoBulkMetadata()
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        var called = false;
        var middleware = Middleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, new InMemoryRateLimitGate(), new RateLimitOptions(),
            DefaultRateLimitSubjectResolver.Instance, TestMetrics.Create());

        Assert.True(called);
    }

    [Fact]
    public async Task Invoke_ConsumesOneRoutePermitPerRequestAndRejectsAfterExhaustion()
    {
        var options = new RateLimitOptions();
        var gate = new InMemoryRateLimitGate(new FixedTimeProvider(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var resolver = new RecordingSubjectResolver();
        var metrics = TestMetrics.Create();
        using var capture = new LongMetricCapture(metrics);
        var middleware = Middleware(_ => Task.CompletedTask);

        var first = ContextWithMetadata();
        await middleware.InvokeAsync(first, gate, options, resolver, metrics);
        Assert.Equal(StatusCodes.Status200OK, first.Response.StatusCode);
        Assert.Equal(1, resolver.Calls);
        Assert.Equal(RateLimitBuckets.Unmatched, resolver.LastBucket);
        Assert.Empty(capture.Measurements);

        var second = ContextWithMetadata();
        second.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(second, gate, options, resolver, metrics);

        Assert.Equal(StatusCodes.Status429TooManyRequests, second.Response.StatusCode);
        Assert.Equal("60", second.Response.Headers.RetryAfter.ToString());
        second.Response.Body.Position = 0;
        using var payload = await JsonDocument.ParseAsync(second.Response.Body,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("rate_limit_exceeded", payload.RootElement.GetProperty("error").GetString());
        Assert.Contains(capture.Measurements, m => m.Instrument == "csssg.rate_limit.rejections" && m.Value == 1);
    }

    private static BulkRouteRateLimitMiddleware Middleware(RequestDelegate next) => new(next);

    private static DefaultHttpContext ContextWithMetadata(BulkApiMetadata? metadata = null)
    {
        metadata ??= new BulkApiMetadata(RouteKey, RateLimitBuckets.PostContentWrites, 1, 1, 60);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider()
        };
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        context.SetEndpoint(new Endpoint(
            requestDelegate: null,
            new EndpointMetadataCollection(metadata),
            displayName: "bulk-test"));
        return context;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingSubjectResolver : IRateLimitSubjectResolver
    {
        public int Calls { get; private set; }
        public string? LastBucket { get; private set; }

        public RateLimitSubject Resolve(HttpContext context, string bucket)
        {
            Calls++;
            LastBucket = bucket;
            return new RateLimitSubject("test-subject", RateLimitTier.Standard);
        }
    }
}
