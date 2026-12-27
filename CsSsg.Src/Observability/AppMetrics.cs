using System.Diagnostics.Metrics;

namespace CsSsg.Src.Observability;

/// <summary>
/// Owns the application meter. Instruments are added by the feature areas that emit them.
/// </summary>
internal sealed class AppMetrics
{
    internal const string MeterName = "CsSsg";
    internal const string EntityFrameworkMeterName = "Microsoft.EntityFrameworkCore";

    public AppMetrics(IMeterFactory meterFactory)
    {
        Meter = meterFactory.Create(MeterName);

        ContentOperations = Meter.CreateCounter<long>("csssg.content.operations", "{operation}",
            "Content operations by type, operation, and result.");
        ContentOperationDuration = Meter.CreateHistogram<double>("csssg.content.operation.duration", "s",
            "Duration of content operations.");
        AuthAttempts = Meter.CreateCounter<long>("csssg.auth.attempts", "{attempt}",
            "Authentication attempts by action and result.");
        RateLimitRejections = Meter.CreateCounter<long>("csssg.rate_limit.rejections", "{rejection}",
            "Rate-limited requests by bucket.");
        MediaUploads = Meter.CreateCounter<long>("csssg.media.uploads", "{upload}",
            "Media upload attempts by operation and result.");
        MediaUploadBytes = Meter.CreateHistogram<long>("csssg.media.upload.bytes", "By",
            "Media upload bytes when Content-Length is available.");
        StaticUploads = Meter.CreateCounter<long>("csssg.static.uploads", "{upload}",
            "Static upload attempts by operation and result.");
        StaticUploadBytes = Meter.CreateHistogram<long>("csssg.static.upload.bytes", "By",
            "Static upload bytes when Content-Length is available.");
        StorageGcSweeps = Meter.CreateCounter<long>("csssg.storage.gc.sweeps", "{sweep}",
            "Storage blob garbage-collection sweeps.");
        StorageGcDeletedBlobs = Meter.CreateCounter<long>("csssg.storage.gc.deleted_blobs", "{blob}",
            "Storage blobs deleted by the garbage collector.");
        StorageGcFailures = Meter.CreateCounter<long>("csssg.storage.gc.failures", "{failure}",
            "Failed storage blob garbage-collection sweeps.");
        MediaMigrationSweeps = Meter.CreateCounter<long>("csssg.media.migration.sweeps", "{sweep}",
            "Media blob migration sweeps.");
        MediaMigrationMigratedBlobs = Meter.CreateCounter<long>("csssg.media.migration.migrated_blobs", "{blob}",
            "Media blobs migrated from legacy database storage to object storage.");
        MediaMigrationFailedBlobs = Meter.CreateCounter<long>("csssg.media.migration.failed_blobs", "{blob}",
            "Individual media blob migration attempts that failed or could not proceed.");
        MediaMigrationFailures = Meter.CreateCounter<long>("csssg.media.migration.failures", "{failure}",
            "Failed media blob migration sweeps.");
    }

    internal Meter Meter { get; }

    internal Counter<long> ContentOperations { get; }

    internal Histogram<double> ContentOperationDuration { get; }

    internal Counter<long> AuthAttempts { get; }

    internal Counter<long> RateLimitRejections { get; }

    internal Counter<long> MediaUploads { get; }

    internal Histogram<long> MediaUploadBytes { get; }

    internal Counter<long> StaticUploads { get; }

    internal Histogram<long> StaticUploadBytes { get; }

    internal Counter<long> StorageGcSweeps { get; }

    internal Counter<long> StorageGcDeletedBlobs { get; }

    internal Counter<long> StorageGcFailures { get; }

    internal Counter<long> MediaMigrationSweeps { get; }

    internal Counter<long> MediaMigrationMigratedBlobs { get; }

    internal Counter<long> MediaMigrationFailedBlobs { get; }

    internal Counter<long> MediaMigrationFailures { get; }
}
