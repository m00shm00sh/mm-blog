namespace CsSsg.ConsoleLoader.Worker;

/// <summary>
/// One file part in a bulk media upload request.
/// </summary>
internal sealed record MediaUpload(string Id, string Slug, string Path, string Filename, string ContentType);
