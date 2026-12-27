using CsSsg.Src.Post;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Slices.ViewModels.Static;

public record struct StaticListingEntry(
    string Name, string Link, string ContentType, long Size,
    string AuthorHandle, DateTimeOffset LastModified, int RevisionCount, string ToManagePage);

public record struct StaticListing(PostLayout Header, IEnumerable<StaticListingEntry> Entries, string ToNewPage);
