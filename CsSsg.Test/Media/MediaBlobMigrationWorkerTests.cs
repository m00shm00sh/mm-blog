using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using CsSsg.Src.Media;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Storage;

using CsSsg.Test.SharedTypes;

using LanguageExt;

namespace CsSsg.Test.Media;

public class MediaBlobMigrationWorkerTests
{
    private const string LegacyPrefix = "dbmediastorage";

    [Fact]
    public async Task Execute_DisabledExitsWithoutScanning()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var worker = Worker(provider, Resolver(new StubStorageHandler("legacy", LegacyPrefix)),
            new MediaBlobMigrationOptions { Enabled = false });

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Execute_NoDestinationExitsWithoutScanning()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var worker = Worker(provider, Resolver(new StubStorageHandler("legacy", LegacyPrefix)),
            new MediaBlobMigrationOptions());

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Execute_NoLegacySourceExitsWithoutScanning()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var worker = Worker(provider,
            Resolver(new StubStorageHandler("destination", "s3", canStore: true)),
            new MediaBlobMigrationOptions());

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Sweep_NoDestinationReturnsZeroAndRecordsSuccessfulSweep()
    {
        var metrics = TestMetrics.Create();
        using var capture = new LongMetricCapture(metrics);
        var resolver = Resolver(new StubStorageHandler("legacy", LegacyPrefix));
        await using var provider = new ServiceCollection().BuildServiceProvider();

        var worker = Worker(provider, resolver, new MediaBlobMigrationOptions(), metrics);
        var migrated = await worker.SweepAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, migrated);
        Assert.Contains(capture.Measurements, m => m.Instrument == "csssg.media.migration.sweeps" && m.Value == 1);
        Assert.DoesNotContain(capture.Measurements, m => m.Instrument == "csssg.media.migration.failures");
    }

    [Fact]
    public async Task Sweep_UnavailableDbContextThrowsAndRecordsFailureMetric()
    {
        var metrics = TestMetrics.Create();
        using var capture = new LongMetricCapture(metrics);
        var resolver = Resolver(
            new StubStorageHandler("legacy", LegacyPrefix),
            new StubStorageHandler("destination", "s3", canStore: true));
        await using var provider = new ServiceCollection().BuildServiceProvider();

        var worker = Worker(provider, resolver, new MediaBlobMigrationOptions(), metrics);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.SweepAsync(TestContext.Current.CancellationToken));
        Assert.Contains(capture.Measurements, m => m.Instrument == "csssg.media.migration.sweeps" && m.Value == 1);
        Assert.Contains(capture.Measurements, m => m.Instrument == "csssg.media.migration.failures" && m.Value == 1);
    }

    [Fact]
    public async Task Execute_LogsSweepFailureAndStopsWhenCancelledDuringBackoff()
    {
        var metrics = TestMetrics.Create();
        using var capture = new LongMetricCapture(metrics);
        var resolver = Resolver(
            new StubStorageHandler("legacy", LegacyPrefix),
            new StubStorageHandler("destination", "s3", canStore: true));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var scopeFactory = new CancellingScopeFactory(cts);
        var worker = Worker(scopeFactory, resolver, new MediaBlobMigrationOptions
        {
            Enabled = true,
            Interval = TimeSpan.FromHours(1)
        }, metrics);

        await worker.StartAsync(cts.Token);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Contains(capture.Measurements, m => m.Instrument == "csssg.media.migration.sweeps" && m.Value == 1);
        Assert.Contains(capture.Measurements, m => m.Instrument == "csssg.media.migration.failures" && m.Value == 1);
    }

    private static Resolver Resolver(params IStorageHandler[] handlers)
        => new(handlers, NullLogger<Resolver>.Instance);

    private static MediaBlobMigrationWorker Worker(IServiceProvider provider, Resolver resolver,
        MediaBlobMigrationOptions options, CsSsg.Src.Observability.AppMetrics? metrics = null)
        => new(provider.GetRequiredService<IServiceScopeFactory>(), resolver, Options.Create(options),
            NullLogger<MediaBlobMigrationWorker>.Instance, metrics ?? TestMetrics.Create());

    private static MediaBlobMigrationWorker Worker(IServiceScopeFactory scopeFactory, Resolver resolver,
        MediaBlobMigrationOptions options, CsSsg.Src.Observability.AppMetrics metrics)
        => new(scopeFactory, resolver, Options.Create(options),
            NullLogger<MediaBlobMigrationWorker>.Instance, metrics);

    private sealed class CancellingScopeFactory(CancellationTokenSource cts) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            cts.Cancel();
            throw new InvalidOperationException("simulated scope failure");
        }
    }

    private sealed class StubStorageHandler(string storageName, string prefix, bool canStore = false)
        : IStorageHandler
    {
        public string StorageName => storageName;

        public string Prefix => prefix;

        public bool CanHandleUri(string uri) => uri.StartsWith($"{Prefix}:", StringComparison.Ordinal);

        public bool CanStore(BlobStoreRequest request) => canStore;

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
}
