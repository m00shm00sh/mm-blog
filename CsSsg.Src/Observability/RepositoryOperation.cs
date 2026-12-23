using System.Diagnostics;

using LanguageExt;

using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Observability;

/// <summary>
/// Emits a low-risk span for a repository operation. Only stable operation names, DB operation names, and result
/// classifications are recorded; SQL text, parameters, IDs, and exception payloads must never be attached.
/// </summary>
internal sealed class RepositoryOperation : IDisposable
{
    private readonly RepositoryOperationState _state;
    private readonly RepositoryOperationState? _parent;
    private bool _disposed;

    private RepositoryOperation(RepositoryOperationState state, RepositoryOperationState? parent)
    {
        _state = state;
        _parent = parent;
    }

    internal static RepositoryOperation Start(string operation, string dbOperation)
    {
        if (!AppTelemetry.ActivitySource.HasListeners())
            return new RepositoryOperation(new RepositoryOperationState(null), null);

        var activity = AppTelemetry.ActivitySource.StartActivity(operation, ActivityKind.Internal);
        activity?.SetTag("db.system.name", "postgresql");
        activity?.SetTag("db.operation.name", dbOperation);
        activity?.SetTag("csssg.repository.operation", operation);

        var state = new RepositoryOperationState(activity);
        var parent = RepositoryOperationState.Current.Value;
        RepositoryOperationState.Current.Value = state;
        return new RepositoryOperation(state, parent);
    }

    public void SetResult<T>(Either<Failure, T> result)
        => _state.Result = result.Match(_ => "success", FailureResult);

    public void SetResult(Option<Failure> result)
        => _state.Result = result.Match(FailureResult, () => "success");

    public void SetResult(string result)
        => _state.Result = result;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        RepositoryOperationState.Current.Value = _parent;

        if (_state.CommandCount > 0)
        {
            _state.Activity?.SetTag("ef.command.count", _state.CommandCount);
            _state.Activity?.SetTag("ef.exec.duration_ms", _state.ExecDurationMs);
        }

        if (_state.CompileDurationMs is { } compileDuration)
            _state.Activity?.SetTag("ef.compile.duration_ms", compileDuration);

        var result = _state.Result ?? "error";
        _state.Activity?.SetTag("csssg.result", result);
        if (result == "error")
            _state.Activity?.SetStatus(ActivityStatusCode.Error);
        _state.Activity?.Dispose();
    }

    private static string FailureResult(Failure failure) => failure switch
    {
        Failure.NotFound => "not_found",
        Failure.NotPermitted => "forbidden",
        Failure.Conflict => "conflict",
        Failure.TooLong => "too_long",
        Failure.NoHandler => "no_handler",
        Failure.BadRequest => "bad_request",
        _ => "failure"
    };
}

internal sealed class RepositoryOperationState(Activity? activity)
{
    internal static readonly AsyncLocal<RepositoryOperationState?> Current = new();

    internal Activity? Activity { get; } = activity;

    internal string? Result { get; set; }

    internal long? CompileStartedTimestamp { get; set; }

    internal double? CompileDurationMs { get; set; }

    internal double ExecDurationMs { get; set; }

    internal int CommandCount { get; set; }
}
