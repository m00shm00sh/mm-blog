using CsSsg.ConsoleLoader;
using CsSsg.ConsoleLoader.Worker;
using LoaderType = CsSsg.ConsoleLoader.Type;

CancellationTokenSource canceller = new();
Console.CancelKeyPress += (_, e) =>
{
    canceller.Cancel();
    e.Cancel = true;
};

var (config, loggerFactory) = Config.Parse("console-loader.toml");
var client = new Client(loggerFactory, config.Login.ApiKey, config.Server);
var logger = loggerFactory.CreateLogger("ConsoleLoader");

async Task<List<(string File, DateTime LastWriteUtc)>> EnumerateAsync(LoaderType type)
{
    var files = new List<(string File, DateTime LastWriteUtc)>();
    foreach (var dir in config.Dir.Where(d => d.Type == type))
    {
        var dirWorker = new DirectoryWorker(loggerFactory, dir.NameFilter,
            new FileWorker(loggerFactory, type == LoaderType.Content ? new PostWorker() : new MediaWorker(), client));
        files.AddRange(await dirWorker.EnumerateFilesAsync(dir.Path, canceller.Token));
    }
    return files;
}

var mediaFiles = await EnumerateAsync(LoaderType.Media);
var contentFiles = await EnumerateAsync(LoaderType.Content);
// Static assets are admin-managed and deliberately not uploaded by the non-administrative loader.
var runner = new LoadRunner(loggerFactory, client);
await runner.RunAsync(mediaFiles, contentFiles, canceller.Token);
