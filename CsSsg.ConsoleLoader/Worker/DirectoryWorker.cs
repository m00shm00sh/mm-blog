using Microsoft.Extensions.FileProviders;

namespace CsSsg.ConsoleLoader.Worker;

internal sealed class DirectoryWorker(string? nameFilter) : IDisposable
{
    private readonly Func<string, bool> _nameFilter = _constructNameFilter(nameFilter);
    private readonly PhysicalFileProvider _currentDirFileProvider =
        new(Directory.GetCurrentDirectory());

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
            else if (_nameFilter(entry.Name))
                result.Add((Path.Combine(path, entry.Name), entry.LastModified.UtcDateTime));
        }
        foreach (var dir in dirs)
            await _enumerateDirectoryAsync(path + "/" + dir, result, token);
    }

    public void Dispose() => _currentDirFileProvider.Dispose();
}
