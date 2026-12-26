using System.Diagnostics.CodeAnalysis;
namespace CsSsg.Src.Db;

/// <summary>
/// Durable, non-sensitive locator metadata for one S3 media storage instance label.
/// </summary>
/// <remarks>
/// A label maps to (region or service_url, bucket, prefix) for standard AWS S3 or S3-compatible endpoints.
/// Together with the blob UUID from the stored location this universally identifies the object. Credentials are
/// configuration/secrets-only, resolved by label.
/// </remarks>
[SuppressMessage("ReSharper", "PropertyCanBeMadeInitOnly.Global")]
public class S3Label
{
    public string Label { get; set; } = null!;

    public string? Region { get; set; }

    public string Bucket { get; set; } = null!;

    public string? ServiceUrl { get; set; }

    public string Prefix { get; set; } = "media";
}
