namespace CsSsg.Src.Search;

/// <summary>
/// A ranked post search hit. Snippets and presentation fields are added by the API layer.
/// </summary>
public sealed record PostSearchResult(
    string Slug,
    string Title,
    string AuthorHandle,
    DateTimeOffset LastModified,
    int RevisionCount,
    IReadOnlyCollection<string> Tags,
    double Score
);

/// <summary>
/// Response returned by the post search service.
/// </summary>
public sealed record PostSearchResponse(
    string Query,
    IReadOnlyList<PostSearchResult> Results,
    bool VectorUsed,
    string? NextCursor = null
);
