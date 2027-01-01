using System.Text;
using System.Text.Json.Serialization;
using LanguageExt;

using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Post;

public interface IHasTags
{
    Guid AuthorId { get; init; }
    IReadOnlyCollection<string> Tags { get; init; }
}

[JsonPolymorphic]
[JsonDerivedType(typeof(Revision), typeDiscriminator: "post_revision")]
[JsonDerivedType(typeof(ContentRevision), typeDiscriminator: "media_revision")]
[JsonDerivedType(typeof(TagRevision), typeDiscriminator: "tag_revision")]
[JsonDerivedType(typeof(CommentRevision), typeDiscriminator: "comment_revision")]
public interface IRevision
{
    int Number { get; init; }
    DateTimeOffset Created { get; init; }
}

[JsonPolymorphic]
[JsonDerivedType(typeof(Revision), typeDiscriminator: "post_revision")]
[JsonDerivedType(typeof(ContentRevision), typeDiscriminator: "media_revision")]
[JsonDerivedType(typeof(TagRevision), typeDiscriminator: "tag_revision")]
public interface IRevisionWithAuthor : IRevision
{
    string AuthorHandle { get; init; }
}

public static class RevisionExtensions
{
    public static readonly Comparer<IRevision> Comparer = Comparer<IRevision>.Create(
        (x, y) => x.Number.CompareTo(y.Number));
}

public interface IHasRevisionList
{
    int RevisionCount { get; init; }
}

public interface IHasRevisionsWithAuthor
{
    IEnumerable<IRevisionWithAuthor> Revisions { get; init; }
}

public readonly record struct TagRevision(
    int Number,
    string AuthorHandle,
    DateTimeOffset Created,
    IReadOnlyCollection<string> Deleted,
    IReadOnlyCollection<string> Added
) : IRevisionWithAuthor;

/// <summary>
/// A listing entry representing a Post that can be accessed.
/// </summary>
/// <param name="Slug">Slug (link) name</param>
/// <param name="LatestTitle">Post title</param>
/// <param name="AccessLevel">Post access permission level</param>
/// <param name="AuthorHandle">Email of the user that is the post's current author</param>
/// <param name="LastModified">Timestamp of last modification</param>
/// <param name="RevisionCount">Content revision count</param>
/// <param name="Revisions">Content/metadata revisions list</param>
/// <param name="AuthorId">Author id (for permissions)</param>
/// <param name="Tags">Access tags</param>
/// <param name="CommentCount">Comment count</param>
// NOTE: Entry is always returned from the RepositoryExtensions so there is no need to validate lengths
public readonly record struct Entry(
    string Slug, string? LatestTitle,
    AccessLevel AccessLevel,
    string AuthorHandle,
    DateTimeOffset LastModified,
    int RevisionCount,
    IEnumerable<IRevisionWithAuthor> Revisions,
    Guid AuthorId,
    IReadOnlyCollection<string> Tags,
    int CommentCount
) : IContentEntry, IHasTags, IHasRevisionsWithAuthor, IHasRevisionList;

/// <summary>
/// A revision entry representing a revision of a Post.
/// </summary>
/// <param name="Number">revision number</param>
/// <param name="Title">title at revision</param>
/// <param name="ContentLength">content length at revision</param>
/// <param name="AuthorHandle">revision author</param>
/// <param name="Created">revision creation time</param>
public readonly record struct Revision(
    int Number,
    string Title, int ContentLength, string AuthorHandle,
    DateTimeOffset Created
) : IRevisionWithAuthor;

public static class EntryExtensions
{
    public static bool HasPublicTag(IReadOnlyCollection<string> tags)
        => tags.Contains(RepositoryConstants.TAG_PUBLIC);
    public static bool HasUnlistedTag(IReadOnlyCollection<string> tags)
        => tags.Contains(RepositoryConstants.TAG_UNLISTED);

    extension<TEntry>(TEntry entry) where TEntry : IHasTags
    {
        public bool IsPublic() => HasPublicTag(entry.Tags);

        public bool IsUnlisted() => HasUnlistedTag(entry.Tags);
    }
}

/// <summary>
/// Post contents.
/// </summary>
/// <param name="Title">Post title</param>
/// <param name="Body">Post body, as a Markdown string</param>
/// <param name="LastModified">Post modify time (if available)</param>
public partial record Contents(
    string Title,
    string Body,
    [field:JsonIgnore] DateTimeOffset? LastModified = null
)
{
    /// Computes slug (link) name for given title
    public static string ComputeSlugName(string title)
        => Slug.Compute(title);

    /// Computes slug (link) name from title
    public string ComputeSlugName() => ComputeSlugName(Title);
}

/// <summary>
/// Post contents with comments.
/// </summary>
/// <see cref="Post"/>
/// <param name="Title">Post title</param>
/// <param name="Body">Post body, as a Markdown string</param>
/// <param name="Comments"></param>
/// <param name="LastModified">Post modify time (if available)</param>
[method: JsonConstructor]
public record PostContents(
    string Title,
    string Body,
    CommentTree Comments,
    DateTimeOffset? LastModified = null
) : Contents(Title, Body, LastModified)
{
    public PostContents(string Title, string Body, DateTimeOffset? LastModified)
        : this(Title, Body, CommentTree.Empty, LastModified)
    {}
}

// ReSharper disable InconsistentNaming (this is a dto for form binding only)
internal readonly record struct EditorFormContents(string title, string contents)
{
    public static implicit operator Contents(EditorFormContents efc)
        => new(efc.title, efc.contents);
}

public record CommentRequest(
    Guid PostId,
    Guid? InReplyToId,
    Guid AuthorId,
    string Contents
);
public record CommentEditRequest(
    Guid CommentId,
    string Contents,
    bool IsRedaction = false
);
/// <summary>
/// Contents-only request used by the comment create, reply, and edit endpoints.
/// </summary>
public record CommentContents(string Contents);
public record Comment(
    Guid Id,
    Guid PostId,
    Guid? InReplyToId,
    string AuthorHandle,
    string LatestContents,
    DateTimeOffset LastModified,
    Guid AuthorId,
    int RevisionCount,
    IEnumerable<IRevision> Revisions
) : CommentRequest(PostId, InReplyToId, AuthorId, LatestContents), IHasRevisionList
{
    /// <summary>
    /// Whether the comment has been redacted. Redacted comments cannot be edited by anyone except a post
    /// write/full-control holder.
    /// </summary>
    [JsonIgnore]
    public bool IsRedacted { get; init; }

    public IReadOnlyCollection<Comment> Replies { get; init; } = [];
}

public sealed record CommentTree(IReadOnlyCollection<Comment> Roots)
{
    public static readonly CommentTree Empty = new([]);
}

public readonly record struct CommentRevision(
    Guid Id,
    int Number,
    DateTimeOffset Created,
    string Contents
) : IRevision;

/// <summary>
/// Base interface for post management commands.
/// <br/>
/// Known commands:
///     <list type="bullet">
///         <item><see cref="IManageCommand.Rename"/></item>
///         <item><see cref="IManageCommand.SetTags"/></item>
///         <item><see cref="IManageCommand.SetAuthor"/></item>
///         <item><see cref="IManageCommand.Delete"/></item>
///     </list>
/// </summary>
public interface IManageCommand
{
    /// <summary>
    /// Rename command.
    /// </summary>
    /// <param name="RenameTo">Name to rename to. This is converted to a slug automatically.</param>
    public record Rename(string RenameTo) : IManageCommand;

    /// <summary>
    ///     Post visibility. Unlisted is a shorthand for public read and
    ///     Public is a shorthand for public read and search.
    /// </summary>
    public enum PostVisibility
    {
        Tags = 1,
        Unlisted,
        Public
    }

    /// <summary>
    ///     Post tags.
    /// </summary>
    public readonly record struct PostTags(PostVisibility Visibility, IEnumerable<string> Tags)
    {
        public PostTags() : this(PostVisibility.Tags) { }
        public PostTags(PostVisibility visibility) : this(visibility, []) { }

        public override string ToString()
        {
            var b = new StringBuilder();
            b.Append("Tags:");
            switch (Visibility)
            {
                case PostVisibility.Unlisted:
                    b.Append(" unlisted");
                    break;
                case PostVisibility.Public:
                    b.Append(" public");
                    break;
            }

            b.AppendJoin("", Tags.Select(s => $" {s}"));
            return b.ToString();
        }
    }

    /// <summary>
    /// Set tags command.
    /// </summary>
    /// <param name="Tags">The new <see cref="IManageCommand.PostTags"/> value</param>
    public record SetTags(PostTags Tags) : IManageCommand;

    /// <summary>
    /// Set new author command.
    /// </summary>
    /// <param name="NewAuthor">new author email</param>
    public record SetAuthor(string NewAuthor) : IManageCommand;

    /// <summary>
    /// Delete post command (this is essentially a tag-only type).
    /// </summary>
    public record Delete : IManageCommand;

    /// <summary>
    /// Prune all non-latest content revisions and history for a content item.
    /// </summary>
    public record PruneRevisions : IManageCommand;

    // Form action the form validator is coming from
    internal enum FormFrom
    {
        Rename = 1,
        _unused0 = 2,
        Author = 3,
        Delete = 4,
        Tags = 5,
        Prune = 6,
    }

    // An all-optional DTO for [FromForm] fails for ASP.NET Minimal (https://github.com/dotnet/aspnetcore/issues/56234)
    // so do the form parsing dance ourselves.
    internal static Either<ArgumentException, IManageCommand> FromForm(IFormCollection form, FormFrom formId)
    {
        switch (formId)
        {
            case FormFrom.Rename:
                var newName = (string?)form["newname"];
                if (string.IsNullOrWhiteSpace(newName))
                    return new ArgumentException("missing or invalid parameter: newname");
                return new Rename(newName);

            case FormFrom.Tags:
                var visibility = (string?)form["visibility"] switch
                {
                    "unlisted" => PostVisibility.Unlisted,
                    "public" => PostVisibility.Public,
                    _ => PostVisibility.Tags
                };
                IReadOnlyList<string> forbidTags =
                    [RepositoryConstants.TAG_UNLISTED, RepositoryConstants.TAG_PUBLIC];
                var newTags = new PostTags(visibility, [])
                {
                    Tags = ((string?)form["tags"])
                           ?.Split(" ")
                           .Select(Contents.ComputeSlugName)
                           .Where(s => !forbidTags.Contains(s))
                        ?? []
                };
                return new SetTags(newTags);

            case FormFrom.Author:
                var newAuthor = (string?)form["newauthor"];
                if (string.IsNullOrWhiteSpace(newAuthor))
                    return new ArgumentException("missing or invalid parameter: newauthor");
                return new SetAuthor(newAuthor);
            case FormFrom.Delete:
                var confirmDelete = ((string?)form["cb_delete"])?.ToLowerInvariant() == "on";
                if (!confirmDelete)
                    return new ArgumentException("missing or invalid parameter: delete confirmation");
                return new Delete();
            case FormFrom.Prune:
                var confirmPrune = ((string?)form["cb_prune"])?.ToLowerInvariant() == "on";
                if (!confirmPrune)
                    return new ArgumentException("missing or invalid parameter: prune confirmation");
                return new PruneRevisions();
            default:
                UnexpectedEnumValueException.VerifyOrThrow(formId);
                throw new ArgumentOutOfRangeException(nameof(formId), $"unhandled form id {formId}");
        }
    }

    public record struct Stats(PostTags Tags, IEnumerable<IRevisionWithAuthor> Revisions);
}
