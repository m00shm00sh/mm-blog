using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

using Microsoft.Extensions.Options;

using CsSsg.Src.Db;
using CsSsg.Src.Storage;
using CsSsg.Src.Observability;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

/// <summary>
/// Configuration for the background migration of legacy database media blobs to S3 storage.
/// </summary>
[SuppressMessage("ReSharper", "PropertyCanBeMadeInitOnly.Global")]
internal sealed class MediaBlobMigrationOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>How long to wait between migration passes.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Maximum number of revision rows to inspect per database page.</summary>
    public int BatchSize { get; set; } = 100;
}

/// <summary>
/// Copies media blobs referenced by legacy <c>dbmediastorage:</c> revisions into S3 storage, updates the
/// revision location transactionally, and removes the old database blob. Safe to run concurrently and to
/// restart after crashes: every write is journaled before touching storage and every location swap is
/// conditional on the revision still pointing at the old location.
/// </summary>
[SuppressMessage("ReSharper", "ReplaceWithPrimaryConstructorParameter")]
internal sealed class MediaBlobMigrationWorker(
    IServiceScopeFactory scopeFactory,
    Resolver resolver,
    IOptions<MediaBlobMigrationOptions> options,
    ILogger<MediaBlobMigrationWorker> logger,
    AppMetrics metrics) : BackgroundService
{
    private readonly MediaBlobMigrationOptions _options = options.Value;
    private readonly AppMetrics _metrics = metrics;
#pragma warning disable CS0618 // legacy handler is retained specifically for migration and rollback
    private const string LegacyPrefix = DbStorageHandler.Prefix;
#pragma warning restore CS0618

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            MediaBlobMigrationLogging.LogDisabled(logger);
            return;
        }

        if (FindDestination() is null)
        {
            MediaBlobMigrationLogging.LogNoDestination(logger);
            return;
        }

        if (resolver.FindHandlerForUri($"{LegacyPrefix}:{Guid.Empty:D}") is null)
        {
            MediaBlobMigrationLogging.LogNoLegacySource(logger);
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                MediaBlobMigrationLogging.LogSweepFailed(logger, ex);
            }

            try
            {
                await Task.Delay(_options.Interval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private IStorageHandler? FindDestination()
        => resolver.FindStoreHandler(new BlobStoreRequest(0, "application/octet-stream"), LegacyPrefix);

    [SuppressMessage("ReSharper", "ExplicitCallerInfoArgument")]
    internal async Task<int> SweepAsync(CancellationToken token)
    {
        using var activity = AppTelemetry.ActivitySource.StartActivity("media.migration.sweep");
        _metrics.MediaMigrationSweeps.Add(1);

        try
        {
            using var operation = RepositoryOperation.Start("repo.media.migration.sweep", "update");
            var destination = FindDestination();
            if (destination is null)
            {
                operation.SetResult("success");
                activity?.SetTag("csssg.result", "success");
                return 0;
            }

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conns = new StorageConnections(db);
            var migrated = await MigrateBatchAsync(resolver, conns, destination, _options.BatchSize, logger,
                token, _metrics);
            operation.SetResult("success");
            activity?.SetTag("csssg.result", "success");
            return migrated;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            activity?.SetTag("csssg.result", "cancelled");
            throw;
        }
        catch
        {
            _metrics.MediaMigrationFailures.Add(1);
            activity?.SetTag("csssg.result", "error");
            activity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
    }

    /// <summary>
    /// Migrates all legacy rows visible in this pass, paging by revision id. Failures are logged and retried
    /// on the next pass; rows are never revisited within the same pass to avoid spinning.
    /// </summary>
    internal static async Task<int> MigrateBatchAsync(Resolver resolver, StorageConnections conns,
        IStorageHandler destination, int batchSize, ILogger logger, CancellationToken token,
        AppMetrics? metrics = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var migrated = 0;
        var afterRevisionId = Guid.Empty;
        while (true)
        {
            var page = await conns.DbContext.ListMediaRevisionsForMigrationAsync(LegacyPrefix, afterRevisionId,
                batchSize, token);
            if (page.Count == 0)
                break;

            afterRevisionId = page[^1].RevisionId;
            foreach (var row in page)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    switch (await MigrateOneAsync(resolver, conns, destination, row, logger, token))
                    {
                        case MigrationOutcome.Migrated:
                            migrated++;
                            metrics?.MediaMigrationMigratedBlobs.Add(1);
                            break;
                        case MigrationOutcome.Failed:
                            metrics?.MediaMigrationFailedBlobs.Add(1);
                            break;
                        case MigrationOutcome.Skipped:
                            break;
                        default:
                            throw new InvalidOperationException("unexpected migration outcome");
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    metrics?.MediaMigrationFailedBlobs.Add(1);
                    MediaBlobMigrationLogging.LogMigrationFailed(logger, row.Location, ex);
                }
            }
        }

        if (migrated > 0)
            MediaBlobMigrationLogging.LogMigrated(logger, migrated);
        return migrated;
    }

    private enum MigrationOutcome
    {
        Migrated,
        Skipped,
        Failed
    }

    private static async Task<MigrationOutcome> MigrateOneAsync(Resolver resolver, StorageConnections conns,
        IStorageHandler destination, MediaMigrationRow row, ILogger logger, CancellationToken token)
    {
        var fetched = await resolver.FetchBlobAsync(conns, row.Location, token);
        var sourceStream = fetched.Case switch
        {
            Stream s => s,
            Failure => null,
            _ => throw new InvalidOperationException("unexpected state: fetched == bottom")
        };
        if (sourceStream is null)
        {
            var failure = (Failure)fetched.Case;
            if (failure != Failure.NotFound)
                MediaBlobMigrationLogging.LogSourceFetchFailed(logger, row.Location, failure);
            return MigrationOutcome.Failed;
        }

        var buffer = new MemoryStream(Math.Max(0, row.ContentLength));
        await using (buffer)
        {
            try
            {
                await sourceStream.CopyToAsync(buffer, token);
            }
            finally
            {
                // The database fetch holds a reader on the shared connection until it is disposed; release it
                // before writing the journal or touching storage through the database handler.
                await sourceStream.DisposeAsync();
            }
            buffer.Position = 0;

            var saveName = Guid.CreateVersion7();
            var saved = await resolver.SaveBlobWithHandlerAsync(conns, destination, saveName, buffer, token);
            if (saved.Case is Failure savedFailure)
            {
                MediaBlobMigrationLogging.LogSaveFailed(logger, row.Location, savedFailure);
                // The pending-write journal row is intentionally left for the garbage collector: a failed write
                // may still have created the object before failing.
                return MigrationOutcome.Failed;
            }
            var newLocation = (string)saved.Case;

            if (!await conns.DbContext.TryMoveMediaRevisionLocationAsync(row.RevisionId, row.Location,
                    newLocation, token))
            {
                // Another worker migrated or deleted the revision while we copied it. Remove the unused new blob
                // and let the journal collector handle any delete failure.
                var results = await resolver.DeleteBlobsAsync(conns, [newLocation], token);
                await conns.DbContext.RemoveCompletedInflightBlobsAsync(results, token);
                return MigrationOutcome.Skipped;
            }

            if (await conns.DbContext.IsLocationReferencedAsync(row.Location, token))
            {
                // The old blob is still used by another revision; the GC will clear the pending-delete record.
                return MigrationOutcome.Migrated;
            }

            var deleteResults = await resolver.DeleteBlobsAsync(conns, [row.Location], token);
            await conns.DbContext.RemoveCompletedInflightBlobsAsync(deleteResults, token);
            return MigrationOutcome.Migrated;
        }
    }
}

internal static partial class MediaBlobMigrationLogging
{
    [LoggerMessage(LogLevel.Information, "media blob migration is disabled")]
    internal static partial void LogDisabled(ILogger logger);

    [LoggerMessage(LogLevel.Information, "no non-legacy media storage handler; blob migration will not run")]
    internal static partial void LogNoDestination(ILogger logger);

    [LoggerMessage(LogLevel.Information, "no legacy media storage handler; blob migration will not run")]
    internal static partial void LogNoLegacySource(ILogger logger);

    [LoggerMessage(LogLevel.Information, "migrated {count} media blobs from database storage to object storage")]
    internal static partial void LogMigrated(ILogger logger, long count);

    [LoggerMessage(LogLevel.Error, "failed to fetch legacy media blob {location}: {failure}")]
    internal static partial void LogSourceFetchFailed(ILogger logger, string location, Failure failure);

    [LoggerMessage(LogLevel.Error, "failed to save migrated media blob {location}: {failure}")]
    internal static partial void LogSaveFailed(ILogger logger, string location, Failure failure);

    [LoggerMessage(LogLevel.Error, "failed to migrate media blob {location}")]
    internal static partial void LogMigrationFailed(ILogger logger, string location, Exception exception);

    [LoggerMessage(LogLevel.Error, "media blob migration sweep failed")]
    internal static partial void LogSweepFailed(ILogger logger, Exception exception);
}
