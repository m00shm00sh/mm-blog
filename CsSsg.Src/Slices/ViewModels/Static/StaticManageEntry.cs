using System.Globalization;
using Microsoft.AspNetCore.Antiforgery;

using CsSsg.Src.Post;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Slices.ViewModels.Static;

public record StaticManageEntry : ManageEntryBase
{
    public StaticManageEntry(PostLayout header, string slugName, string contentType, long size,
        IEnumerable<IRevisionWithAuthor> revisions, AntiforgeryTokenSet antiforgery,
        string renameActionLink, string deleteActionLink)
        : base(header, slugName, size, revisions, null)
    {
        ContentType = contentType;
        Antiforgery = antiforgery;
        RenameActionLink = renameActionLink;
        DeleteActionLink = deleteActionLink;
    }

    private string ContentType { get; }

    public AntiforgeryTokenSet Antiforgery { get; }

    public string RenameActionLink { get; }

    public string DeleteActionLink { get; }

    public override string HeaderLabel => "Type";

    public override string HeaderValue => ContentType;

    public override string LayoutTitle => $"Manage static asset: {SlugName}";

    public override string LinkPath => $"/static/{SlugName}";
}

public record StaticRevisionViewEntry : RevisionViewBase
{
    public StaticRevisionViewEntry(long size, string contentType, string linkAtRevision)
        : base(linkAtRevision)
    {
        Size = size;
        ContentType = contentType;
    }

    private long Size { get; }

    private string ContentType { get; }

    public override string Label1 => "Content type";

    public override string Value1 => ContentType;

    public override string Label2 => "Size";

    public override string Value2 => Size.ToString(CultureInfo.InvariantCulture);
}
