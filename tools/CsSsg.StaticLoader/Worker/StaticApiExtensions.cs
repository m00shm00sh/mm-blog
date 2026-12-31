using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using CsSsg.Src.Bulk;
using CsSsg.Src.Static;
using CsSsg.Tooling;

namespace CsSsg.StaticLoader.Worker;

internal static class StaticApiExtensions
{
    internal static Task<IReadOnlyList<BulkItemOutcome>> PostBulkStaticUpsertAsync(this BulkApiClient client,
        IReadOnlyList<StaticUpload> uploads, CancellationToken token)
        => client.PostBulkMultipartAsync("/api/v1/bulk/static/upsert", uploads, BuildStaticForm, token);

    private static MultipartFormDataContent BuildStaticForm(IReadOnlyList<StaticUpload> uploads)
    {
        var form = new MultipartFormDataContent();
        var manifest = new BulkRequest<BulkStaticManifestItem>
        {
            Items = [.. uploads.Select(upload => new BulkStaticManifestItem(upload.Id,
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
