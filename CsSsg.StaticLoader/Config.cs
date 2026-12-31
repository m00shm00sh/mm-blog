using System.Globalization;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tommy.Extensions.Configuration;

namespace CsSsg.StaticLoader;

internal record struct ParsedConfig(string Server, Login Login, int BatchSize);

internal record struct Login(string ApiKey);

internal static class Config
{
    internal const int DefaultBatchSize = 50;

    internal static (ParsedConfig Config, ILoggerFactory LoggerFactory) Parse(string configFilePath)
    {
        if (!File.Exists(configFilePath))
            throw new FileNotFoundException($"configuration file not found: {configFilePath}", configFilePath);

        var builder = new ConfigurationBuilder();
        builder.SetBasePath(Directory.GetCurrentDirectory());
        builder.AddTomlFile(configFilePath);
        builder.AddEnvironmentVariables();
        var configuration = builder.Build();

        var server = configuration["server"]?.Trim();
        if (string.IsNullOrWhiteSpace(server))
            throw new InvalidDataException($"{configFilePath}: server is required");

        var apiKey = configuration["Login:apikey"]?.Trim() ?? string.Empty;
        var batchSize = DefaultBatchSize;
        var batchSizeText = configuration["batch_size"];
        if (!string.IsNullOrWhiteSpace(batchSizeText)
            && (!int.TryParse(batchSizeText, NumberStyles.None, CultureInfo.InvariantCulture, out batchSize)
                || batchSize <= 0))
        {
            throw new InvalidDataException(
                $"{configFilePath}: batch_size must be a positive integer");
        }

        var parsed = new ParsedConfig(server, new Login(apiKey), batchSize);
        var loggerFactory = LoggerFactory.Create(logger =>
        {
            logger.AddConfiguration(configuration.GetSection("Logging"));
            logger.AddConsole();
            logger.AddDebug();
        });
        return (parsed, loggerFactory);
    }
}
