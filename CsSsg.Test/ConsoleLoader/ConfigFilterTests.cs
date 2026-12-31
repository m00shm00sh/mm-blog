extern alias Loader;

using Loader::CsSsg.ConsoleLoader;

namespace CsSsg.Test.ConsoleLoader;

public class ConfigFilterTests
{
    [Fact]
    public async Task TestParse_AcceptsStringOrArrayFilters()
    {
        var path = $"console-loader-{Guid.NewGuid():N}.toml";
        await File.WriteAllTextAsync(path, """
            server = "http://example.test"
            [Login]
            apikey = "test-key"

            [[Dir]]
            path = "content/media"
            filter = "end:.png"
            type = "media"

            [[Dir]]
            path = "content/blog"
            filter = ["start:post-", "end:.md"]
            type = "content"

            [[Dir]]
            path = "content/all"
            type = "content"
            """, TestContext.Current.CancellationToken);
        try
        {
            var (config, loggerFactory) = Config.Parse(path);
            using (loggerFactory)
            {
                Assert.Equal(3, config.Dir.Length);
                Assert.Equal(["end:.png"], config.Dir[0].NameFilter!);
                Assert.Equal(["start:post-", "end:.md"], config.Dir[1].NameFilter!);
                Assert.Null(config.Dir[2].NameFilter);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
