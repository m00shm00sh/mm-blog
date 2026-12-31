namespace CsSsg.StaticLoader.Worker;

internal sealed record StaticUpload(string Id, string Slug, string Path, string Filename, string ContentType);

internal sealed class SlugCollisionException(string slug, IReadOnlyCollection<string> files)
    : Exception($"upload slug collision for '{slug}' between files: {string.Join(", ", files)}");
