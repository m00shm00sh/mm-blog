using System.Globalization;

using Microsoft.AspNetCore.Antiforgery;

using CsSsg.Src.Post;

namespace CsSsg.Src.Slices.ViewModels.Post;

/// <summary>
/// Common manage-page data shared by posts and media.
/// </summary>
public abstract record ManageEntryBase
{
    protected ManageEntryBase(PostLayout header, string slugName, long size,
        IEnumerable<IRevisionWithAuthor> revisions, EditMetadataActionLinks? editMetadata)
    {
        Header = header;
        SlugName = slugName;
        Size = size;
        Revisions = revisions;
        EditMetadata = editMetadata;
    }

    public PostLayout Header { get; }

    public string SlugName { get; }

    public long Size { get; }

    public IEnumerable<IRevisionWithAuthor> Revisions { get; }

    public EditMetadataActionLinks? EditMetadata { get; }

    public abstract string HeaderLabel { get; }

    public abstract string HeaderValue { get; }

    public abstract string LayoutTitle { get; }

    public abstract string LinkPath { get; }
}

/// <summary>
/// Metadata action links shown on the manage page.
/// </summary>
public record EditMetadataActionLinks(
    AntiforgeryTokenSet Antiforgery,
    IManageCommand.PostVisibility InitialVisibility,
    string RenameActionLink, string PermissionsActionLink, string AuthorActionLink, string DeleteActionLink,
    string PruneActionLink,
    ICollection<IManageCommand.PostVisibility>? ForbiddenVisibilities = null
) : AntiforgeryForm(Antiforgery);

public record ManageEntry : ManageEntryBase
{
    public ManageEntry(PostLayout header, string slugName, string title, long size,
        IEnumerable<IRevisionWithAuthor> revisions, EditMetadataActionLinks? editMetadata)
        : base(header, slugName, size, revisions, editMetadata)
        => Title = title;

    public string Title { get; }

    public override string HeaderLabel => "Title";

    public override string HeaderValue => Title;

    public override string LayoutTitle => $"Manage post: {Title}";

    public override string LinkPath => $"/blog/{SlugName}";
}

public record PostRevisionViewEntry : RevisionViewBase
{
    public PostRevisionViewEntry(int contentLength, string title, string linkAtRevision)
        : base(linkAtRevision)
    {
        ContentLength = contentLength;
        Title = title;
    }

    public int ContentLength { get; }

    public string Title { get; }

    public override string Label1 => "Content length";

    public override string Value1 => ContentLength.ToString(CultureInfo.InvariantCulture);

    public override string Label2 => "Title";

    public override string Value2 => Title;
}
