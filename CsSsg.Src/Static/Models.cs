using CsSsg.Src.Post;

namespace CsSsg.Src.Static;

/// <summary>
/// A listing entry for a static asset.
/// </summary>
public readonly record struct Entry(
    string Slug,
    string ContentType,
    long Size,
    string AuthorHandle,
    DateTimeOffset LastModified,
    int RevisionCount,
    IEnumerable<IRevisionWithAuthor> Revisions);

/// <summary>
/// A revision entry for a static asset.
/// </summary>
public readonly record struct Revision(
    int Number,
    string ContentType,
    long Size,
    string AuthorHandle,
    DateTimeOffset Created) : IRevisionWithAuthor;

/// <summary>
/// Static asset contents metadata and storage location.
/// </summary>
public readonly record struct Object(
    string ContentType,
    string ContentLocation,
    long Size,
    DateTimeOffset? LastModified = null);

public record struct Stats(string ContentType, long Size, IEnumerable<IRevisionWithAuthor> Revisions);
