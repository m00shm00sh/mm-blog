using System.Diagnostics;

using LanguageExt;

using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Observability;

/// <summary>
/// Records a content operation span and its counter/histogram. Only stable content type, operation, and result
/// values are used; slugs, titles, author IDs, and comment text are never recorded.
/// </summary>
internal sealed class ContentOperation : IDisposable
{
    private readonly AppMetrics _metrics;
    private readonly string _contentType;
    private readonly string _operation;
    private readonly Activity? _activity;
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private string? _result;
    private bool _disposed;

    private ContentOperation(AppMetrics metrics, string contentType, string operation, Activity? activity)
    {
        _metrics = metrics;
        _contentType = contentType;
        _operation = operation;
        _activity = activity;
    }

    internal static ContentOperation Start(AppMetrics metrics, string contentType, string operation)
    {
        var activity = AppTelemetry.ActivitySource.HasListeners()
            ? AppTelemetry.ActivitySource.StartActivity($"content.{contentType}.{operation}", ActivityKind.Internal)
            : null;
        activity?.SetTag("csssg.content.type", contentType);
        activity?.SetTag("csssg.content.operation", operation);
        return new ContentOperation(metrics, contentType, operation, activity);
    }

    internal Either<Failure, T> Track<T>(Either<Failure, T> result)
    {
        SetResult(result);
        return result;
    }

    internal Option<Failure> Track(Option<Failure> result)
    {
        SetResult(result);
        return result;
    }

    internal void SetResult(string result) => _result = result;

    internal void SetResult<T>(Either<Failure, T> result)
        => _result = result.Match(_ => "success", ContentResults.For);

    internal void SetResult(Option<Failure> result)
        => _result = result.Match(ContentResults.For, () => "success");

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var result = _result ?? "error";
        _activity?.SetTag("csssg.result", result);
        if (result == "error")
            _activity?.SetStatus(ActivityStatusCode.Error);

        var tags = new TagList
        {
            { "content.type", _contentType },
            { "operation", _operation },
            { "result", result }
        };
        _metrics.ContentOperations.Add(1, tags);
        _metrics.ContentOperationDuration.Record(
            Stopwatch.GetElapsedTime(_startedAt).TotalSeconds, tags);
        _activity?.Dispose();
    }
}

internal static class ContentResults
{
    internal static string For(Failure failure) => failure switch
    {
        Failure.NotFound => "not_found",
        Failure.NotPermitted => "forbidden",
        Failure.Conflict => "conflict",
        Failure.TooLong => "bad_request",
        Failure.BadRequest => "bad_request",
        _ => "error"
    };
}
