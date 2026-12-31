using System.Diagnostics.CodeAnalysis;

﻿namespace CsSsg.Src.Db;

[SuppressMessage("ReSharper", "PropertyCanBeMadeInitOnly.Global")]
public class User : IHasTag<UserRole>
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public string Email { get; set; } = null!;

    public string PassV2 { get; set; } = null!;

    public int PVer { get; set; }

    public virtual ICollection<MediaRevision> MediaRevisions { get; set; } = new List<MediaRevision>();

    public virtual ICollection<MediaTagHistory> MediaTagHistories { get; set; } = new List<MediaTagHistory>();

    public virtual ICollection<Medium> MediumAuthors { get; set; } = new List<Medium>();

    public virtual ICollection<Medium> MediumLatestRevisionAuthors { get; set; } = new List<Medium>();

    public virtual ICollection<StaticAsset> StaticAssets { get; set; } = new List<StaticAsset>();

    public virtual ICollection<StaticAsset> StaticLatestRevisionAuthors { get; set; } = new List<StaticAsset>();

    public virtual ICollection<StaticRevision> StaticRevisions { get; set; } = new List<StaticRevision>();

    public virtual ICollection<Post> PostAuthors { get; set; } = new List<Post>();

    public virtual ICollection<Post> PostLatestRevisionAuthors { get; set; } = new List<Post>();

    public virtual ICollection<PostRevision> PostRevisions { get; set; } = new List<PostRevision>();

    public virtual ICollection<PostTagHistory> PostTagHistories { get; set; } = new List<PostTagHistory>();

    public virtual ICollection<PostComment> PostComments { get; set; } = new List<PostComment>();

    public virtual ICollection<UserRole> Tags { get; set; } = new List<UserRole>();

    public virtual ICollection<UserRoleHistory> RoleHistories { get; set; } = new List<UserRoleHistory>();

    public virtual ICollection<UserRoleHistory> AuthoredRoleHistories { get; set; } =
        new List<UserRoleHistory>();

    public virtual ICollection<ApiKey> ApiKeys { get; set; } = new List<ApiKey>();

    public virtual ICollection<ApiKey> CreatedApiKeys { get; set; } = new List<ApiKey>();
}
