using Microsoft.Extensions.Options;

namespace CsSsg.Src.Search;

/// <summary>
/// Periodically drains pending post search embedding work. Disabled by default until an embedding provider is
/// enabled in configuration.
/// </summary>
internal sealed class PostSearchEmbeddingWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<SearchOptions> options,
    ILogger<PostSearchEmbeddingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        if (!opts.Embeddings.Enabled)
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<PostSearchEmbeddingProcessor>();
                await processor.ProcessPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Post search embedding sweep failed");
            }

            try
            {
                await Task.Delay(opts.Embeddings.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
