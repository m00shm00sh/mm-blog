using Microsoft.Extensions.Logging;

using CsSsg.Tooling;

namespace CsSsg.StaticLoader.Worker;

internal sealed partial class StaticUploadRunner(ILoggerFactory loggerFactory, BulkApiClient client, int batchSize)
{
    private readonly ILogger<StaticUploadRunner> _logger = loggerFactory.CreateLogger<StaticUploadRunner>();

    internal async Task<int> RunAsync(IReadOnlyList<StaticUpload> uploads, CancellationToken token)
    {
        var failures = 0;
        foreach (var batch in uploads.Chunk(batchSize))
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<BulkItemOutcome> outcomes;
            try
            {
                outcomes = await client.PostBulkStaticUpsertAsync(batch, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                foreach (var upload in batch)
                {
                    failures++;
                    LogFileResult(upload.Path, $"Error: {ex.Message}");
                }
                continue;
            }

            for (var i = 0; i < batch.Length; i++)
            {
                var upload = batch[i];
                var outcome = i < outcomes.Count ? outcomes[i] : null;
                if (outcome is { Success: true })
                {
                    LogFileResult(upload.Path, $"Success: {outcome.Slug ?? upload.Slug}");
                    continue;
                }

                failures++;
                LogFileResult(upload.Path, $"Error: {outcome?.ErrorMessage ?? "missing bulk upload result"}");
            }
        }

        return failures;
    }

    [LoggerMessage(LogLevel.Information, "{file}: {result}")]
    partial void LogFileResult(string file, string result);
}
