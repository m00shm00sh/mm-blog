using System.Text.Json;
using HeyRed.Mime;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Bulk;
using MediaEntry = CsSsg.Src.Media.Entry;
using CsSsg.Src.Post;

namespace CsSsg.ConsoleLoader.Worker;

/// <summary>
/// Loads media assets first, rewrites Markdown media links to the resolved media slugs, then uploads posts.
/// </summary>
internal sealed partial class LoadRunner(ILoggerFactory loggerFactory, Client client)
{
    private const int BatchSize = FileWorker.BatchSize;
    private readonly ILogger<LoadRunner> _logger = loggerFactory.CreateLogger<LoadRunner>();
    private readonly MediaWorker _mediaWorker = new();
    private readonly PostWorker _postWorker = new();

    internal sealed record PreparedContent(string File, string Slug, Contents Contents);

    internal async Task RunAsync(IReadOnlyList<(string File, DateTime LastWriteUtc)> mediaFiles,
        IReadOnlyList<(string File, DateTime LastWriteUtc)> contentFiles, CancellationToken token)
    {
        var assetResolutions = await _uploadAssetsAsync(mediaFiles, token);
        await _uploadContentAsync(contentFiles, assetResolutions, token);
    }

    internal static List<MediaUpload> BuildUploads(IReadOnlyList<string> files)
    {
        var uploads = new List<MediaUpload>();
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var filename = Path.GetFileName(file);
            var contentType = MimeTypesMap.GetMimeType(filename)
                ?? throw new InvalidOperationException($"could not infer type for {filename}");
            var slug = MediaEntry.SlugifyFilename(filename);
            uploads.Add(new MediaUpload($"media-{i}", slug, file, filename, contentType));
        }

        // Detect local slug collisions before any network upload is attempted.
        foreach (var group in uploads.GroupBy(item => item.Slug, StringComparer.Ordinal))
        {
            var matches = group.ToList();
            if (matches.Count > 1)
                throw new SlugCollisionException(group.Key, [.. matches.Select(m => m.Path)]);
        }
        return uploads;
    }

    private async Task<Dictionary<string, AssetResolution>> _uploadAssetsAsync(
        IReadOnlyList<(string File, DateTime LastWriteUtc)> mediaFiles, CancellationToken token)
    {
        var uploads = BuildUploads([.. mediaFiles.Select(item => item.File)]);
        var resolutions = new Dictionary<string, AssetResolution>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in uploads.Chunk(BatchSize))
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<BulkItemOutcome> outcomes;
            try
            {
                outcomes = await client.PostBulkMediaUpsertAsync(batch, token);
            }
            catch (HttpRequestException e)
            {
                foreach (var item in batch)
                {
                    resolutions[item.Filename] = AssetResolution.Failed();
                    LogFileResult(item.Path, $"Error: {(int?)e.StatusCode}: {e.Message}");
                }
                continue;
            }

            var successes = new List<(MediaUpload Item, string Slug)>();
            for (var i = 0; i < batch.Length; i++)
            {
                var item = batch[i];
                var outcome = i < outcomes.Count ? outcomes[i] : null;
                if (outcome is not { Success: true })
                {
                    resolutions[item.Filename] = AssetResolution.Failed();
                    LogFileResult(item.Path, $"Error: {outcome?.ErrorMessage ?? "missing bulk upsert result"}");
                    continue;
                }

                var resolvedSlug = _extractSlug(outcome.Data) ?? item.Slug;
                successes.Add((item, resolvedSlug));
                resolutions[item.Filename] = AssetResolution.Success(resolvedSlug);
                LogFileResult(item.Path, $"Success: {resolvedSlug}");
            }

            if (successes.Count == 0)
                continue;
            var errors = await _mediaWorker.BulkSetTagsAsync(
                [.. successes.Select(s => s.Slug)], client, token);
            for (var i = 0; i < successes.Count && i < errors.Count; i++)
            {
                if (errors[i] is not { } error)
                    continue;
                var item = successes[i].Item;
                resolutions[item.Filename] = AssetResolution.Failed();
                LogFileResult(item.Path, $"Error: {error}");
            }
        }

        return resolutions;
    }

    internal static async Task<(List<PreparedContent> Posts, List<(string File, string Error)> Errors)>
        PrepareContentAsync(IReadOnlyList<string> files,
            IReadOnlyDictionary<string, AssetResolution> assetResolutions, CancellationToken token)
    {
        var posts = new List<PreparedContent>();
        var errors = new List<(string File, string Error)>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var markdown = await File.ReadAllTextAsync(file, token);
            var rewrite = MarkdownHandler.RewriteMediaLinks(markdown, assetResolutions);
            if (rewrite.FailedAssets.Count > 0)
            {
                errors.Add((file,
                    $"referenced asset upload failed: {string.Join(", ", rewrite.FailedAssets)}"));
                continue;
            }

            var title = MarkdownHandler.InferTitleOfMarkdownViaH1(rewrite.Markdown);
            if (title is null)
            {
                errors.Add((file, "could not infer title from first heading"));
                continue;
            }

            var contents = new Contents(Title: title, Body: rewrite.Markdown);
            posts.Add(new PreparedContent(file, contents.ComputeSlugName(), contents));
        }
        return (posts, errors);
    }

    private async Task _uploadContentAsync(IReadOnlyList<(string File, DateTime LastWriteUtc)> contentFiles,
        IReadOnlyDictionary<string, AssetResolution> assetResolutions, CancellationToken token)
    {
        var (posts, prepareErrors) = await PrepareContentAsync(
            [.. contentFiles.Select(item => item.File)], assetResolutions, token);
        foreach (var (file, error) in prepareErrors)
            LogFileResult(file, $"Error: {error}");

        foreach (var batch in posts.Chunk(BatchSize))
        {
            token.ThrowIfCancellationRequested();
            var items = batch.Select((post, index) =>
                new BulkItem<Contents>($"post-{index}", new BulkTarget(Slug: post.Slug), post.Contents)).ToList();
            IReadOnlyList<BulkItemOutcome> outcomes;
            try
            {
                outcomes = await client.PostBulkJsonAsync("/api/v1/bulk/blog/upsert", items, token);
            }
            catch (HttpRequestException e)
            {
                foreach (var post in batch)
                    LogFileResult(post.File, $"Error: {(int?)e.StatusCode}: {e.Message}");
                continue;
            }

            var successful = new List<(string File, string Slug)>();
            for (var i = 0; i < batch.Length; i++)
            {
                var post = batch[i];
                var outcome = i < outcomes.Count ? outcomes[i] : null;
                if (outcome is not { Success: true })
                {
                    LogFileResult(post.File, $"Error: {outcome?.ErrorMessage ?? "missing bulk upsert result"}");
                    continue;
                }
                var slug = _extractSlug(outcome.Data) ?? post.Slug;
                successful.Add((post.File, slug));
                LogFileResult(post.File, $"Success: {slug}");
            }

            if (successful.Count == 0)
                continue;
            var errors = await _postWorker.BulkSetTagsAsync(
                [.. successful.Select(s => s.Slug)], client, token);
            for (var i = 0; i < successful.Count && i < errors.Count; i++)
                if (errors[i] is { } error)
                    LogFileResult(successful[i].File, $"Error: {error}");
        }
    }

    private static string? _extractSlug(JsonElement? data)
        => data is { ValueKind: JsonValueKind.Object } element
           && element.TryGetProperty("slug", out var slug)
            ? slug.GetString()
            : null;

    [LoggerMessage(LogLevel.Information, "{file}: {result}")]
    partial void LogFileResult(string file, string result);
}
