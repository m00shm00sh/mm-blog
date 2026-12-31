using Microsoft.Extensions.Logging;

using CsSsg.ConsoleLoader;
using CsSsg.ConsoleLoader.Worker;
using CsSsg.Tooling;
using LoaderType = CsSsg.ConsoleLoader.Type;

return await RunAsync();

static async Task<int> RunAsync()
{
    CancellationTokenSource canceller = new();
    Console.CancelKeyPress += (_, e) =>
    {
        canceller.Cancel();
        e.Cancel = true;
    };

    const string configPath = "console-loader.toml";
    ParsedConfig config;
    ILoggerFactory loggerFactory;
    try
    {
        (config, loggerFactory) = Config.Parse(configPath);
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        if (ex is FileNotFoundException)
            ApiKeyInstructions.Write(Console.Error, configPath);
        return 2;
    }

    using var loggerScope = loggerFactory;
    if (string.IsNullOrWhiteSpace(config.Login.ApiKey))
    {
        ApiKeyInstructions.Write(Console.Error, configPath);
        return 2;
    }

    var client = new BulkApiClient(loggerFactory, config.Login.ApiKey, config.Server, "csssg-consoleloader/0");
    var mediaFiles = await EnumerateAsync(config.Dir.Where(d => d.Type == LoaderType.Media), canceller.Token);
    var contentFiles = await EnumerateAsync(config.Dir.Where(d => d.Type == LoaderType.Content), canceller.Token);
    // Static assets are admin-managed and deliberately not uploaded by the non-administrative loader.
    var runner = new LoadRunner(loggerFactory, client);
    await runner.RunAsync(mediaFiles, contentFiles, canceller.Token);
    return 0;
}

static async Task<List<(string File, DateTime LastWriteUtc)>> EnumerateAsync(IEnumerable<DirCommand> dirs,
    CancellationToken token)
{
    var files = new List<(string File, DateTime LastWriteUtc)>();
    foreach (var dir in dirs)
    {
        using var dirWorker = new DirectoryWorker(dir.NameFilter);
        files.AddRange(await dirWorker.EnumerateFilesAsync(dir.Path, token));
    }
    return files;
}
