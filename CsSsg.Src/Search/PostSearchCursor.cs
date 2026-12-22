using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CsSsg.Src.Search;

/// <summary>
/// Keyset position in the fused ranking order: score descending, then post id ascending.
/// </summary>
internal readonly record struct PostSearchCursor(double Score, Guid PostId);

internal sealed record PostSearchPage(IReadOnlyList<PostSearchResult> Results, PostSearchCursor? NextCursor);

internal static class PostSearchCursorCodec
{
    private const string Version = "v1";

    internal static string Encode(PostSearchCursor cursor, string fingerprint)
    {
        var scoreBits = unchecked((ulong)BitConverter.DoubleToInt64Bits(cursor.Score));
        var payload = string.Join('|',
            Version,
            scoreBits.ToString("x16", CultureInfo.InvariantCulture),
            cursor.PostId.ToString("N"),
            fingerprint);
        return Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
    }

    internal static bool TryDecode(string encoded, string expectedFingerprint, out PostSearchCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrWhiteSpace(encoded) || !TryBase64UrlDecode(encoded, out var bytes))
            return false;
        var payload = Encoding.UTF8.GetString(bytes);
        var parts = payload.Split('|');
        if (parts.Length != 4 || parts[0] != Version)
            return false;
        if (!ulong.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var scoreBits))
            return false;
        if (!Guid.TryParseExact(parts[2], "N", out var postId))
            return false;
        if (!string.Equals(parts[3], expectedFingerprint, StringComparison.Ordinal))
            return false;
        var score = BitConverter.Int64BitsToDouble(unchecked((long)scoreBits));
        if (!double.IsFinite(score))
            return false;
        cursor = new PostSearchCursor(score, postId);
        return true;
    }

    internal static string BuildFingerprint(string query, SearchOptions options, string? embeddingModel)
    {
        var context = string.Join('\u001f',
            "post-search-v1",
            query,
            options.Embeddings.Enabled ? "1" : "0",
            embeddingModel ?? string.Empty,
            options.RrfK.ToString(CultureInfo.InvariantCulture),
            options.LexicalWeight.ToString("R", CultureInfo.InvariantCulture),
            options.VectorWeight.ToString("R", CultureInfo.InvariantCulture),
            options.MaxVectorDistance.ToString("R", CultureInfo.InvariantCulture),
            options.CandidateMultiplier.ToString(CultureInfo.InvariantCulture),
            options.MinCandidateLimit.ToString(CultureInfo.InvariantCulture),
            options.MaxCandidateLimit.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context)));
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecode(string value, out byte[] bytes)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 0:
                break;
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
            default:
                bytes = [];
                return false;
        }
        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }
}
