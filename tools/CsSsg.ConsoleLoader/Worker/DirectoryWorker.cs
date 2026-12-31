using Microsoft.Extensions.FileProviders;

namespace CsSsg.ConsoleLoader.Worker;

internal sealed class DirectoryWorker(IReadOnlyList<string>? nameFilters) : IDisposable
{
    private readonly Func<string, bool> _nameFilter = CreateNameFilter(nameFilters);
    private readonly PhysicalFileProvider _currentDirFileProvider =
        new(Directory.GetCurrentDirectory());

    internal static Func<string, bool> CreateNameFilter(IEnumerable<string>? nameFilters)
    {
        if (nameFilters is null)
            return _ => true;

        var filters = nameFilters.ToList();
        if (filters.Count == 0)
            return _ => true;

        var predicates = new List<Func<string, bool>>();
        foreach (var nameFilter in filters)
        {
            if (string.IsNullOrWhiteSpace(nameFilter))
                throw new ArgumentException("invalid filter: empty");
            var components = nameFilter.Split(':', 2);
            if (components.Length != 2)
                throw new ArgumentException($"invalid filter: {nameFilter}");
            var where = components[0];
            var what = components[1];
            Func<string, bool> predicate = where switch
            {
                "start" => s => s.StartsWith(what, StringComparison.Ordinal),
                "end" => s => s.EndsWith(what, StringComparison.Ordinal),
                _ => throw new ArgumentException($"invalid filter: {where}")
            };
            predicates.Add(predicate);
        }

        return name => predicates.All(predicate => predicate(name));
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
