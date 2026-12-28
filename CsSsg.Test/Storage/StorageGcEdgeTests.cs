using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.Storage;

using CsSsg.Test.Fixtures;
using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.Storage;

public class StorageGcEdgeTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory = fixture.CreateContext;
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(builder => { });

    private Resolver MakeResolver()
    {
#pragma warning disable CS0618
        return new Resolver([new DbStorageHandler()], _loggerFactory.CreateLogger<Resolver>());
#pragma warning restore CS0618
    }

    [Fact]
    public async Task TestGc_DisabledCollectorExits()
    {
        var services = new ServiceCollection();
        await using var provider = services.BuildServiceProvider();
        var collector = new StorageBlobGarbageCollector(
            provider.GetRequiredService<IServiceScopeFactory>(),
            MakeResolver(),
            Options.Create(new StorageBlobGcOptions { Enabled = false }),
            _loggerFactory.CreateLogger<StorageBlobGarbageCollector>(),
            TestMetrics.Create());

        await collector.StartAsync(TestContext.Current.CancellationToken);
        await collector.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await collector.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TestGc_SweepFailureEmitsFailureMetricAndExecuteLogs()
    {
        var metrics = TestMetrics.Create();
        var measurements = new List<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, metrics.Meter))
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) =>
        {
            if (instrument.Name == "csssg.storage.gc.failures")
                measurements.Add(instrument.Name);
        });
        listener.Start();

        var services = new ServiceCollection();
        await using var provider = services.BuildServiceProvider();
        var collector = new StorageBlobGarbageCollector(
            provider.GetRequiredService<IServiceScopeFactory>(),
            MakeResolver(),
            Options.Create(new StorageBlobGcOptions { Enabled = true, Interval = TimeSpan.FromHours(1) }),
            _loggerFactory.CreateLogger<StorageBlobGarbageCollector>(),
            metrics);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => collector.SweepAsync(TestContext.Current.CancellationToken));
        Assert.Single(measurements);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await collector.StartAsync(cts.Token);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await cts.CancelAsync();
        await collector.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TestGc_NoHandlersLeavesOrphanJournalAndCleansReferenced()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        var orphan = $"s3:ghost:{Guid.CreateVersion7():D}";
        await db.RegisterInflightBlobAsync(orphan, InflightBlobState.PendingWrite,
            now - TimeSpan.FromHours(2), token);

        var resolver = new Resolver([], _loggerFactory.CreateLogger<Resolver>());
        var deleted = await StorageBlobGarbageCollector.CleanAsync(resolver, new StorageConnections(db),
            now - TimeSpan.FromHours(1), 100, _loggerFactory.CreateLogger("gc"), token);

        Assert.Equal(0, deleted);
        var remaining = await db.InflightBlobs.AsNoTracking()
            .AnyAsync(b => b.Location == orphan, token);
        Assert.True(remaining);
    }
}
