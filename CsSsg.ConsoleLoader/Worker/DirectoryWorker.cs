using Microsoft.Extensions.Logging;
using Microsoft.Extensions.FileProviders;

namespace CsSsg.ConsoleLoader.Worker;

internal partial class DirectoryWorker(
    ILoggerFactory loggerFactory, Func<string, bool> nameFilter, FileWorker worker) 
{
    private readonly ILogger<DirectoryWorker> _logger =  loggerFactory.CreateLogger<DirectoryWorker>();
    private readonly IFileProvider _currentDirFileProvider = new PhysicalFileProvider(Directory.GetCurrentDirectory());
    
    public DirectoryWorker(ILoggerFactory loggerFactory, string? nameFilter, FileWorker worker)
        : this(loggerFactory, _constructNameFilter(nameFilter), worker)
    { }

    private static Func<string, bool> _constructNameFilter(string? nameFilter)
    {
        if (string.IsNullOrWhiteSpace(nameFilter))
            return _ => true;
        var components = nameFilter.Split(':', 2);
        if (components.Length != 2)
            throw new ArgumentException($"invalid filter: {nameFilter}");
        var where = components[0];
        var what = components[1];
        return where switch
        {
            "start" => s => s.StartsWith(what),
            "end" => s => s.EndsWith(what),
            _ => throw new ArgumentException($"invalid filter: {where}")
        };
    }

    public async Task<List<(string File, DateTime LastWriteUtc)>> EnumerateFilesAsync(string path,
        CancellationToken token)
    {
        var result = new List<(string File, DateTime LastWriteUtc)>();
        await _enumerateDirectoryAsync(path, result, token);
        return result;
    }

    private async Task _enumerateDirectoryAsync(string path, List<(string File, DateTime LastWriteUtc)> result,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dirs = new List<string>();
        foreach (var entry in _currentDirFileProvider.GetDirectoryContents(path))
        {
            if (entry.IsDirectory)
                dirs.Add(entry.Name);
            else if (nameFilter(entry.Name))
                result.Add((Path.Combine(path, entry.Name), entry.LastModified.UtcDateTime));
        }
        foreach (var dir in dirs)
            await _enumerateDirectoryAsync(path + "/" + dir, result, token);
    }

    public async Task DoDirectoryAsync(string path, CancellationToken token)
    {
        LogEnteringDir(path);
        
        var dirs = new List<string>();
        var files = new List<(string, DateTime)>();

       
        foreach (var entry in _currentDirFileProvider.GetDirectoryContents(path))
        {
            if (entry.IsDirectory)
                dirs.Add(entry.Name);
            else
            {
                if (nameFilter(entry.Name))
                    files.Add((entry.Name, entry.LastModified.UtcDateTime));
            }
        }
        LogNSubdirsNFiles(dirs.Count, files.Count);
        token.ThrowIfCancellationRequested();
        
        foreach (var dir in dirs)
            await DoDirectoryAsync(path + "/" + dir, token);
        for (var i = 0; i < files.Count; i += FileWorker.BatchSize)
        {
            token.ThrowIfCancellationRequested();
            var batch = files.Skip(i).Take(FileWorker.BatchSize)
                .Select(file => (Path.Combine(path, file.Item1), file.Item2))
                .ToList();
            var result = await worker.HandleFilesAsync(batch, token);
            if (!result)
                break;
        }
        LogFinishedDir(path);
    }
    
    [LoggerMessage(LogLevel.Information, "entering dir: {directory}")]
    partial void LogEnteringDir(string directory);

    [LoggerMessage(LogLevel.Information, "{nDirs} subdirs; {nFiles} files")]
    partial void LogNSubdirsNFiles(int nDirs, int nFiles);

    [LoggerMessage(LogLevel.Information, "finished dir: {directory}")]
    partial void LogFinishedDir(string directory);
}