using System.Threading;

namespace CsSsg.Src.RateLimiting;

internal readonly record struct RateLimitRequest(
    string Scope,
    string SubjectKey,
    int Requested,
    int SubjectLimit,
    int GlobalLimit,
    TimeSpan Window,
    TimeSpan? GlobalWindow = null)
{
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Scope))
            throw new ArgumentException("Rate-limit scope is required.", nameof(Scope));
        if (string.IsNullOrWhiteSpace(SubjectKey))
            throw new ArgumentException("Rate-limit subject is required.", nameof(SubjectKey));
        if (Requested < 1)
            throw new ArgumentOutOfRangeException(nameof(Requested), Requested, "Requested permits must be positive.");
        if (Window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Window), Window, "Rate-limit window must be positive.");
        if (GlobalWindow is { } globalWindow && globalWindow <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(GlobalWindow), globalWindow,
                "Global rate-limit window must be positive.");
    }

    internal TimeSpan EffectiveGlobalWindow => GlobalWindow ?? Window;
}

internal readonly record struct RateLimitGrant(int Requested, int Granted, TimeSpan? RetryAfter)
{
    public bool FullyGranted => Granted == Requested;

    public int NotGranted => Requested - Granted;
}

internal interface IRateLimitGate
{
    RateLimitLease TryGrant(RateLimitRequest request);
}

/// <summary>
/// Process-local fixed-window rate limiter. A request atomically reserves up to <see cref="RateLimitGrant.Granted"/>
/// permits from both the subject counter and the scope-wide global counter. Bulk callers can hold the returned
/// claim for the request lifetime and release never-started items through <see cref="Dispose"/>.
/// </summary>
internal sealed class InMemoryRateLimitGate(TimeProvider? timeProvider = null) : IRateLimitGate
{
    private const int SweepInterval = 1024;

    private readonly object _lock = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<(string Scope, string SubjectKey), Counter> _subjects = new();
    private readonly Dictionary<string, Counter> _globals = new(StringComparer.Ordinal);
    private long _nextGeneration;
    private int _operationsSinceSweep;

    public RateLimitLease TryGrant(RateLimitRequest request)
    {
        request.Validate();
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var subject = _counterForSubject(request, now, request.Window);
            var global = _counterForGlobal(request, now, request.EffectiveGlobalWindow);

            var subjectRemaining = _remaining(subject.Used, request.SubjectLimit);
            var globalRemaining = _remaining(global.Used, request.GlobalLimit);
            var granted = Math.Min(request.Requested, Math.Min(subjectRemaining, globalRemaining));

            subject.Used += granted;
            global.Used += granted;

            TimeSpan? retryAfter = granted == request.Requested
                ? null
                : _retryAfter(now, subject, request.SubjectLimit, global, request.GlobalLimit);

            if (++_operationsSinceSweep >= SweepInterval)
            {
                _operationsSinceSweep = 0;
                _sweepLocked(now);
            }

            var subjectKey = (request.Scope, request.SubjectKey);
            return new RateLimitLease(
                this,
                request,
                new RateLimitGrant(request.Requested, granted, retryAfter),
                subjectKey,
                subject.Generation,
                subject.WindowStart,
                global.Generation,
                global.WindowStart);
        }
    }

    /// <summary>
    /// Removes counters whose fixed window has elapsed. Safe to call periodically; also runs automatically every
    /// <see cref="SweepInterval"/> grants.
    /// </summary>
    internal int SweepExpired()
    {
        lock (_lock)
            return _sweepLocked(_time.GetUtcNow());
    }

    internal void ReleaseUnused(
        (string Scope, string SubjectKey) subjectKey,
        long subjectGeneration,
        DateTimeOffset subjectWindowStart,
        string scope,
        long globalGeneration,
        DateTimeOffset globalWindowStart,
        int unused)
    {
        if (unused <= 0)
            return;

        lock (_lock)
        {
            if (_subjects.TryGetValue(subjectKey, out var subject)
                && subject.Generation == subjectGeneration
                && subject.WindowStart == subjectWindowStart)
            {
                subject.Used = Math.Max(0, subject.Used - unused);
            }

            if (_globals.TryGetValue(scope, out var global)
                && global.Generation == globalGeneration
                && global.WindowStart == globalWindowStart)
            {
                global.Used = Math.Max(0, global.Used - unused);
            }
        }
    }

    private Counter _counterForSubject(RateLimitRequest request, DateTimeOffset now, TimeSpan window)
    {
        var key = (request.Scope, request.SubjectKey);
        if (!_subjects.TryGetValue(key, out var counter))
        {
            counter = new Counter(now, window, ++_nextGeneration);
            _subjects.Add(key, counter);
        }
        else
        {
            _advance(counter, now, window);
        }

        return counter;
    }

    private Counter _counterForGlobal(RateLimitRequest request, DateTimeOffset now, TimeSpan window)
    {
        if (!_globals.TryGetValue(request.Scope, out var counter))
        {
            counter = new Counter(now, window, ++_nextGeneration);
            _globals.Add(request.Scope, counter);
        }
        else
        {
            _advance(counter, now, window);
        }

        return counter;
    }

    private static void _advance(Counter counter, DateTimeOffset now, TimeSpan window)
    {
        // Existing counters keep their original window until it elapses; new configuration applies on reset.
        if (now - counter.WindowStart < counter.Window)
            return;

        counter.WindowStart = now;
        counter.Window = window;
        counter.Used = 0;
        counter.Generation = counter.Generation + 1;
    }

    private static int _remaining(int used, int limit)
        => limit <= 0 ? int.MaxValue : Math.Max(0, limit - used);

    private static TimeSpan _retryAfter(DateTimeOffset now, Counter subject, int subjectLimit, Counter global,
        int globalLimit)
    {
        TimeSpan? subjectWait = subjectLimit > 0 && subject.Used >= subjectLimit
            ? subject.WindowStart + subject.Window - now
            : null;
        TimeSpan? globalWait = globalLimit > 0 && global.Used >= globalLimit
            ? global.WindowStart + global.Window - now
            : null;

        var wait = subjectWait is null
            ? globalWait ?? TimeSpan.Zero
            : globalWait is null
                ? subjectWait.Value
                : subjectWait.Value >= globalWait.Value
                    ? subjectWait.Value
                    : globalWait.Value;
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    private int _sweepLocked(DateTimeOffset now)
    {
        var removed = 0;
        foreach (var key in _subjects
                     .Where(pair => now - pair.Value.WindowStart >= pair.Value.Window)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _subjects.Remove(key);
            removed++;
        }

        foreach (var key in _globals
                     .Where(pair => now - pair.Value.WindowStart >= pair.Value.Window)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _globals.Remove(key);
            removed++;
        }

        return removed;
    }

    private sealed class Counter(DateTimeOffset windowStart, TimeSpan window, long generation)
    {
        internal DateTimeOffset WindowStart { get; set; } = windowStart;
        internal TimeSpan Window { get; set; } = window;
        internal int Used { get; set; }
        internal long Generation { get; set; } = generation;
    }
}

internal sealed class RateLimitLease : IDisposable
{
    private readonly InMemoryRateLimitGate? _gate;
    private readonly string _scope;
    private readonly (string Scope, string SubjectKey) _subjectKey;
    private readonly long _subjectGeneration;
    private readonly DateTimeOffset _subjectWindowStart;
    private readonly long _globalGeneration;
    private readonly DateTimeOffset _globalWindowStart;
    private int _consumed;
    private int _disposed;

    internal RateLimitLease(
        InMemoryRateLimitGate? gate,
        RateLimitRequest request,
        RateLimitGrant grant,
        (string Scope, string SubjectKey) subjectKey,
        long subjectGeneration,
        DateTimeOffset subjectWindowStart,
        long globalGeneration,
        DateTimeOffset globalWindowStart)
    {
        _gate = gate;
        _scope = request.Scope;
        _subjectKey = subjectKey;
        _subjectGeneration = subjectGeneration;
        _subjectWindowStart = subjectWindowStart;
        _globalGeneration = globalGeneration;
        _globalWindowStart = globalWindowStart;
        Grant = grant;
    }

    public RateLimitGrant Grant { get; }

    internal static RateLimitLease Unbounded(int requested)
        => new(null, new RateLimitRequest("disabled", "disabled", Math.Max(1, requested), 0, 0,
                TimeSpan.FromSeconds(1)),
            new RateLimitGrant(requested, requested, null), ("disabled", "disabled"), 0, default, 0, default);

    public int Requested => Grant.Requested;

    public int Granted => Grant.Granted;

    public TimeSpan? RetryAfter => Grant.RetryAfter;

    public bool FullyGranted => Grant.FullyGranted;

    public int NotGranted => Grant.NotGranted;

    public int Consumed => Volatile.Read(ref _consumed);

    /// <summary>
    /// Marks one granted item as started. Returns false when all granted items are already consumed.
    /// </summary>
    public bool TryConsume()
    {
        while (true)
        {
            var current = Volatile.Read(ref _consumed);
            if (current >= Grant.Granted)
                return false;
            if (Interlocked.CompareExchange(ref _consumed, current + 1, current) == current)
                return true;
        }
    }

    /// <summary>
    /// Releases never-started permits on request completion or abort. Started permits stay charged.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var unused = Grant.Granted - Volatile.Read(ref _consumed);
        if (unused > 0 && _gate is not null)
        {
            _gate.ReleaseUnused(_subjectKey, _subjectGeneration, _subjectWindowStart, _scope, _globalGeneration,
                _globalWindowStart, unused);
        }
    }
}
