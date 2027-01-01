using CsSsg.Src.Filters;
using CsSsg.Src.Post;
using CsSsg.Src.SharedTypes;
using static CsSsg.Src.Post.IManageCommand;

namespace CsSsg.Src.Media;

/// <summary>
/// A listing entry representing a Media that can be accessed.
/// </summary>
/// <param name="Slug">Slug (link) name</param>
/// <param name="ContentType">mime content type</param>
/// <param name="Size">Latest revision size</param>
/// <param name="TotalSize">Sum of all revision sizes</param>
/// <param name="AuthorHandle">Email of the user that is the post's current author</param>
/// <param name="LastModified">Timestamp of last modification</param>
/// <param name="AccessLevel">Post access permission level</param>
/// <param name="AuthorId">Author id (for permissions)</param>
/// <param name="Tags">Access tags</param>
/// <param name="RevisionCount">Content/metadata revision count</param>
/// <param name="Revisions">Content revisions list</param>
// NOTE: Entry is always returned from the RepositoryExtensions so there is no need to validate lengths
public readonly record struct Entry(
    string Slug, string ContentType, long Size, long TotalSize,
    string AuthorHandle, DateTimeOffset LastModified,
    AccessLevel AccessLevel, Guid AuthorId, IReadOnlyCollection<string> Tags,
    int RevisionCount, IEnumerable<IRevisionWithAuthor> Revisions
) : IContentEntry, IHasTags, IHasRevisionList, IHasRevisionsWithAuthor
{
    /// Computes slug (link) name from filename
    public static string SlugifyFilename(string fileName)
        => SharedTypes.Slug.SlugifyFilename(fileName);
}

public record struct Stats(string ContentType, long Size, long TotalSize, PostTags Tags,
    IEnumerable<IRevisionWithAuthor> Revisions);