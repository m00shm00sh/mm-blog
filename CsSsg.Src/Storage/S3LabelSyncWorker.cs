using Microsoft.Extensions.Options;

using CsSsg.Src.Db;

namespace CsSsg.Src.Storage;

/// <summary>
/// Inserts configured S3 instance labels and their locator mapping -- (region, bucket) for AWS S3 or
/// (service URL, bucket) for Garage/testing mocks and other S3-compatible endpoints -- into the
/// <c>s3_labels</c> table once at startup. Existing label rows are immutable and left untouched; credentials
/// are never persisted.
/// </summary>
internal sealed class S3LabelSyncWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<S3StorageOptions> options,
    ILogger<S3LabelSyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        try
        {
            var resolved = options.Value.Resolve();
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var instance in resolved.Instances.Values)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                await db.InsertS3LabelIfMissingAsync(new S3Label
                {
                    Label = instance.Label,
                    Region = instance.Region,
                    Bucket = instance.Bucket,
                    ServiceUrl = instance.ServiceUrl,
                    Prefix = instance.Prefix
                }, cancellationToken);
            }
            S3LabelSyncLogging.LogSynced(logger, resolved.Instances.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            S3LabelSyncLogging.LogSyncFailed(logger, ex);
        }
    }
}

internal static partial class S3LabelSyncLogging
{
    [LoggerMessage(LogLevel.Information, "synced {count} S3 instance label(s) to s3_labels")]
    internal static partial void LogSynced(ILogger logger, int count);

    [LoggerMessage(LogLevel.Error, "failed to sync configured S3 instance labels to s3_labels")]
    internal static partial void LogSyncFailed(ILogger logger, Exception exception);
}
