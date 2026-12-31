using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

using CsSsg.Tooling;

namespace CsSsg.ConsoleLoader;

internal record struct ParsedConfig(string Server, Login Login, DirCommand[] Dir, FileCommand[] File);

internal record struct Login(string ApiKey);

internal record struct DirCommand(string Path, string? NameFilter, Type Type);

internal enum Type
{
    Content,
    Media
}

internal record struct FileCommand(string Path, Type Type);

internal static class Config
{
    internal static (ParsedConfig, ILoggerFactory) Parse(string configFilePath)
    {
        var c = CliConfiguration.LoadToml(configFilePath);
        var parsed = c.Get<ParsedConfig>();
        if (string.IsNullOrWhiteSpace(parsed.Login.ApiKey))
        {
            throw new InvalidOperationException(
                "console-loader.toml: [Login] apikey is required and must be non-empty");
        }

        parsed = parsed with { Login = new Login(parsed.Login.ApiKey.Trim()) };
        var factory = CliConfiguration.CreateLoggerFactory(c);
        return (parsed, factory);
    }
}
