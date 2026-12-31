using LanguageExt;
using Microsoft.Extensions.Logging.Abstractions;

using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Test.Media;

public class ResolverTests
{
    private static Resolver MakeResolver(params IStorageHandler[] handlers)
        => new(handlers, NullLogger<Resolver>.Instance);

    [Fact]
    public void Resolver_WithoutHandlers_ReportsNoHandlers()
    {
        var resolver = MakeResolver();

        Assert.False(resolver.HasHandlers);
        Assert.Equal(Failure.NoHandler, resolver.CheckHandlersAvailable(["any:1"]).Case);
    }

    [Fact]
    public void Resolver_WithHandlers_ReportsAvailableAndDispatchesByUri()
    {
        var resolver = MakeResolver(new PrefixedHandler("one", "a"));

        Assert.True(resolver.HasHandlers);
        Assert.True(resolver.CheckHandlersAvailable(["a:1", "a:2"]).IsNone);
        Assert.Equal(Failure.NoHandler, resolver.CheckHandlersAvailable(["a:1", "b:2"]).Case);
    }

    [Fact]
    public void Resolver_AcceptsSingleDatabaseHandler()
    {
        var resolver = MakeResolver(new FirstDatabaseHandler(), new PrefixedHandler("one", "a"));

        Assert.True(resolver.HasHandlers);
    }

    [Fact]
    public void Resolver_RejectsMultipleDatabaseHandlers()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MakeResolver(new FirstDatabaseHandler(), new SecondDatabaseHandler()));

        Assert.Contains("at most one storage handler may use the shared database connection", ex.Message);
    }

    [Fact]
    public void Resolver_RejectsDuplicatePrefixes()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MakeResolver(new PrefixedHandler("one", "dup"), new PrefixedHandler("two", "dup")));

        Assert.Contains("prefix 'dup'", ex.Message);
    }

    private abstract class TestStorageHandler(string storageName, string prefix) : IStorageHandler
    {
        public string StorageName => storageName;

        public string Prefix => prefix;

        public bool CanHandleUri(string uri) => uri.StartsWith($"{Prefix}:", StringComparison.Ordinal);

        public bool CanStore(BlobStoreRequest request) => true;

        public Task<Either<Failure, Stream>> FetchBlobByIdAsync(StorageConnections conns, string uri,
            CancellationToken token)
            => Task.FromResult<Either<Failure, Stream>>(Failure.NoHandler);

        public Task<Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Guid saveName, Stream data,
            CancellationToken token)
            => Task.FromResult<Either<Failure, string>>(Failure.NoHandler);

        public Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns,
            IEnumerable<string> uris, CancellationToken token)
            => Task.FromResult<IEnumerable<(string, Failure)>>([]);

        public IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, DateTime? createdBefore,
            CancellationToken token)
            => AsyncEnumerable.Empty<string>();
    }

    private sealed class PrefixedHandler(string storageName, string prefix)
        : TestStorageHandler(storageName, prefix);

    [UsesDatabase]
    private sealed class FirstDatabaseHandler : TestStorageHandler
    {
        public FirstDatabaseHandler() : base("database-one", "database-one")
        {
        }
    }

    [UsesDatabase]
    private sealed class SecondDatabaseHandler : TestStorageHandler
    {
        public SecondDatabaseHandler() : base("database-two", "database-two")
        {
        }
    }
}
