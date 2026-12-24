using System.Diagnostics.CodeAnalysis;

namespace CsSsg.Src.Media;

/// <summary>
/// Constants shared by the media repository classes.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class RepositoryConstants
{
    internal const int REFERENCED_LOCATION_CHUNK_SIZE = 1000;
    internal const int MEDIA_SLUG_MAXLEN = 245;
    internal const int MEDIA_CTYPE_MAXLEN = 255;
    internal const int MEDIA_LOCATION_MAXLEN = 255;

    /// <summary>
    /// Maximum S3 instance label length. Expected labels are short (~32 chars); this leaves headroom for
    /// deployment prefixes and suffixes while keeping the primary key compact.
    /// </summary>
    internal const int S3_LABEL_MAXLEN = 64;
}
