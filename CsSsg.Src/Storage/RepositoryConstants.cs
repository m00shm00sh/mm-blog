using System.Diagnostics.CodeAnalysis;

namespace CsSsg.Src.Storage;

/// <summary>
/// Constants shared by the storage repository classes.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class RepositoryConstants
{
    internal const int REFERENCED_LOCATION_CHUNK_SIZE = 1000;

    /// <summary>
    /// Maximum S3 instance label length.
    /// </summary>
    internal const int S3_LABEL_MAXLEN = 64;
}
