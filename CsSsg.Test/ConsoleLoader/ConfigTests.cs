extern alias Loader;

using Loader::CsSsg.ConsoleLoader;

namespace CsSsg.Test.ConsoleLoader;

public class ConfigTests
{
    [Fact]
    public async Task TestParse_AllowsMissingApiKeyForInstructionsAndTrimsKey()
    {
        var path = $"console-loader-{Guid.NewGuid():N}.toml";
        try
        {
            await File.WriteAllTextAsync(path, """
                server = "http://example.test"
                [Login]
                apikey = "  test-key  "
                [Logging]
                default = "Information"
                """, TestContext.Current.CancellationToken);
            var (config, loggerFactory) = Config.Parse(path);
            using (loggerFactory)
            {
                Assert.Equal("http://example.test", config.Server);
                Assert.Equal("test-key", config.Login.ApiKey);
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
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TestParse_MissingFileThrows()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => Task.FromResult(
            Config.Parse($"missing-console-loader-{Guid.NewGuid():N}.toml")));
    }

    [Fact]
    public void TestApiKeyInstructions_IncludesRolesPermitsAndRoutes()
    {
        var text = ApiKeyInstructions.Text("console-loader.toml");
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        Assert.Contains("console-loader.toml", text);
        Assert.Contains("  - special:create-media", lines);
        Assert.Contains("  - special:create-post", lines);
        Assert.Contains("  - media-uploads", lines);
        Assert.Contains("  - media-writes", lines);
        Assert.Contains("  - post-content-writes", lines);
        Assert.Contains("  - post-metadata-writes", lines);
        Assert.Contains("/api/v1/user/api-keys", text);
        Assert.Contains("tools/CsSsg.AdminCli", text);
    }
}
