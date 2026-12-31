extern alias StaticLoader;

using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;

using CsSsg.Tooling;
using StaticLoader::CsSsg.StaticLoader;
using StaticLoader::CsSsg.StaticLoader.Worker;

namespace CsSsg.Test.StaticLoader;

public class StaticLoaderTests
{
    [Fact]
    public async Task TestConfig_ParsesTomlAndAllowsMissingApiKeyForInstructions()
    {
        var path = $"static-loader-{Guid.NewGuid():N}.toml";
        await File.WriteAllTextAsync(path, """
            server = "http://example.test"
            batch_size = 7

            [Login]
            apikey = "  test-key  "

            [Logging]
            default = "Information"
            """, TestContext.Current.CancellationToken);
        try
        {
            var (config, loggerFactory) = Config.Parse(path);
            using (loggerFactory)
            {
                Assert.Equal("http://example.test", config.Server);
                Assert.Equal("test-key", config.Login.ApiKey);
                Assert.Equal(7, config.BatchSize);
            }

            await File.WriteAllTextAsync(path, """
                server = "http://example.test"
                [Login]
                apikey = ""
                """, TestContext.Current.CancellationToken);
            var (blankConfig, blankLoggerFactory) = Config.Parse(path);
            using (blankLoggerFactory)
            {
                Assert.Equal("", blankConfig.Login.ApiKey);
                Assert.Equal(Config.DefaultBatchSize, blankConfig.BatchSize);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TestConfig_RejectsMissingFileServerAndInvalidBatchSize()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => Task.FromResult(Config.Parse("missing-static-loader.toml")));

        var path = $"static-loader-{Guid.NewGuid():N}.toml";
        try
        {
            await File.WriteAllTextAsync(path, """
                [Login]
                apikey = "key"
                """, TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Config.Parse(path)));

            await File.WriteAllTextAsync(path, """
                server = "http://example.test"
                batch_size = 0
                [Login]
                apikey = "key"
                """, TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Config.Parse(path)));

            await File.WriteAllTextAsync(path, """
                server = "http://example.test"
                batch_size = "not-a-number"
                [Login]
                apikey = "key"
                """, TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Config.Parse(path)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TestApiKeyInstructions_IncludesRolePermitAndConfigPath()
    {
        var text = ApiKeyInstructions.Text("custom-loader.toml");
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        Assert.Contains("custom-loader.toml", text);
        Assert.Contains("  - special:admin-content", lines);
        Assert.Contains("  - static-uploads", lines);
        Assert.Contains("/api/v1/user/api-keys", text);
        Assert.Contains("CsSsg.AdminCli", text);
    }

    [Fact]
    public async Task TestPlanner_DerivesSlugsAndRejectsCollisionsAndMissingFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "csssg-static-loader-tests-" + Guid.NewGuid().ToString("N"));
        var firstDir = Path.Combine(root, "one");
        var secondDir = Path.Combine(root, "two");
        Directory.CreateDirectory(firstDir);
        Directory.CreateDirectory(secondDir);
        var first = Path.Combine(firstDir, "site.css");
        var second = Path.Combine(secondDir, "site.css");
        var script = Path.Combine(root, "app.js");
        try
        {
            await File.WriteAllTextAsync(first, "body{}", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(second, "body{}", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(script, "console.log(1)", TestContext.Current.CancellationToken);

            var uploads = StaticUploadPlanner.Build([first, script]);
            Assert.Equal(2, uploads.Count);
            Assert.Equal(new StaticUpload("static-0", "site.css", first, "site.css", "text/css"), uploads[0]);
            Assert.Equal("app.js", uploads[1].Slug);
            Assert.Equal("static-1", uploads[1].Id);
            Assert.False(string.IsNullOrWhiteSpace(uploads[1].ContentType));

            var collision = Assert.Throws<SlugCollisionException>(() => StaticUploadPlanner.Build([first, second]));
            Assert.Contains("site.css", collision.Message);
            await Assert.ThrowsAsync<FileNotFoundException>(() => Task.FromResult(
                StaticUploadPlanner.Build([Path.Combine(root, "missing.css")])));
            await Assert.ThrowsAsync<ArgumentException>(() => Task.FromResult(
                StaticUploadPlanner.Build([])));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TestClientAndRunner_UploadsMultipartAndReportsSuccess()
    {
        var root = Path.Combine(Path.GetTempPath(), "csssg-static-loader-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "site.css");
        await File.WriteAllTextAsync(path, "body{color:red}", TestContext.Current.CancellationToken);
        try
        {
            string? capturedBody = null;
            string? capturedKey = null;
            Uri? capturedUri = null;
            var handler = new StubHandler(async request =>
            {
                capturedUri = request.RequestUri;
                capturedKey = request.Headers.GetValues("X-Api-Key").Single();
                capturedBody = await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"summary":{"total":1,"succeeded":1,"failed":0},
                         "results":[{"index":0,"id":"static-0","status":201,
                                     "data":{"slug":"site.css","created":true}}]}
                        """, Encoding.UTF8, "application/json")
                };
            });
            using var httpClient = CreateHttpClient(handler, apiKey: "test-key");
            using var loggerFactory = LoggerFactory.Create(_ => { });
            var client = new BulkApiClient(loggerFactory, httpClient);
            var runner = new StaticUploadRunner(loggerFactory, client, batchSize: 10);
            var uploads = StaticUploadPlanner.Build([path]);
            var outcomes = await client.PostBulkStaticUpsertAsync(uploads, TestContext.Current.CancellationToken);
            Assert.True(Assert.Single(outcomes).Success);
            // reset captured response count for runner call? handler returns same response
            var failures = await runner.RunAsync(uploads, TestContext.Current.CancellationToken);

            Assert.Equal(0, failures);
            Assert.Equal(new Uri("http://example.test/api/v1/bulk/static/upsert"), capturedUri);
            Assert.Equal("test-key", capturedKey);
            Assert.Contains("name=manifest", capturedBody);
            Assert.Contains("\"slug\":\"site.css\"", capturedBody);
            Assert.Contains("filename=site.css", capturedBody);
            Assert.Contains("Content-Type: text/css", capturedBody);
            Assert.Contains("body{color:red}", capturedBody);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TestClientAndRunner_ReportsPerItemAndWholeRequestFailures()
    {
        var path = Path.Combine(Path.GetTempPath(), "csssg-static-loader-" + Guid.NewGuid().ToString("N") + ".css");
        await File.WriteAllTextAsync(path, "body{}", TestContext.Current.CancellationToken);
        try
        {
            var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"summary":{"total":1,"succeeded":0,"failed":1},
                     "results":[{"index":0,"id":"static-0","status":403,
                                 "error":{"code":"not_permitted","message":"not permitted"}}]}
                    """, Encoding.UTF8, "application/json")
            }));
            using var httpClient = CreateHttpClient(handler);
            using var loggerFactory = LoggerFactory.Create(_ => { });
            var client = new BulkApiClient(loggerFactory, httpClient);
            var runner = new StaticUploadRunner(loggerFactory, client, batchSize: 1);
            var uploads = StaticUploadPlanner.Build([path]);

            Assert.Equal(1, await runner.RunAsync(uploads, TestContext.Current.CancellationToken));

            var failingHandler = new StubHandler(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("missing permit static-uploads")
                }));
            using var failingHttpClient = CreateHttpClient(failingHandler);
            var failingClient = new BulkApiClient(loggerFactory, failingHttpClient);
            var failingRunner = new StaticUploadRunner(loggerFactory, failingClient, batchSize: 1);
            Assert.Equal(1, await failingRunner.RunAsync(uploads, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler handler, string? apiKey = null)
    {
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://example.test")
        };
        if (apiKey is not null)
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
            => responder(request);
    }
}
