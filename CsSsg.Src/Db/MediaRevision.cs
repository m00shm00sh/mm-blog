using System.Diagnostics.CodeAnalysis;

﻿namespace CsSsg.Src.Db;

[SuppressMessage("ReSharper", "ClassWithVirtualMembersNeverInherited.Global")]
public class MediaRevision : IStoredContentRevision
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public int ContentLength { get; set; }

    public string ContentType { get; set; } = null!;

    public Guid? AuthorId { get; set; }

    public Guid MediaId { get; set; }

    public int RevisionNumber { get; set; }

    public string Location { get; set; } = null!;

    public virtual User? Author { get; set; }

    public virtual Medium Media { get; set; } = null!;

    public virtual ICollection<Medium> MediaNavigation { get; set; } = new List<Medium>();
}
