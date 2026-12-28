using System.Diagnostics;
using System.Diagnostics.Metrics;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using CsSsg.Src.Observability;
using CsSsg.Src.SharedTypes;
using MObject = CsSsg.Src.SharedTypes.ContentBlob;

using CsSsg.Test.Fixtures;
using CsSsg.Test.Post;
using CsSsg.Test.SharedTypes;
using CsSsg.Test.StreamSupport;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    private S3StorageOptions _makeS3Options()
        => new()
        {
            Bucket = GarageFixture.Bucket,
            ServiceUrl = _garageFixture.ServiceUrl,
            AccessKey = _garageFixture.AccessKey,
            SecretKey = _garageFixture.SecretKey
        };

    private S3StorageHandler _makeS3Handler()
        => new(Options.Create(_makeS3Options()), _loggerFactory.CreateLogger<S3StorageHandler>());

    private S3StorageHandler _makeMultiInstanceS3Handler()
        => new(Options.Create(new S3StorageOptions
        {
            ServiceUrl = _garageFixture.ServiceUrl,
            AccessKey = _garageFixture.AccessKey,
            SecretKey = _garageFixture.SecretKey,
            DefaultInstance = "primary",
            Instances =
            {
                ["primary"] = new S3StorageInstanceOptions { Bucket = GarageFixture.Bucket },
                ["secondary"] = new S3StorageInstanceOptions { Bucket = GarageFixture.SecondaryBucket }
            }
        }), _loggerFactory.CreateLogger<S3StorageHandler>());

    [Fact]
    public async Task TestS3Storage_SaveFetchListDelete()
    {
        await using var db = _contextFactory();
        using var s3 = _makeS3Handler();
        var resolver = new Resolver([s3], _loggerFactory.CreateLogger<Resolver>());
        var conns = new StorageConnections(db);
        var data = new byte[] { 11, 22, 33, 44 };
        var saveName = Guid.CreateVersion7();
        await using (var stream = new MemoryStream(data))
        {
            var saved = await resolver.SaveBlobAsync(conns, new BlobStoreRequest(data.Length, "a/a"), stream,
                TestContext.Current.CancellationToken);
            var location = saved.RequireSuccess(_logger, "s3-save");
            Assert.StartsWith($"{S3StorageHandler.Prefix}:", location);

            var labelRow = await db.S3Labels.AsNoTracking()
                .SingleAsync(l => l.Label == "default", TestContext.Current.CancellationToken);
            Assert.Null(labelRow.Region);
            Assert.Equal(_garageFixture.ServiceUrl, labelRow.ServiceUrl);
            Assert.Equal(GarageFixture.Bucket, labelRow.Bucket);
            Assert.Equal(S3StorageOptions.DefaultPrefix, labelRow.Prefix);

            await using (var fetched = (await resolver.FetchBlobAsync(conns, location,
                             TestContext.Current.CancellationToken)).RequireSuccess(_logger, "s3-fetch"))
            {
                var bytes = await fetched.SaveToArrayAsync(TestContext.Current.CancellationToken);
                Assert.Equal(data, bytes);
            }

            var listed = new List<string>();
            await foreach (var locationItem in resolver.ListBlobsAsync(conns, null,
                               TestContext.Current.CancellationToken))
                listed.Add(locationItem);
            Assert.Contains(location, listed);

            // duplicate save through the handler returns conflict instead of overwriting
            await using (var duplicate = new MemoryStream([.. "xx"u8]))
            {
                var id = Guid.Parse(location[(location.LastIndexOf(':') + 1)..]);
                var conflict = await s3.InsertBlobAsync(conns, id, duplicate, TestContext.Current.CancellationToken);
                conflict.RequireFailure(_logger, "s3-overwrite", Failure.Conflict);
            }

            var deleted = Assert.Single(await resolver.DeleteBlobsAsync(conns, [location],
                TestContext.Current.CancellationToken));
            Assert.Equal(default, deleted.Item2);

            var missing = await resolver.FetchBlobAsync(conns, location, TestContext.Current.CancellationToken);
            missing.RequireFailure(_logger, "s3-fetch-missing", Failure.NotFound);

            var deletedAgain = (await resolver.DeleteBlobsAsync(conns, [location],
                TestContext.Current.CancellationToken)).ToList();
            Assert.Equal(Failure.NotFound, deletedAgain[0].Item2);

            await db.RemoveInflightBlobsAsync([location], TestContext.Current.CancellationToken);
        }
        _ = saveName;
    }

    [Fact]
    public async Task TestS3Storage_UsesConfiguredObjectPrefix()
    {
        await using var db = _contextFactory();
        var options = _makeS3Options();
        options.Label = $"prefixed-{_nextFileId}";
        options.Prefix = "media-assets";
        using var s3 = new S3StorageHandler(Options.Create(options),
            _loggerFactory.CreateLogger<S3StorageHandler>());
        var resolver = new Resolver([s3], _loggerFactory.CreateLogger<Resolver>());
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var data = new byte[] { 1, 2, 3 };

        var saved = await resolver.SaveBlobAsync(conns,
            new BlobStoreRequest(data.Length, "a/a"), new MemoryStream(data), token);
        var location = saved.RequireSuccess(_logger, "s3-save-prefixed");
        var id = Guid.Parse(location[(location.LastIndexOf(':') + 1)..]);
        var labelRow = await db.S3Labels.AsNoTracking()
            .SingleAsync(l => l.Label == options.Label, token);
        Assert.Equal("media-assets", labelRow.Prefix);

        using (var client = S3StorageHandler.CreateClient(options))
        {
            var metadata = await client.GetObjectMetadataAsync(new Amazon.S3.Model.GetObjectMetadataRequest
            {
                BucketName = GarageFixture.Bucket,
                Key = $"media-assets/{id:D}"
            }, token);
            Assert.Equal(data.Length, metadata.ContentLength);
        }

        await using (var fetched = (await resolver.FetchBlobAsync(conns, location, token))
                         .RequireSuccess(_logger, "s3-fetch-prefixed"))
            Assert.Equal(data, await fetched.SaveToArrayAsync(token));

        var deleted = Assert.Single(await resolver.DeleteBlobsAsync(conns, [location], token));
        Assert.Equal(default, deleted.Item2);
        await db.RemoveInflightBlobsAsync([location], token);
    }

    [Fact]
    public async Task TestS3Storage_MultipleInstancesEncodeLabelInLocation()
    {
        await using var db = _contextFactory();
        using var s3 = _makeMultiInstanceS3Handler();
        var resolver = new Resolver([s3], _loggerFactory.CreateLogger<Resolver>());
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var locations = new List<string>();

        var primarySaved = await resolver.SaveBlobAsync(conns,
            new BlobStoreRequest(3, "a/a"), new MemoryStream([1, 2, 3]), token);
        var primaryLocation = primarySaved.RequireSuccess(_logger, "s3-primary-save");
        Assert.StartsWith($"{S3StorageHandler.Prefix}:primary:", primaryLocation);
        locations.Add(primaryLocation);

        var secondarySaved = await resolver.SaveBlobAsync(conns,
            new BlobStoreRequest(4, "a/a", "secondary"), new MemoryStream([4, 5, 6, 7]), token);
        var secondaryLocation = secondarySaved.RequireSuccess(_logger, "s3-secondary-save");
        Assert.StartsWith($"{S3StorageHandler.Prefix}:secondary:", secondaryLocation);
        locations.Add(secondaryLocation);

        await using (var fetched = (await resolver.FetchBlobAsync(conns, primaryLocation, token))
                         .RequireSuccess(_logger, "s3-primary-fetch"))
            Assert.Equal(new byte[] { 1, 2, 3 }, await fetched.SaveToArrayAsync(token));

        await using (var fetched = (await resolver.FetchBlobAsync(conns, secondaryLocation, token))
                         .RequireSuccess(_logger, "s3-secondary-fetch"))
            Assert.Equal(new byte[] { 4, 5, 6, 7 }, await fetched.SaveToArrayAsync(token));

        var unknown = await resolver.SaveBlobAsync(conns,
            new BlobStoreRequest(1, "a/a", "missing-instance"), new MemoryStream([9]), token);
        unknown.RequireFailure(_logger, "s3-unknown-instance", Failure.NoHandler);

        var listed = new List<string>();
        await foreach (var locationItem in resolver.ListBlobsAsync(conns, null, token))
            listed.Add(locationItem);
        Assert.Contains(primaryLocation, listed);
        Assert.Contains(secondaryLocation, listed);

        var deleteResults = (await resolver.DeleteBlobsAsync(conns, locations, token)).ToList();
        Assert.All(deleteResults, r => Assert.Equal(default, r.Item2));
        await db.RemoveInflightBlobsAsync(locations, token);
    }

    [Fact]
    public async Task TestS3Storage_LoadUsesPersistedLabelLocatorInsteadOfConfigBucket()
    {
        await using var db = _contextFactory();
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var data = new byte[] { 5, 4, 3, 2 };

        string location;
        using (var writer = _makeS3Handler())
        {
            var writerResolver = new Resolver([writer], _loggerFactory.CreateLogger<Resolver>());
            var saved = await writerResolver.SaveBlobAsync(conns,
                new BlobStoreRequest(data.Length, "a/a"), new MemoryStream(data), token);
            location = saved.RequireSuccess(_logger, "s3-save-persist-locator");
        }

        // Same label/default, but different service URL/bucket in local config. The immutable durable row must
        // win for both read and subsequent writes.
        var mismatchedOptions = _makeS3Options();
        mismatchedOptions.ServiceUrl = "http://127.0.0.1:1";
        mismatchedOptions.Bucket = GarageFixture.SecondaryBucket;
        mismatchedOptions.Prefix = "wrong-prefix";
        using var reader = new S3StorageHandler(Options.Create(mismatchedOptions),
            _loggerFactory.CreateLogger<S3StorageHandler>());
        var readerResolver = new Resolver([reader], _loggerFactory.CreateLogger<Resolver>());
        await using (var fetched = (await readerResolver.FetchBlobAsync(conns, location, token))
                         .RequireSuccess(_logger, "s3-fetch-persisted-locator"))
            Assert.Equal(data, await fetched.SaveToArrayAsync(token));

        var data2 = new byte[] { 1, 1, 2, 3, 5 };
        var saved2 = await readerResolver.SaveBlobAsync(conns,
            new BlobStoreRequest(data2.Length, "a/a"), new MemoryStream(data2), token);
        var location2 = saved2.RequireSuccess(_logger, "s3-save-persisted-locator");
        await using (var fetched2 = (await readerResolver.FetchBlobAsync(conns, location2, token))
                         .RequireSuccess(_logger, "s3-fetch-second-persisted-locator"))
            Assert.Equal(data2, await fetched2.SaveToArrayAsync(token));

        var labelRow = await db.S3Labels.AsNoTracking()
            .SingleAsync(l => l.Label == "default", token);
        Assert.Null(labelRow.Region);
        Assert.Equal(_garageFixture.ServiceUrl, labelRow.ServiceUrl);
        Assert.Equal(GarageFixture.Bucket, labelRow.Bucket);
        Assert.Equal(S3StorageOptions.DefaultPrefix, labelRow.Prefix);

        var deleted = (await readerResolver.DeleteBlobsAsync(conns, [location, location2], token)).ToList();
        Assert.All(deleted, r => Assert.Equal(default, r.Item2));
        await db.RemoveInflightBlobsAsync([location, location2], token);
    }

    [Fact]
    public async Task TestS3Storage_LoadsLegacyUnlabeledLocationFromDefaultInstance()
    {
        await using var db = _contextFactory();
        var options = _makeS3Options();
        using var s3 = new S3StorageHandler(Options.Create(options),
            _loggerFactory.CreateLogger<S3StorageHandler>());
        var resolver = new Resolver([s3], _loggerFactory.CreateLogger<Resolver>());
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var id = Guid.CreateVersion7();
        var data = new byte[] { 8, 8, 8 };
        using (var client = S3StorageHandler.CreateClient(options))
        {
            await client.PutObjectAsync(new Amazon.S3.Model.PutObjectRequest
            {
                BucketName = GarageFixture.Bucket,
                Key = $"{S3StorageOptions.DefaultPrefix}/{id:D}",
                InputStream = new MemoryStream(data),
                UseChunkEncoding = false
            }, token);
        }

        var legacyLocation = $"{S3StorageHandler.Prefix}:{id:D}";
        await using var fetched = (await resolver.FetchBlobAsync(conns, legacyLocation, token))
            .RequireSuccess(_logger, "s3-legacy-fetch");
        Assert.Equal(data, await fetched.SaveToArrayAsync(token));
        var deleteResults = (await resolver.DeleteBlobsAsync(conns, [legacyLocation], token)).ToList();
        Assert.Equal(default, deleteResults[0].Item2);
    }

    [Fact]
    public async Task TestMigrationWorker_EmitsMetricsAndSpan()
    {
        await using var db = _contextFactory();
        var (_, user) = await _nextUserAsync(db);
        var uid = user.RequireUid();
        var sourceData = new byte[] { 4, 4, 4 };
        var blobId = Guid.CreateVersion7();
        var pgConn = await db.GetPostgresConnectionAsync(TestContext.Current.CancellationToken);
        await using (var sourceStream = new MemoryStream(sourceData))
        {
            var inserted = await pgConn.InsertMediaBlobAsync(blobId, sourceStream,
                TestContext.Current.CancellationToken);
            inserted.RequireSuccess(_logger, "insert-legacy-blob-metrics");
        }
        var slug = $"migrate-metrics-{_nextFileId}.a";
        var created = await db.CreateNewMediaAsync(uid, slug,
            new MObject("a/a", _blobLocation(blobId), sourceData.Length),
            TestContext.Current.CancellationToken);
        created.RequireSuccess(_logger, "create-media-metrics");

        var metrics = TestMetrics.Create();
        var measurements = new List<(string Instrument, double Value)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, metrics.Meter))
                listener.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            lock (measurements)
                measurements.Add((instrument.Name, value));
        });
        meterListener.Start();

        var activities = new List<Activity>();
        using var activityListener = new ActivityListener();
        activityListener.ShouldListenTo = source => source.Name == AppTelemetry.SourceName;
        activityListener.Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded;
        activityListener.ActivityStopped = activity =>
        {
            lock (activities)
                activities.Add(activity);
        };
        ActivitySource.AddActivityListener(activityListener);

        using var s3 = _makeS3Handler();
#pragma warning disable CS0618 // legacy handler is exercised by the migration test
        var resolver = new Resolver([s3, new DbStorageHandler()], _loggerFactory.CreateLogger<Resolver>());
#pragma warning restore CS0618
        var services = new ServiceCollection();
        services.AddSingleton(_loggerFactory);
        services.AddScoped(_ => _contextFactory());
        await using var provider = services.BuildServiceProvider();
        var worker = new MediaBlobMigrationWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            resolver,
            Options.Create(new MediaBlobMigrationOptions
            {
                Enabled = true,
                Interval = TimeSpan.FromMinutes(1),
                BatchSize = 100
            }),
            _loggerFactory.CreateLogger<MediaBlobMigrationWorker>(),
            metrics);

        var migrated = await worker.SweepAsync(TestContext.Current.CancellationToken);
        Assert.True(migrated >= 1);

        (string Instrument, double Value)[] measurementSnapshot;
        lock (measurements)
            measurementSnapshot = [.. measurements];
        Activity[] activitySnapshot;
        lock (activities)
            activitySnapshot = [.. activities];
        Assert.Contains(measurementSnapshot, m =>
            m.Instrument == "csssg.media.migration.sweeps" && Math.Abs(m.Value - 1d) < 0.0001);
        Assert.Contains(measurementSnapshot, m => m is
        {
            Instrument: "csssg.media.migration.migrated_blobs",
            Value: >= 1
        });
        Assert.Contains(activitySnapshot, activity => activity.DisplayName == "media.migration.sweep");
        Assert.Contains(activitySnapshot, activity =>
            activity.DisplayName == "repo.media.migration.sweep"
            && Equals(activity.GetTagItem("csssg.result"), "success"));
    }

    [Fact]
    public async Task TestMigrationWorker_RecordsFailedBlobMetric()
    {
        await using var db = _contextFactory();
        var (_, user) = await _nextUserAsync(db);
        var missingLocation = _blobLocation(Guid.CreateVersion7());
        var slug = $"migrate-missing-{_nextFileId}.a";
        var created = await db.CreateNewMediaAsync(user.RequireUid(), slug,
            new MObject("a/a", missingLocation, 1), TestContext.Current.CancellationToken);
        created.RequireSuccess(_logger, "create-media-missing-source");

        var metrics = TestMetrics.Create();
        long failedCount = 0;
        long sweeps = 0;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, metrics.Meter))
                listener.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            switch (instrument.Name)
            {
                case "csssg.media.migration.failed_blobs":
                    Interlocked.Add(ref failedCount, value);
                    break;
                case "csssg.media.migration.sweeps":
                    Interlocked.Add(ref sweeps, value);
                    break;
            }
        });
        meterListener.Start();

        using var s3 = _makeS3Handler();
#pragma warning disable CS0618 // legacy handler is exercised by the migration test
        var resolver = new Resolver([s3, new DbStorageHandler()], _loggerFactory.CreateLogger<Resolver>());
#pragma warning restore CS0618
        var services = new ServiceCollection();
        services.AddSingleton(_loggerFactory);
        services.AddScoped(_ => _contextFactory());
        await using var provider = services.BuildServiceProvider();
        var worker = new MediaBlobMigrationWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            resolver,
            Options.Create(new MediaBlobMigrationOptions
            {
                Enabled = true,
                Interval = TimeSpan.FromMinutes(1),
                BatchSize = 100
            }),
            _loggerFactory.CreateLogger<MediaBlobMigrationWorker>(),
            metrics);

        _ = await worker.SweepAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, sweeps);
        Assert.True(failedCount >= 1, $"expected at least one failed blob, got {failedCount}");
    }

#pragma warning disable CS0618 // legacy handler is exercised by the migration test
    [Fact]
    public async Task TestMigrationWorker_MovesLegacyDbBlobToS3()
    {
        await using var db = _contextFactory();
        var (_, user) = await _nextUserAsync(db);
        var uid = user.RequireUid();

        var sourceData = new byte[] { 7, 6, 5, 4, 3 };
        var blobId = Guid.CreateVersion7();
        var pgConn = await db.GetPostgresConnectionAsync(TestContext.Current.CancellationToken);
        await using (var sourceStream = new MemoryStream(sourceData))
        {
            var inserted = await pgConn.InsertMediaBlobAsync(blobId, sourceStream,
                TestContext.Current.CancellationToken);
            inserted.RequireSuccess(_logger, "insert-legacy-blob");
        }
        var sourceLocation = _blobLocation(blobId);
        var slug = $"migrate-{_nextFileId}.a";
        var created = await db.CreateNewMediaAsync(uid, slug,
            new MObject("a/a", sourceLocation, sourceData.Length), TestContext.Current.CancellationToken);
        created.RequireSuccess(_logger, "create-media");

        using var s3 = _makeS3Handler();
        var dbHandler = new DbStorageHandler();
        var resolver = new Resolver([s3, dbHandler], _loggerFactory.CreateLogger<Resolver>());
        var migrated = await MediaBlobMigrationWorker.MigrateBatchAsync(resolver,
            new StorageConnections(db), s3, 100, _logger, TestContext.Current.CancellationToken);
        Assert.True(migrated >= 1);

        var revisionLocation = await db.MediaRevisions
            .Where(r => r.Media.Slug == slug)
            .Select(r => r.Location)
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.StartsWith($"{S3StorageHandler.Prefix}:", revisionLocation);

        await using var fetched = (await resolver.FetchBlobAsync(new StorageConnections(db), revisionLocation,
                TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "fetch-migrated");
        var migratedBytes = await fetched.SaveToArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(sourceData, migratedBytes);

        Assert.False(await _blobExistsAsync(db, blobId));
        Assert.False(await _inflightExistsAsync(db, sourceLocation));
        Assert.False(await _inflightExistsAsync(db, revisionLocation));
    }
#pragma warning restore CS0618
}
