using CsSsg.Tooling;

namespace CsSsg.ConsoleLoader;

internal static class ApiKeyInstructions
{
    private static ApiKeySetupOptions Options(string configPath) => new(
        ToolName: "console-loader",
        ConfigPath: configPath,
        Description: "The console loader needs an API key. Its owner must have the roles below, "
            + "and the key must have the permits below.",
        ConfigExample: """
            server = "http://localhost:8888"

            [Login]
            apikey = "cssg_<prefix>_<secret>"

            [Logging]
            default = "Information"

            [[Dir]]
            path = "content/media"
            filter = "end:.png"
            type = "media"

            [[Dir]]
            path = "content/blog"
            filter = "end:.md"
            type = "content"
            """,
        RequiredRoles: ["special:create-media", "special:create-post"],
        RequiredPermits: ["media-uploads", "media-writes", "post-content-writes", "post-metadata-writes"],
        ProvisionUserArgs: "-d -e special:create-media,special:create-post",
        KeyName: "console-loader");

    internal static string Text(string configPath)
        => ApiKeySetupInstructions.Text(Options(configPath));

    internal static void Write(TextWriter writer, string configPath)
        => ApiKeySetupInstructions.Write(writer, Options(configPath));
}
