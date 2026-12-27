using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using CsSsg.Src.Observability;
using CsSsg.Src.SharedTypes;
using MObject = CsSsg.Src.Media.Object;

using CsSsg.Test.Post;
using CsSsg.Test.SharedTypes;

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region blob garbage collection tests

    private Resolver _makeResolver()
        => new([new DbStorageHandler()], _loggerFactory.CreateLogger<Resolver>());

    private static async Task<Guid> _insertBlobAsync(AppDbContext db, byte fill, long length)
    {
        await using var stream = new MemoryStream(Enumerable.Repeat(fill, (int)length).ToArray());
        var pgConn = await db.GetPostgresConnectionAsync(TestContext.Current.CancellationToken);
        var id = Guid.CreateVersion7();
        var result = await pgConn.InsertMediaBlobAsync(id, stream, TestContext.Current.CancellationToken);
        return result.Match(
            saved => saved,
            failure => throw new InvalidOperationException($"failed to insert blob: {failure}"));
    }

    private static Task _registerInflightAsync(AppDbContext db, string location, DateTime startedAt,
        InflightBlobState state)
        => db.RegisterInflightBlobAsync(location, state, startedAt, TestContext.Current.CancellationToken);

    private static async Task<bool> _inflightExistsAsync(AppDbContext db, string location)
    {
        var pgConn = await db.GetPostgresConnectionAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM inflight_blobs WHERE location = @location", pgConn);
        cmd.Parameters.AddWithValue("location", location);
        return await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken) is not null;
    }

    private static async Task _setBlobCreatedAtAsync(AppDbContext db, IReadOnlyCollection<Guid> ids, DateTime createdAt)
    {
        if (ids.Count == 0)
            return;
        var pgConn = await db.GetPostgresConnectionAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand(
            "UPDATE media_blobs SET created_at = @ts WHERE id = ANY(@ids)", pgConn);
        cmd.Parameters.AddWithValue("ts", createdAt);
        cmd.Parameters.AddWithValue("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid,
            ids.ToArray());
        await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static string _blobLocation(Guid id)
        => $"{DbStorageHandler.Prefix}:{id}";

    private static async Task<bool> _blobExistsAsync(AppDbContext db, Guid id)
    {
        var pgConn = await db.GetPostgresConnectionAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM media_blobs WHERE id = @id", pgConn);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken) is not null;
    }

    private async Task<int> _sweepAsync(AppDbContext db, DateTime cutoff)
        => await StorageBlobGarbageCollector.CleanAsync(_makeResolver(), new StorageConnections(db), cutoff, 500,
            _logger, TestContext.Current.CancellationToken);

    private Resolver _resolver => _makeResolver();

    [Fact]
    public async Task TestGc_EmitsMetricsAndSpan()
    {
        await using var db = _contextFactory();
        var now = DateTime.UtcNow;
        var blob = await _insertBlobAsync(db, 9, 1);
        var location = _blobLocation(blob);
        await _registerInflightAsync(db, location, now - TimeSpan.FromHours(2), InflightBlobState.PendingWrite);

        var metrics = TestMetrics.Create();
        var measurements = new List<(string Instrument, double Value)>();
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, metrics.Meter))
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            lock (measurements)
                measurements.Add((instrument.Name, value));
        });
        meterListener.Start();

        var activities = new List<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AppTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (activities)
                    activities.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(activityListener);

        var services = new ServiceCollection();
        services.AddSingleton(_loggerFactory);
        services.AddScoped(_ => _contextFactory());
        await using var provider = services.BuildServiceProvider();
        var options = Options.Create(new StorageBlobGcOptions
        {
            Enabled = true,
            Interval = TimeSpan.FromHours(1),
            GracePeriod = TimeSpan.FromHours(1),
            BatchSize = 500
        });
        var collector = new StorageBlobGarbageCollector(
            provider.GetRequiredService<IServiceScopeFactory>(),
            _makeResolver(),
            options,
            _loggerFactory.CreateLogger<StorageBlobGarbageCollector>(),
            metrics);

        await collector.SweepAsync(TestContext.Current.CancellationToken);

        (string Instrument, double Value)[] measurementSnapshot;
        lock (measurements)
            measurementSnapshot = measurements.ToArray();
        Activity[] activitySnapshot;
        lock (activities)
            activitySnapshot = activities.ToArray();
        Assert.Contains(measurementSnapshot, m => m.Instrument == "csssg.storage.gc.sweeps"
                                                && Math.Abs(m.Value - 1) < 0.0001);
        Assert.Contains(measurementSnapshot, m => m.Instrument == "csssg.storage.gc.deleted_blobs"
                                                && m.Value >= 1);
        Assert.Contains(activitySnapshot, activity => activity.DisplayName == "storage.gc.sweep");
    }

    [Fact]
    public async Task TestGc_DeletesOldPendingWrites()
    {
        await using var db = _contextFactory();
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);
        var startedAt = now - TimeSpan.FromHours(2);

        var a = await _insertBlobAsync(db, 1, 1);
        var b = await _insertBlobAsync(db, 2, 2);
        var aLocation = _blobLocation(a);
        var bLocation = _blobLocation(b);
        await _registerInflightAsync(db, aLocation, startedAt, InflightBlobState.PendingWrite);
        await _registerInflightAsync(db, bLocation, startedAt, InflightBlobState.PendingWrite);

        var deleted = await _sweepAsync(db, cutoff);
        Assert.True(deleted >= 2, $"expected at least 2 deletions, got {deleted}");
        Assert.False(await _blobExistsAsync(db, a));
        Assert.False(await _blobExistsAsync(db, b));
        Assert.False(await _inflightExistsAsync(db, aLocation));
        Assert.False(await _inflightExistsAsync(db, bLocation));
    }

    [Fact]
    public async Task TestGc_RetriesOldPendingDelete()
    {
        await using var db = _contextFactory();
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);

        var blob = await _insertBlobAsync(db, 3, 1);
        var location = _blobLocation(blob);
        await _registerInflightAsync(db, location, now - TimeSpan.FromHours(2),
            InflightBlobState.PendingDelete);

        await _sweepAsync(db, cutoff);
        Assert.False(await _blobExistsAsync(db, blob));
        Assert.False(await _inflightExistsAsync(db, location));
    }

    [Fact]
    public async Task TestGc_FreshInflightRecordIsNotListed()
    {
        await using var db = _contextFactory();
        var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);

        var fresh = await _insertBlobAsync(db, 4, 1);
        var location = _blobLocation(fresh);
        await _registerInflightAsync(db, location, DateTime.UtcNow, InflightBlobState.PendingWrite);

        await _sweepAsync(db, cutoff);
        Assert.True(await _blobExistsAsync(db, fresh));
        Assert.True(await _inflightExistsAsync(db, location));
    }

    [Fact]
    public async Task TestGc_ReferencedRecordIsClearedWithoutDeletingBlob()
    {
        await using var db = _contextFactory();
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);
        var (_, user) = await _nextUserAsync(db);
        var uid = user.RequireUid();

        var referenced = await _insertBlobAsync(db, 5, 5);
        var location = _blobLocation(referenced);
        await _registerInflightAsync(db, location, now - TimeSpan.FromHours(2),
            InflightBlobState.PendingWrite);
        var createResult = await db.CreateNewMediaAsync(uid, $"gc-ref-{_nextFileId}.a",
            new MObject("a/a", location, 5), TestContext.Current.CancellationToken);
        createResult.RequireSuccess(_logger, "create-media");

        await _sweepAsync(db, cutoff);
        Assert.True(await _blobExistsAsync(db, referenced));
        Assert.False(await _inflightExistsAsync(db, location));
    }

    [Fact]
    public async Task TestGc_IgnoresBlobsWithoutJournalRecord()
    {
        await using var db = _contextFactory();
        var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);

        var unjournaled = await _insertBlobAsync(db, 6, 1);

        await _sweepAsync(db, cutoff);
        Assert.True(await _blobExistsAsync(db, unjournaled));
    }

    [Fact]
    public async Task TestListBlobs_RespectsOptionalCutoff()
    {
        await using var db = _contextFactory();
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);

        var old = await _insertBlobAsync(db, 7, 1);
        var fresh = await _insertBlobAsync(db, 8, 1);
        await _setBlobCreatedAtAsync(db, [old], now - TimeSpan.FromHours(2));

        var conns = new StorageConnections(db);
        var listed = new List<string>();
        await foreach (var uri in _resolver.ListBlobsAsync(conns, cutoff, TestContext.Current.CancellationToken))
            listed.Add(uri);

        Assert.Contains(_blobLocation(old), listed);
        Assert.DoesNotContain(_blobLocation(fresh), listed);
    }

    [Fact]
    public async Task TestListStaleInflightBlobs_PagesWithKeyset()
    {
        await using var db = _contextFactory();
        // use a window well outside the timestamps of the other GC tests so these pages contain only these rows
        var startedAt = DateTime.UtcNow - TimeSpan.FromDays(2);
        var cutoff = DateTime.UtcNow - TimeSpan.FromDays(1);

        var locations = Enumerable.Range(0, 5)
            .Select(_ => _blobLocation(Guid.CreateVersion7()))
            .ToArray();
        foreach (var location in locations)
            await _registerInflightAsync(db, location, startedAt, InflightBlobState.PendingWrite);

        // every row shares started_at, so the location tie-breaker drives the page boundary
        var seen = new List<string>();
        var cursorStartedAt = default(DateTime);
        var cursorLocation = string.Empty;
        while (true)
        {
            var page = await db.ListStaleInflightBlobsAsync(cutoff, cursorStartedAt, cursorLocation, 2,
                TestContext.Current.CancellationToken);
            if (page.Count == 0)
                break;
            seen.AddRange(page.Select(r => r.Location));
            cursorStartedAt = page[^1].StartedAt;
            cursorLocation = page[^1].Location;
            Assert.True(seen.Count <= locations.Length,
                "keyset pagination returned too many rows; the cursor predicate is inconsistent with the ordering");
        }

        Assert.Equal(
            locations.OrderBy(l => l, StringComparer.Ordinal),
            seen.OrderBy(l => l, StringComparer.Ordinal));
    }

    #endregion
}
