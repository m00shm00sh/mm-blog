using System.Diagnostics;
using System.Diagnostics.Metrics;
using LanguageExt;

using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Observability;

internal enum UploadMetricKind
{
    Media,
    Static
}

/// <summary>
/// Records upload counters and byte histograms. No filenames, locations, URIs, or content types are used.
/// </summary>
internal sealed class ContentUploadOperation : IDisposable
{
    private readonly Counter<long> _uploads;
    private readonly Histogram<long> _uploadBytes;
    private readonly string _operation;
    private long? _contentLength;
    private string? _result;
    private bool _disposed;

    private ContentUploadOperation(Counter<long> uploads, Histogram<long> uploadBytes, string operation,
        long? contentLength)
    {
        _uploads = uploads;
        _uploadBytes = uploadBytes;
        _operation = operation;
        _contentLength = contentLength;
    }

    internal static ContentUploadOperation Start(AppMetrics metrics, UploadMetricKind kind, string operation,
        long? contentLength)
        => kind switch
        {
            UploadMetricKind.Media => new ContentUploadOperation(metrics.MediaUploads, metrics.MediaUploadBytes,
                operation, contentLength),
            UploadMetricKind.Static => new ContentUploadOperation(metrics.StaticUploads, metrics.StaticUploadBytes,
                operation, contentLength),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

    internal void SetContentLength(long? contentLength)
    {
        _contentLength ??= contentLength;
    }

    internal void SetResult<T>(Either<Failure, T> result)
        => _result = result.Match(_ => "success", ContentResults.For);

    internal void SetResult(Option<Failure> result)
        => _result = result.Match(ContentResults.For, () => "success");

    internal void SetResult(string result) => _result = result;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var result = _result ?? "error";
        var tags = new TagList
        {
            { "operation", _operation },
            { "result", result }
        };
        _uploads.Add(1, tags);
        if (_contentLength is >= 0)
            _uploadBytes.Record(_contentLength.Value, tags);
    }
}
