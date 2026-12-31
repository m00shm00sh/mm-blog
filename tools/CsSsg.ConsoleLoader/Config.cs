using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

using CsSsg.Tooling;

namespace CsSsg.ConsoleLoader;

internal record struct ParsedConfig(string Server, Login Login, DirCommand[] Dir, FileCommand[] File);

internal record struct Login(string ApiKey);

internal record struct DirCommand(string Path, string[]? NameFilter, Type Type);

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
        var apiKey = c["Login:apikey"]?.Trim() ?? string.Empty;
        var dirs = _parseDirs(c.GetSection("Dir"));
        var files = c.GetSection("File").Get<FileCommand[]>() ?? [];
        var parsed = new ParsedConfig(c["server"] ?? string.Empty, new Login(apiKey), dirs, files);
        var factory = CliConfiguration.CreateLoggerFactory(c);
        return (parsed, factory);
    }

    private static DirCommand[] _parseDirs(IConfigurationSection dirSection)
    {
        var dirs = new List<DirCommand>();
        foreach (var section in dirSection.GetChildren())
        {
            var path = section["path"];
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException($"Dir entry '{section.Key}' is missing path");
            var typeText = section["type"];
            if (string.IsNullOrWhiteSpace(typeText)
                || !Enum.TryParse<Type>(typeText, ignoreCase: true, out var type)
                || !Enum.IsDefined(type))
            {
                throw new InvalidDataException(
                    $"Dir entry '{section.Key}' has invalid type: {typeText}");
            }

            dirs.Add(new DirCommand(path, _parseFilters(section.GetSection("filter")), type));
        }

        return [.. dirs];
    }

    private static string[]? _parseFilters(IConfigurationSection filterSection)
    {
        if (filterSection.Value is { } scalar)
            return string.IsNullOrWhiteSpace(scalar) ? null : [scalar];

        var filters = filterSection.GetChildren()
            .OrderBy(child => int.TryParse(child.Key, out var index) ? index : int.MaxValue)
            .Select(child => child.Value ?? string.Empty)
            .ToArray();
        if (filters.Length == 0)
            return null;
        return filters.Any(string.IsNullOrWhiteSpace)
            ? throw new InvalidDataException("Dir filter entries must be non-empty")
            : filters;
    }
}
