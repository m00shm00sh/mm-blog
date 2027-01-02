extern alias Loader;

using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;

using CsSsg.Tooling;
using Loader::CsSsg.ConsoleLoader;
using Loader::CsSsg.ConsoleLoader.Worker;

namespace CsSsg.Test.ConsoleLoader;

public class MarkdownHandlerTests
{
    [Fact]
    public void TestRewriteMediaLinks_ResolvesSlugAndPreservesTitleSuffixAndCode()
    {
        const string markdown =
            """
            # Post

            ![Alt](../media/a.png?size=1#frag "title")

            `![Code](../media/a.png)`
            """;
        var resolutions = new Dictionary<string, AssetResolution>(StringComparer.OrdinalIgnoreCase)
        {
            ["a.png"] = AssetResolution.Success("resolved.png")
        };

        var result = MarkdownHandler.RewriteMediaLinks(markdown, resolutions);

        Assert.Empty(result.FailedAssets);
        Assert.Contains("![Alt](/media/resolved.png?size=1#frag \"title\")", result.Markdown);
        Assert.Contains("`![Code](../media/a.png)`", result.Markdown);
    }

    [Fact]
    public void TestRewriteMediaLinks_ReportsFailedAsset()
    {
        const string markdown = "![Alt](../media/missing.png)";
        var resolutions = new Dictionary<string, AssetResolution>(StringComparer.OrdinalIgnoreCase)
        {
            ["missing.png"] = AssetResolution.Failed()
        };

        var result = MarkdownHandler.RewriteMediaLinks(markdown, resolutions);

        Assert.Equal(["missing.png"], result.FailedAssets);
        Assert.Equal(markdown, result.Markdown);
    }

    [Fact]
    public void TestRewriteMediaLinks_DoesNotRewriteLabelContainingTarget()
    {
        const string markdown = "[see ../media/a.png here](../media/a.png)";
        var resolutions = new Dictionary<string, AssetResolution>(StringComparer.OrdinalIgnoreCase)
        {
            ["a.png"] = AssetResolution.Success("resolved.png")
        };

        var result = MarkdownHandler.RewriteMediaLinks(markdown, resolutions);

        Assert.Empty(result.FailedAssets);
        Assert.Equal("[see ../media/a.png here](/media/resolved.png)", result.Markdown);
    }

    [Fact]
    public void TestRewriteMediaLinks_RewritesBothTargetsInNestedImageLink()
    {
        const string markdown = "[![Alt](../media/a.png)](../media/a.png)";
        var resolutions = new Dictionary<string, AssetResolution>(StringComparer.OrdinalIgnoreCase)
        {
            ["a.png"] = AssetResolution.Success("resolved.png")
        };

        var result = MarkdownHandler.RewriteMediaLinks(markdown, resolutions);

        Assert.Empty(result.FailedAssets);
        Assert.Equal("[![Alt](/media/resolved.png)](/media/resolved.png)", result.Markdown);
    }

    [Fact]
    public void TestRewriteMediaLinks_RewritesReferenceDefinitions()
    {
        const string markdown = "![Alt][ref]\n\n[ref]: ../media/a.png";
        var resolutions = new Dictionary<string, AssetResolution>(StringComparer.OrdinalIgnoreCase)
        {
            ["a.png"] = AssetResolution.Success("resolved.png")
        };

        var result = MarkdownHandler.RewriteMediaLinks(markdown, resolutions);

        Assert.Empty(result.FailedAssets);
        Assert.Equal("![Alt][ref]\n\n[ref]: /media/resolved.png", result.Markdown);

        var failed = MarkdownHandler.RewriteMediaLinks("![Alt][ref]\n\n[ref]: ../media/missing.png",
            new Dictionary<string, AssetResolution>(StringComparer.OrdinalIgnoreCase)
            {
                ["missing.png"] = AssetResolution.Failed()
            });
        Assert.Equal(["missing.png"], failed.FailedAssets);
    }

    [Fact]
    public void TestBuildUploads_DetectsCollisionBeforeUpload()
    {
        using var directory = new TempDirectory();
        var first = directory.WriteFile("one/asset.png", "a");
        var second = directory.WriteFile("two/asset.png", "b");

        var exception = Assert.Throws<SlugCollisionException>(
            () => LoadRunner.BuildUploads([first, second]));

        Assert.Contains("asset.png", exception.Message);
        Assert.Contains(first, exception.Message);
        Assert.Contains(second, exception.Message);
    }

    [Fact]
    public async Task TestPrepareContent_PrunesFailedAssetPostsAndRewritesSuccesses()
    {
        using var directory = new TempDirectory();
        var success = directory.WriteFile("blog/success.md",
            "# Success\n\n![Image](../media/a.png)");
        var failed = directory.WriteFile("blog/failed.md",
            "# Failed\n\n![Image](../media/b.png)");
        var resolutions = new Dictionary<string, AssetResolution>(StringComparer.OrdinalIgnoreCase)
        {
            ["a.png"] = AssetResolution.Success("resolved-a.png"),
            ["b.png"] = AssetResolution.Failed()
        };

        var (posts, errors) = await LoadRunner.PrepareContentAsync([success, failed], resolutions,
            TestContext.Current.CancellationToken);

        var post = Assert.Single(posts);
        Assert.Equal(success, post.File);
        Assert.Contains("/media/resolved-a.png", post.Contents.Body);
        var error = Assert.Single(errors);
        Assert.Equal(failed, error.File);
        Assert.Contains("b.png", error.Error);
    }

    [Fact]
    public async Task TestLoadRunner_UploadsMediaBeforeContent()
    {
        using var directory = new TempDirectory();
        var media = directory.WriteFile("media/a.png", "data");
        var content = directory.WriteFile("blog/post.md",
            "# Post\n\n![Image](../media/a.png)");
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        http.BaseAddress = new Uri("http://loader.test");
        var loggerFactory = NullLoggerFactory.Instance;
        var client = new BulkApiClient(loggerFactory, http);
        var runner = new LoadRunner(loggerFactory, client);

        await runner.RunAsync([(media, DateTime.UtcNow)], [(content, DateTime.UtcNow)],
            TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                "/api/v1/bulk/media/upsert",
                "/api/v1/bulk/media/tags",
                "/api/v1/bulk/blog/upsert",
                "/api/v1/bulk/blog/tags"
            ],
            handler.Paths);
    }

    private sealed class TempDirectory : IDisposable
    {
        private string Path { get; } = Directory.CreateTempSubdirectory("csssg-loader-").FullName;

        internal string WriteFile(string relativePath, string contents)
        {
            var path = System.IO.Path.Combine(Path, relativePath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var isMediaUpsert = path.EndsWith("/media/upsert", StringComparison.Ordinal);
            var isBlogUpsert = path.EndsWith("/blog/upsert", StringComparison.Ordinal);
            var data = isMediaUpsert
                ? """{"slug":"a.png"}"""
                : isBlogUpsert ? """{"slug":"post"}""" : "null";
            var status = isMediaUpsert ? 201 : isBlogUpsert ? 200 : 204;
            var body = $$"""
                         {
                           "summary": { "total": 1, "succeeded": 1, "failed": 0 },
                           "results": [
                             { "index": 0, "id": "item-0", "status": {{status}}, "data": {{data}} }
                           ]
                         }
                         """;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }
}
