using System.Diagnostics.CodeAnalysis;

namespace CsSsg.Src.Db;

[SuppressMessage("ReSharper", "ClassWithVirtualMembersNeverInherited.Global")]
[SuppressMessage("ReSharper", "PropertyCanBeMadeInitOnly.Global")]
public class StaticAsset
    : IIdTable, IHasAuthorAndSlug, IHasUpdatedAt, IHasPermissionsVersion,
        IHasRevisionWithAuthor<StaticRevision>
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public string Slug { get; set; } = null!;

    public Guid AuthorId { get; set; }

    public int PVer { get; set; }

    public Guid? LatestContentRevisionId { get; set; }

    public Guid? LatestRevisionAuthorId { get; set; }

    public int NumberOfRevisions { get; set; }

    public virtual User Author { get; set; } = null!;

    public virtual StaticRevision? LatestContentRevision { get; set; }

    public virtual User? LatestRevisionAuthor { get; set; }

    public virtual ICollection<StaticRevision> ContentRevisions { get; set; } = new List<StaticRevision>();
}
