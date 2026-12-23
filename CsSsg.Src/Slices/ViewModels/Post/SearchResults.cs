namespace CsSsg.Src.Slices.ViewModels.Post;

public record struct SearchResultEntry(
    string Title,
    string Name,
    string AuthorHandle,
    IReadOnlyCollection<string> Tags,
    DateTimeOffset LastModified,
    int RevisionCount);

public record struct SearchResults(
    PostLayout Header,
    string Query,
    IReadOnlyCollection<SearchResultEntry> Entries,
    string? NextPageUrl);
