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
