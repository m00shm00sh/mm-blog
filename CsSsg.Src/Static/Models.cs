using CsSsg.Src.Bulk;
using CsSsg.Src.Post;

namespace CsSsg.Src.Static;

/// <summary>
/// A listing entry for a static asset.
/// </summary>
public readonly record struct Entry(
    string Slug,
    string ContentType,
    long Size,
    DateTimeOffset LastModified,
    int RevisionCount,
    IEnumerable<IRevisionWithAuthor> Revisions);


/// <summary>
/// Result of an idempotent static asset upload/upsert.
/// </summary>
public readonly record struct StaticUploadResult(string Slug, bool Created);

/// <summary>
/// One static asset file in a bulk multipart upload manifest.
/// </summary>
public sealed record BulkStaticManifestItem(string? Id = null, BulkTarget? Target = null) : IBulkItem;

/// <summary>
/// Input for one item in a bulk static fetch.
/// </summary>
public sealed record BulkStaticFetchInput(bool IncludeContent = true, bool IncludeRevisions = false);

/// <summary>
/// Input for one item in a bulk static listing.
/// </summary>
public sealed record BulkStaticListInput(int Limit = 100, string? BeforeOrAt = null);
