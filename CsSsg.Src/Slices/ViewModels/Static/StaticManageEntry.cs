using Microsoft.AspNetCore.Antiforgery;

using CsSsg.Src.Post;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Slices.ViewModels.Static;

public record StaticManageEntry : ManageEntryBase
{
    public StaticManageEntry(PostLayout header, string slugName, string contentType, long size,
        IEnumerable<IRevisionWithAuthor> revisions, AntiforgeryTokenSet antiforgery,
        string renameActionLink, string deleteActionLink, string pruneActionLink)
        : base(header, slugName, size, revisions, null)
    {
        ContentType = contentType;
        Antiforgery = antiforgery;
        RenameActionLink = renameActionLink;
        DeleteActionLink = deleteActionLink;
        PruneActionLink = pruneActionLink;
    }

    private string ContentType { get; }

    public AntiforgeryTokenSet Antiforgery { get; }

    public string RenameActionLink { get; }

    public string DeleteActionLink { get; }

    public string PruneActionLink { get; }

    public override string HeaderLabel => "Type";

    public override string HeaderValue => ContentType;

    public override string LayoutTitle => $"Manage static asset: {SlugName}";

    public override string LinkPath => $"/static/{SlugName}";
}
