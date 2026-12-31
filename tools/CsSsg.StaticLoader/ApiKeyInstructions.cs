using CsSsg.Tooling;

namespace CsSsg.StaticLoader;

internal static class ApiKeyInstructions
{
    private static ApiKeySetupOptions Options(string configPath) => new(
        ToolName: "static-loader",
        ConfigPath: configPath,
        Description: "The static loader needs an API key. Its owner must have the roles below, "
            + "and the key must have the permits below.",
        ConfigExample: """
            server = "http://localhost:8888"
            # batch_size = 50

            [Login]
            apikey = "cssg_<prefix>_<secret>"

            [Logging]
            default = "Information"
            """,
        RequiredRoles: ["special:admin-content"],
        RequiredPermits: ["static-uploads"],
        ProvisionUserArgs: "-d -e special:admin-content",
        KeyName: "static-loader");

    internal static string Text(string configPath)
        => ApiKeySetupInstructions.Text(Options(configPath));

    internal static void Write(TextWriter writer, string configPath)
        => ApiKeySetupInstructions.Write(writer, Options(configPath));
}
