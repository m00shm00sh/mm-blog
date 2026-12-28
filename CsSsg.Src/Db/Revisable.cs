namespace CsSsg.Src.Db;

public interface IRevision
{
    public int RevisionNumber { get; set; }
}

public interface IRevisionWithAuthor : IRevision
{
    public Guid? AuthorId { get; set; }
}

/// <summary>
/// A stored blob revision shared by media and static asset revisions.
/// </summary>
public interface IStoredContentRevision : IRevisionWithAuthor
{
    public Guid Id { get; }

    public DateTime UpdatedAt { get; }

    public int ContentLength { get; }

    public string ContentType { get; }

    public string Location { get; }
}

public interface IHasRevision<TRevision>
where TRevision : IRevision
{
    public ICollection<TRevision> ContentRevisions { get; set; }

    public Guid? LatestContentRevisionId { get; set; }

    public TRevision? LatestContentRevision { get; set; }

    public int NumberOfRevisions { get; set; }
}

public interface IHasRevisionWithAuthor<TRevision> : IHasRevision<TRevision>
where TRevision : IRevisionWithAuthor
{
    public Guid? LatestRevisionAuthorId { get; set; }

    public User? LatestRevisionAuthor { get; set; }
}
