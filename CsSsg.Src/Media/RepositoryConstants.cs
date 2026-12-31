using System.Diagnostics.CodeAnalysis;

namespace CsSsg.Src.Media;

/// <summary>
/// Constants shared by the media repository classes.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class RepositoryConstants
{
    internal const int MEDIA_SLUG_MAXLEN = 245;
    internal const int MEDIA_CTYPE_MAXLEN = 255;
    internal const int MEDIA_LOCATION_MAXLEN = 255;
}
