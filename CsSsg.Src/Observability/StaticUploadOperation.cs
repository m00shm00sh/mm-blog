using System.Diagnostics;
using LanguageExt;

using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Observability;

/// <summary>
/// Records static upload counters and byte histograms. No filenames, locations, URIs, or content types are used.
/// </summary>
internal sealed class StaticUploadOperation : IDisposable
{
    private readonly AppMetrics _metrics;
    private readonly string _operation;
    private long? _contentLength;
    private string? _result;
    private bool _disposed;

    private StaticUploadOperation(AppMetrics metrics, string operation, long? contentLength)
    {
        _metrics = metrics;
        _operation = operation;
        _contentLength = contentLength;
    }

    internal static StaticUploadOperation Start(AppMetrics metrics, string operation, long? contentLength)
        => new(metrics, operation, contentLength);

    internal void SetContentLength(long? contentLength)
    {
        if (_contentLength is null)
            _contentLength = contentLength;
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
        _metrics.StaticUploads.Add(1, tags);
        if (_contentLength is >= 0)
            _metrics.StaticUploadBytes.Record(_contentLength.Value, tags);
    }
}
