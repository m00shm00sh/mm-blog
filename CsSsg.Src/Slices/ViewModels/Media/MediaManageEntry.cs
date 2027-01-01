using System.Globalization;

using CsSsg.Src.Post;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Slices.ViewModels.Media;

public record MediaManageEntry : ManageEntryBase
{
    public MediaManageEntry(PostLayout header, string slugName, string contentType, long size,
        long totalSize, IEnumerable<IRevisionWithAuthor> revisions, EditMetadataActionLinks? editMetadata)
        : base(header, slugName, size, revisions, editMetadata)
    {
        ContentType = contentType;
        TotalSize = totalSize;
    }

    public string ContentType { get; }

    public long TotalSize { get; }

    public override string HeaderLabel => "Type";

    public override string HeaderValue => ContentType;

    public override string LayoutTitle => $"Manage media: {SlugName}";

    public override string LinkPath => $"/media/{SlugName}";
}

public record MediaRevisionViewEntry : RevisionViewBase
{
    public MediaRevisionViewEntry(long size, string contentType, string linkAtRevision)
        : base(linkAtRevision)
    {
        Size = size;
        ContentType = contentType;
    }

    public long Size { get; }

    public string ContentType { get; }

    public override string Label1 => "Content type";

    public override string Value1 => ContentType;

    public override string Label2 => "Size";

    public override string Value2 => Size.ToString(CultureInfo.InvariantCulture);
}
