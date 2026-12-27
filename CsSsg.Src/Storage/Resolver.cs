using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using E = LanguageExt;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Storage;

internal class Resolver
{
    private readonly ILogger<Resolver> _logger;
    private readonly ImmutableArray<IStorageHandler> _storageHandlers;

    /// <summary>
    /// Whether at least one storage handler is registered.
    /// </summary>
    public bool HasHandlers => _storageHandlers.Length != 0;

    /// <summary>
    /// Aggregates the storage handlers registered with dependency injection.
    /// </summary>
    /// <param name="storageHandlers">handlers in preferred order</param>
    /// <param name="logger">resolver logger</param>
    public Resolver(IEnumerable<IStorageHandler> storageHandlers, ILogger<Resolver> logger)
    {
        _logger = logger;
        _storageHandlers = storageHandlers.Distinct().ToImmutableArray();
        if (_storageHandlers.Length == 0)
            ResolverLogging.LogNoHandlersAvailable_AtConstruction(_logger);
        AssertAtMostOneDatabaseHandler();
        AssertUniquePrefixes();
    }

    /// <summary>
    /// Asserts that at most one registered handler uses the shared database connection.
    /// </summary>
    /// <remarks>
    /// <see cref="DeleteBlobsAsync"/> fans out to all matching handlers with
    /// <see cref="Task.WhenAll(IEnumerable{Task})"/>. <see cref="StorageConnections"/> exposes a single
    /// <see cref="AppDbContext"/> (and therefore a single underlying Npgsql connection), so two database-backed
    /// handlers running concurrently would corrupt each other's reader/command state. Independent, non-database
    /// handlers may still run concurrently.
    /// </remarks>
    /// <exception cref="InvalidOperationException">when more than one handler uses the shared database</exception>
    private void AssertAtMostOneDatabaseHandler()
    {
        var databaseHandlers = _storageHandlers.Count(h =>
            h.GetType().IsDefined(typeof(UsesDatabaseAttribute), inherit: false));
        if (databaseHandlers > 1)
        {
            throw LogMessageAndReturnException(
                () => ResolverLogging.LogMultipleDatabaseHandlers_AtConstruction(_logger, databaseHandlers),
                () => new InvalidOperationException(
                    "at most one storage handler may use the shared database connection, but "
                    + $"{databaseHandlers} were registered"));
        }
    }

    /// <summary>
    /// Asserts that every handler has a distinct location prefix.
    /// </summary>
    /// <remarks>
    /// Locations are formed as <c>prefix:uuid</c>, so a shared prefix would make a journal location ambiguous
    /// across handlers.
    /// </remarks>
    /// <exception cref="InvalidOperationException">when two handlers share a prefix</exception>
    private void AssertUniquePrefixes()
    {
        var duplicate = _storageHandlers
            .GroupBy(h => h.Prefix, StringComparer.Ordinal)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is null)
            return;

        throw LogMessageAndReturnException(
            () => ResolverLogging.LogDuplicatePrefix_AtConstruction(_logger, duplicate.Key),
            () => new InvalidOperationException(
                $"storage handler prefix '{duplicate.Key}' is used by multiple handlers"));
    }

    /// <summary>
    /// Checks that every URI has a handler that can service it.
    /// </summary>
    /// <param name="uris">blob locations to check</param>
    /// <returns><c>None</c> when all URIs are handled, otherwise a <see cref="Failure.NoHandler"/></returns>
    public E.Option<Failure> CheckHandlersAvailable(IEnumerable<string> uris)
    {
        if (_storageHandlers.Length == 0)
        {
            ResolverLogging.LogNoHandlersAvailable_AtFind(_logger);
            return Failure.NoHandler;
        }

        foreach (var uri in uris)
        {
            if (_storageHandlers.Any(h => h.CanHandleUri(uri)))
                continue;
            ResolverLogging.LogCouldNotFindHandler_ForUri(_logger, uri);
            return Failure.NoHandler;
        }

        return E.Option<Failure>.None;
    }

    internal IStorageHandler? FindHandlerForUri(string uri)
        => _storageHandlers.FirstOrDefault(h => h.CanHandleUri(uri));

    internal IStorageHandler? FindStoreHandler(BlobStoreRequest request, string? excludedPrefix = null)
        => _storageHandlers.FirstOrDefault(h =>
            (excludedPrefix is null || !string.Equals(h.Prefix, excludedPrefix, StringComparison.Ordinal))
            && h.CanStore(request));

    public Task<E.Either<Failure, Stream>> FetchBlobAsync(StorageConnections conns, string uri, CancellationToken token)
    {
        var handler = FindHandlerForUri(uri);
        return handler is null
            ? Task.FromResult<E.Either<Failure, Stream>>(Failure.NoHandler)
            : handler.FetchBlobByIdAsync(conns, uri, token);
    }

    public async Task<E.Either<Failure, string>> SaveBlobAsync(StorageConnections conns, BlobStoreRequest request,
        Stream data, CancellationToken token)
    {
        ValidateSaveStream(data);

        // the save name is generated here, before dispatch, so every handler receives the same known name and can
        // detect an overwrite as a conflict instead of silently replacing an existing blob
        var saveName = Guid.CreateVersion7();
        ResolverLogging.LogSaveToKnownName_Start(_logger, saveName);
        try
        {
            var handler = FindStoreHandler(request);
            if (handler is null)
                return Failure.NoHandler;

            return await SaveBlobWithHandlerAsync(conns, handler, saveName, request, data, token);
        }
        finally
        {
            ResolverLogging.LogSaveToKnownName_End(_logger, saveName);
        }
    }

    /// <summary>
    /// Saves a blob through a specific handler under a caller-supplied save name. Used by background migration
    /// to copy a blob to another handler while preserving the journal-before-write contract.
    /// </summary>
    internal Task<E.Either<Failure, string>> SaveBlobWithHandlerAsync(StorageConnections conns,
        IStorageHandler handler, Guid saveName, Stream data, CancellationToken token)
        => SaveBlobWithHandlerAsync(conns, handler, saveName,
            new BlobStoreRequest(data.CanSeek ? data.Length : 0, "application/octet-stream"), data, token);

    private async Task<E.Either<Failure, string>> SaveBlobWithHandlerAsync(StorageConnections conns,
        IStorageHandler handler, Guid saveName, BlobStoreRequest request, Stream data, CancellationToken token)
    {
        ValidateSaveStream(data);

        string location;
        if (handler is IRequestAwareStorageHandler requestAware)
        {
            var resolvedLocation = await requestAware.GetBlobLocationAsync(conns, saveName, request, token);
            if (resolvedLocation is null)
                return Failure.NoHandler;
            location = resolvedLocation;
        }
        else
        {
            location = $"{handler.Prefix}:{saveName}";
        }

        // journal the write before touching storage: if the process dies after the write but before the
        // metadata commit, the collector still knows which blob to reap
        if (await conns.DbContext.TryRegisterInflightWriteAsync(location, token) is { } journalFailure)
            return journalFailure;

        return handler is IRequestAwareStorageHandler aware
            ? await aware.InsertBlobAsync(conns, request, saveName, data, token)
            : await handler.InsertBlobAsync(conns, saveName, data, token);
    }

    private void ValidateSaveStream(Stream data)
    {
        if (!data.CanSeek || data.Position != 0)
            throw LogMessageAndReturnException(
                () => ResolverLogging.LogInvalidStreamState(_logger, data.CanSeek, data.CanSeek ? data.Position : -1L),
                () => new ArgumentException("stream must be seekable and rewound", nameof(data)));
    }

    // NOTE: uris is IEnumerable not IAsyncEnumerable to force a prior command (like a DELETE RETURNING) to finish
    public async Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns,
        IEnumerable<string> uris, CancellationToken token)
    {
        if (_storageHandlers.Length == 0)
            return uris.Select(u => (u, Failure.NoHandler)).ToList();

        Dictionary<IStorageHandler, ISet<string>> handlers = new();
        foreach (var uri in uris)
        {
            var handler = _storageHandlers.FirstOrDefault(h => h.CanHandleUri(uri))
                ?? MissingHandler;
            if (!handlers.TryGetValue(handler, out var set))
            {
                set = new HashSet<string>();
                handlers[handler] = set;
            }
            set.Add(uri);
        }

        // Safe to fan out: AssertAtMostOneDatabaseHandler guarantees at most one handler touches the shared
        // database connection, so independent handlers can run concurrently.
        var results = (await Task.WhenAll(
                handlers.Select(h =>
                    h.Key.DeleteBlobsAsync(conns, h.Value, token))))
            .SelectMany(kvp => kvp);
        return results;
    }

    /// <summary>
    /// Lists blobs from every registered storage handler, optionally limited to blobs created before
    /// <paramref name="createdBefore"/>.
    /// </summary>
    /// <remarks>
    /// Orphan detection is intentionally left to callers: the preserved creation timestamps let a caller
    /// compare handler listings against referenced locations without issuing a handler-specific anti-join.
    /// </remarks>
    public async IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, DateTime? createdBefore,
        [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var handler in _storageHandlers)
        {
            await foreach (var uri in handler.ListBlobsAsync(conns, createdBefore, token))
                yield return uri;
        }
    }

    // fallback handler that should never match nor ever be invoked
    private class MissingStorageHandler : IStorageHandler
    {
        public string StorageName => "MissingStorageHandler";
        public string Prefix => "missing";
        public bool CanHandleUri(string uri) => false;
        public bool CanStore(BlobStoreRequest request) => false;

        public Task<E.Either<Failure, Stream>> FetchBlobByIdAsync(StorageConnections conns, string uri,
            CancellationToken token)
            => Task.FromResult<E.Either<Failure, Stream>>(Failure.NoHandler);

        public Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Guid saveName, Stream data,
            CancellationToken token)
            => Task.FromResult<E.Either<Failure, string>>(Failure.NoHandler);

        public Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns, IEnumerable<string> uris,
            CancellationToken token)
            => Task.FromResult(uris.Select(u => (u, Failure.NoHandler)));

        public IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, DateTime? createdBefore,
            CancellationToken token)
            => AsyncEnumerable.Empty<string>();
    }
    private static readonly MissingStorageHandler MissingHandler = new MissingStorageHandler();

    private TR LogMessageAndReturnException<TR>(Action log, Func<TR> makeException)
        where TR : Exception
    {
        log();
        return makeException();
    }
}

internal static partial class ResolverLogging
{
    [LoggerMessage(LogLevel.Warning, "no media storage handlers available")]
    internal static partial void LogNoHandlersAvailable_AtConstruction(ILogger<Resolver> logger);

    [LoggerMessage(LogLevel.Error,
        "{count} media storage handlers use the shared database connection; at most one is supported")]
    internal static partial void LogMultipleDatabaseHandlers_AtConstruction(ILogger<Resolver> logger, int count);

    [LoggerMessage(LogLevel.Error,
        "storage handler prefix {prefix} is used by multiple handlers")]
    internal static partial void LogDuplicatePrefix_AtConstruction(ILogger<Resolver> logger, string prefix);

    [LoggerMessage(LogLevel.Error, "no media storage handlers available")]
    internal static partial void LogNoHandlersAvailable_AtFind(ILogger<Resolver> logger);

    [LoggerMessage(LogLevel.Error, "no media storage handler found for uri {uri}")]
    internal static partial void LogCouldNotFindHandler_ForUri(ILogger<Resolver> logger, string uri);

    [LoggerMessage(LogLevel.Error, "invalid stream state: seekable={canSeek} pos={pos}")]
    internal static partial void LogInvalidStreamState(ILogger<Resolver> logger, bool canSeek, long pos);

    [LoggerMessage(LogLevel.Information, "save blob to known name {saveName}: start")]
    internal static partial void LogSaveToKnownName_Start(ILogger<Resolver> logger, Guid saveName);

    [LoggerMessage(LogLevel.Information, "save blob to known name {saveName}: end")]
    internal static partial void LogSaveToKnownName_End(ILogger<Resolver> logger, Guid saveName);
}
