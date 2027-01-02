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
            if (link.Reference is not null)
                continue;
            _collectReplacement(link.Url, link.UrlSpan.Start, link.UrlSpan.Length, assetResolutions, replacements,
                failedAssets);
        }

        foreach (var definition in document.Descendants<LinkReferenceDefinition>())
        {
            _collectReplacement(definition.Url, definition.UrlSpan.Start, definition.UrlSpan.Length,
                assetResolutions, replacements, failedAssets);
        }

        var rewritten = markdown;
        foreach (var (start, length, replacement) in replacements.OrderByDescending(r => r.Start))
            rewritten = string.Concat(rewritten.AsSpan(0, start), replacement,
                rewritten.AsSpan(start + length));
        return new MarkdownRewriteResult(rewritten, [.. failedAssets]);
    }

    private static void _collectReplacement(string url, int urlStart, int urlLength,
        IReadOnlyDictionary<string, AssetResolution> assetResolutions,
        List<(int Start, int Length, string Replacement)> replacements, HashSet<string> failedAssets)
    {
        if (string.IsNullOrWhiteSpace(url) || urlStart < 0 || urlLength <= 0)
            return;
        var suffixIndex = url.IndexOfAny(['?', '#']);
        var pathPart = suffixIndex >= 0 ? url[..suffixIndex] : url;
        var suffix = suffixIndex >= 0 ? url[suffixIndex..] : string.Empty;
        var decodedPath = Uri.UnescapeDataString(pathPart);
        var filename = Path.GetFileName(decodedPath);
        if (filename.Length == 0 || !assetResolutions.TryGetValue(filename, out var resolution))
            return;

        if (resolution.IsFailed)
        {
            failedAssets.Add(filename);
            return;
        }

        replacements.Add((urlStart, urlLength, $"/media/{resolution.ResolvedSlug}{suffix}"));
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
