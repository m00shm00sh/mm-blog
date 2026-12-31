using HeyRed.Mime;

using CsSsg.Src.SharedTypes;

namespace CsSsg.StaticLoader.Worker;

internal static class StaticUploadPlanner
{
    internal static IReadOnlyList<StaticUpload> Build(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
            throw new ArgumentException("at least one input file is required");

        var uploads = new List<StaticUpload>(files.Count);
        var seenSlugs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < files.Count; i++)
        {
            var path = files[i];
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException($"input file path at argument {i + 1} is empty");
            if (!File.Exists(path))
                throw new FileNotFoundException($"input file not found: {path}", path);

            var filename = Path.GetFileName(path);
            var slug = Slug.SlugifyFilename(filename);
            if (string.IsNullOrWhiteSpace(slug))
                throw new ArgumentException($"could not derive a slug from file name: {filename}");
            if (seenSlugs.TryGetValue(slug, out var firstPath))
                throw new SlugCollisionException(slug, [firstPath, path]);
            seenSlugs[slug] = path;

            var contentType = MimeTypesMap.GetMimeType(filename);
            if (string.IsNullOrWhiteSpace(contentType))
                contentType = "application/octet-stream";
            uploads.Add(new StaticUpload($"static-{i}", slug, path, filename, contentType));
        }

        return uploads;
    }
}
