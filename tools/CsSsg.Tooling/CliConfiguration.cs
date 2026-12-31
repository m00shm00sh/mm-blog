using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tommy.Extensions.Configuration;

namespace CsSsg.Tooling;

/// <summary>
/// Shared TOML configuration and logging bootstrap for command-line tools.
/// </summary>
public static class CliConfiguration
{
    public static IConfiguration LoadToml(string configFilePath)
    {
        if (!File.Exists(configFilePath))
            throw new FileNotFoundException($"configuration file not found: {configFilePath}", configFilePath);

        var builder = new ConfigurationBuilder();
        builder.SetBasePath(Directory.GetCurrentDirectory());
        builder.AddTomlFile(configFilePath);
        builder.AddEnvironmentVariables();
        return builder.Build();
    }

    public static ILoggerFactory CreateLoggerFactory(IConfiguration configuration)
        => LoggerFactory.Create(builder =>
        {
            builder.AddConfiguration(configuration.GetSection("Logging"));
            builder.AddConsole();
            builder.AddDebug();
        });
}
