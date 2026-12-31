using System.Diagnostics.CodeAnalysis;

namespace CsSsg.Src.Db;

[SuppressMessage("ReSharper", "ClassWithVirtualMembersNeverInherited.Global")]
[SuppressMessage("ReSharper", "PropertyCanBeMadeInitOnly.Global")]
public class StaticRevision : IStoredContentRevision
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public int ContentLength { get; set; }

    public string ContentType { get; set; } = null!;

    public Guid? AuthorId { get; set; }

    public Guid AssetId { get; set; }

    public int RevisionNumber { get; set; }

    public string Location { get; set; } = null!;

    public virtual User? Author { get; set; }

    public virtual StaticAsset Asset { get; set; } = null!;
}
