using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using CsSsg.Src.Bulk;
using CsSsg.Src.Media;
using CsSsg.Tooling;

namespace CsSsg.ConsoleLoader.Worker;

internal static class MediaApiExtensions
{
    internal static Task<IReadOnlyList<BulkItemOutcome>> PostBulkMediaUpsertAsync(this BulkApiClient client,
        IReadOnlyList<MediaUpload> uploads, CancellationToken token)
        => client.PostBulkMultipartAsync("/api/v1/bulk/media/upsert", uploads, BuildMediaForm, token);

    private static MultipartFormDataContent BuildMediaForm(IReadOnlyList<MediaUpload> uploads)
    {
        var form = new MultipartFormDataContent();
        var manifest = new BulkRequest<BulkMediaManifestItem>
        {
            Items = [.. uploads.Select(upload => new BulkMediaManifestItem(upload.Id,
                new BulkTarget(Slug: upload.Slug)))]
        };
        var manifestJson = JsonSerializer.Serialize(manifest, BulkApiClient.JsonOptions);
        form.Add(new StringContent(manifestJson, Encoding.UTF8, "application/json"), "manifest");
        foreach (var upload in uploads)
        {
            var stream = File.OpenRead(upload.Path);
            var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue(upload.ContentType);
            form.Add(content, upload.Id, upload.Filename);
        }

        return form;
    }
}
