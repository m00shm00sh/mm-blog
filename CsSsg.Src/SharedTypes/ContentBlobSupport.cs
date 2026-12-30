using System.Diagnostics.CodeAnalysis;
using CsSsg.Src.Post;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Content blob metadata shared by media and static asset storage.
/// </summary>
public readonly record struct ContentBlob(
    string ContentType,
    string ContentLocation,
    long Size,
    DateTimeOffset? LastModified = null);

/// <summary>
/// A content revision entry shared by media and static assets.
/// </summary>
public readonly record struct ContentRevision(
    int Number,
    string ContentType,
    long Size,
    string AuthorHandle,
    DateTimeOffset Created) : IRevisionWithAuthor;

/// <summary>
/// Shared validation and conversion support for content blobs.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class ContentBlobSupport
{
    internal const int SLUG_MAXLEN = 245;
    private const int CTYPE_MAXLEN = 255;
    private const int LOCATION_MAXLEN = 255;

    extension(long length)
    {
        internal int AssertContentLength()
        {
            if (length is < 0 or > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(length));
            return (int)length;
        }
    }

    internal static Failure? Validate(long size, string contentType, string location)
    {
        switch (size)
        {
            case < 0:
                return Failure.Conflict;
            case > int.MaxValue:
                return Failure.TooLong;
        }
        if (string.IsNullOrWhiteSpace(contentType))
            return Failure.Conflict;
        if (contentType.Length > CTYPE_MAXLEN)
            return Failure.TooLong;
        if (string.IsNullOrWhiteSpace(location))
            return Failure.Conflict;
        if (location.Length > LOCATION_MAXLEN)
            return Failure.TooLong;
        return null;
    }
}
