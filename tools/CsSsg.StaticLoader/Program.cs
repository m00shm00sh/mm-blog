using Microsoft.Extensions.Logging;

using CsSsg.StaticLoader;
using CsSsg.StaticLoader.Worker;
using CsSsg.Tooling;

return await RunAsync(args);

static async Task<int> RunAsync(string[] rawArgs)
{
    var args = rawArgs.ToList();
    var configPath = "static-loader.toml";
    if (args.Count >= 2 && string.Equals(args[0], "--config", StringComparison.Ordinal))
    {
        configPath = args[1];
        args.RemoveRange(0, 2);
    }

    switch (args)
    {
        case ["-h"]:
        case ["--help"]:
            PrintUsage();
            return 0;
    }

    if (args.Count == 0)
    {
        PrintUsage();
        return 2;
    }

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

    IReadOnlyList<StaticUpload> uploads;
    try
    {
        uploads = StaticUploadPlanner.Build(args);
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or SlugCollisionException)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 2;
    }

    CancellationTokenSource canceller = new();
    Console.CancelKeyPress += (_, e) =>
    {
        canceller.Cancel();
        e.Cancel = true;
    };

    var client = new BulkApiClient(loggerFactory, config.Login.ApiKey, config.Server, "csssg-staticloader/0");
    var runner = new StaticUploadRunner(loggerFactory, client, config.BatchSize);
    try
    {
        var failures = await runner.RunAsync(uploads, canceller.Token);
        return failures == 0 ? 0 : 1;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("cancelled");
        return 130;
    }
}

static void PrintUsage()
{
    Console.Error.WriteLine("""
        Usage:
          dotnet run --project tools/CsSsg.StaticLoader -- [--config <path>] <file> [<file> ...]

        Uploads the given files to the bulk static upsert API using static-loader.toml by default.
        Each argument is a file path; the target static slug is derived from the file name.
        Configure server, [Login] apikey, optional [Logging], and optional batch_size in the TOML file.
        If [Login] apikey is missing, the tool prints API-key creation instructions.
        """);
}
