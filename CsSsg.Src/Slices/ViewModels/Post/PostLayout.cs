namespace CsSsg.Src.Slices.ViewModels.Post;

public record PostLayout(
    string? NewPostLink, string? MediaHomeLink, string? UserLink, string Title = "",
    string? SearchQuery = null);