using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkdigExtensions.Query;

using SrcMarkdownHandler = CsSsg.Src.Blog.MarkdownHandler;

namespace CsSsg.ConsoleLoader;

internal sealed record MarkdownRewriteResult(string Markdown, IReadOnlyList<string> FailedAssets);

internal sealed record AssetResolution(string? ResolvedSlug, bool IsFailed)
{
    public static AssetResolution Success(string slug) => new(slug, false);

    public static AssetResolution Failed() => new(null, true);
}

internal static class MarkdownHandler
{
    public static string? InferTitleOfMarkdownViaH1(string markdown)
        => Markdown.Parse(markdown, SrcMarkdownHandler.Pipeline).Title;

    /// <summary>
    /// Rewrites Markdown link/image targets that reference uploaded media assets to their resolved
    /// <c>/media/{slug}</c> URLs. Links are located through the Markdig AST, while replacements are applied
    /// to the original source spans so the rest of the Markdown is preserved verbatim.
    /// </summary>
    public static MarkdownRewriteResult RewriteMediaLinks(string markdown,
        IReadOnlyDictionary<string, AssetResolution> assetResolutions)
    {
        var document = Markdown.Parse(markdown, SrcMarkdownHandler.Pipeline);
        var replacements = new List<(int Start, int Length, string Replacement)>();
        var failedAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var link in document.Descendants<LinkInline>())
        {
            if (string.IsNullOrWhiteSpace(link.Url))
                continue;
            var url = link.Url;
            var suffixIndex = url.IndexOfAny(['?', '#']);
            var pathPart = suffixIndex >= 0 ? url[..suffixIndex] : url;
            var suffix = suffixIndex >= 0 ? url[suffixIndex..] : string.Empty;
            var decodedPath = Uri.UnescapeDataString(pathPart);
            var filename = Path.GetFileName(decodedPath);
            if (filename.Length == 0 || !assetResolutions.TryGetValue(filename, out var resolution))
                continue;

            if (resolution.IsFailed)
            {
                failedAssets.Add(filename);
                continue;
            }

            var newUrl = $"/media/{resolution.ResolvedSlug}{suffix}";
            var spanText = markdown.Substring(link.Span.Start, link.Span.Length);
            var relativeUrlIndex = spanText.IndexOf(url, StringComparison.Ordinal);
            if (relativeUrlIndex < 0)
                continue;
            replacements.Add((link.Span.Start + relativeUrlIndex, url.Length, newUrl));
        }

        var rewritten = markdown;
        foreach (var (start, length, replacement) in replacements.OrderByDescending(r => r.Start))
            rewritten = string.Concat(rewritten.AsSpan(0, start), replacement,
                rewritten.AsSpan(start + length));
        return new MarkdownRewriteResult(rewritten, failedAssets.ToList());
    }

}

file static class MarkdownExtensions
{
    extension(MarkdownDocument md)
    {
        public string? Title
            => md.AsQueryable()
                .GetHeadings(1)
                .Select(n => n.Value)
                .FirstOrDefault(t => !string.IsNullOrEmpty(t));
    }
}
