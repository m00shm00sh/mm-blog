using System.Globalization;

using Microsoft.Extensions.Logging;

using CsSsg.Tooling;

namespace CsSsg.StaticLoader;

internal record struct ParsedConfig(string Server, Login Login, int BatchSize);

internal record struct Login(string ApiKey);

internal static class Config
{
    internal const int DefaultBatchSize = 50;

    internal static (ParsedConfig Config, ILoggerFactory LoggerFactory) Parse(string configFilePath)
    {
        var configuration = CliConfiguration.LoadToml(configFilePath);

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
        var loggerFactory = CliConfiguration.CreateLoggerFactory(configuration);
        return (parsed, loggerFactory);
    }
}
