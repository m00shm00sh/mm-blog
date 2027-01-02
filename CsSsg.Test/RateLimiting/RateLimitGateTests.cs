using CsSsg.Src.RateLimiting;

namespace CsSsg.Test.RateLimiting;

public class RateLimitGateTests
{
    [Fact]
    public void InteractiveRequest_GrantsOneUntilExhausted()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        var request = new RateLimitRequest("view-posts", "user:1", 1, 2, 10, TimeSpan.FromSeconds(60));

        using var first = gate.TryGrant(request);
        using var second = gate.TryGrant(request);
        using var third = gate.TryGrant(request);

        Assert.True(first.FullyGranted);
        Assert.True(second.FullyGranted);
        Assert.False(third.FullyGranted);
        Assert.Equal(0, third.Granted);
        Assert.NotNull(third.RetryAfter);
        Assert.True(third.RetryAfter > TimeSpan.Zero);
    }

    [Fact]
    public void BulkRequest_ReturnsPartialGrantAndRetryAfter()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        var request = new RateLimitRequest("media-uploads", "apikey:1", 10, 4, 100, TimeSpan.FromSeconds(60));

        using var lease = gate.TryGrant(request);

        Assert.Equal(4, lease.Granted);
        Assert.Equal(6, lease.NotGranted);
        Assert.NotNull(lease.RetryAfter);
        Assert.True(lease.RetryAfter > TimeSpan.Zero);

        using var next = gate.TryGrant(request);
        Assert.Equal(0, next.Granted);
        Assert.NotNull(next.RetryAfter);
    }

    [Fact]
    public void GlobalLimit_BoundsMultipleSubjects()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);

        using var a = gate.TryGrant(new RateLimitRequest("view-posts", "user:a", 3, 10, 5,
            TimeSpan.FromSeconds(60)));
        using var b = gate.TryGrant(new RateLimitRequest("view-posts", "user:b", 3, 10, 5,
            TimeSpan.FromSeconds(60)));

        Assert.Equal(3, a.Granted);
        Assert.Equal(2, b.Granted);
        Assert.Equal(1, b.NotGranted);
    }

    [Fact]
    public void Abort_ReleasesOnlyUnconsumedWithinSameWindow()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        var request = new RateLimitRequest("media-uploads", "apikey:1", 4, 5, 100, TimeSpan.FromSeconds(60));

        var lease = gate.TryGrant(request);
        Assert.Equal(4, lease.Granted);
        Assert.True(lease.TryConsume());
        Assert.True(lease.TryConsume());
        lease.Dispose();
        lease.Dispose();

        using var afterAbort = gate.TryGrant(request);
        Assert.Equal(3, afterAbort.Granted);

        using var exhausted = gate.TryGrant(new RateLimitRequest("media-uploads", "apikey:1", 1, 5, 100,
            TimeSpan.FromSeconds(60)));
        Assert.Equal(0, exhausted.Granted);
    }

    [Fact]
    public void Abort_DoesNotRefundAcrossWindowRollover()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        var request = new RateLimitRequest("media-uploads", "apikey:1", 5, 5, 100, TimeSpan.FromSeconds(60));

        var staleLease = gate.TryGrant(request);
        Assert.Equal(5, staleLease.Granted);
        Assert.True(staleLease.TryConsume());

        clock.Advance(TimeSpan.FromSeconds(61));
        using var fresh = gate.TryGrant(request);
        Assert.Equal(5, fresh.Granted);
        staleLease.Dispose();

        using var afterStaleRefund = gate.TryGrant(new RateLimitRequest("media-uploads", "apikey:1", 1, 5, 100,
            TimeSpan.FromSeconds(60)));
        Assert.Equal(0, afterStaleRefund.Granted);
    }

    [Fact]
    public void DisabledLimits_AreUnbounded()
    {
        var gate = new InMemoryRateLimitGate();
        using var lease = gate.TryGrant(new RateLimitRequest("bulk-create", "user:1", 250, 0, 0,
            TimeSpan.FromMinutes(1)));

        Assert.Equal(250, lease.Granted);
        Assert.Null(lease.RetryAfter);
    }

    [Fact]
    public void SweepExpired_RemovesStaleCounters()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        using (gate.TryGrant(new RateLimitRequest("view-posts", "user:1", 1, 1, 1, TimeSpan.FromSeconds(10))))
        {
        }

        clock.Advance(TimeSpan.FromSeconds(11));
        var removed = gate.SweepExpired();

        Assert.Equal(2, removed);
    }

    [Theory]
    [MemberData(nameof(InvalidRateLimitRequests))]
    public void RequestValidation_RejectsInvalidLimits(
        string scope, string subject, int requested, int windowSeconds, int globalWindowSeconds,
        Type expectedException)
    {
        var request = new RateLimitRequest(scope, subject, requested, 10, 10,
            TimeSpan.FromSeconds(windowSeconds),
            globalWindowSeconds == 0 ? null : TimeSpan.FromSeconds(globalWindowSeconds));

        Assert.Throws(expectedException, () => request.Validate());
    }

    [Fact]
    public void RequestValidation_DefaultsGlobalWindowToRequestWindow()
    {
        var request = new RateLimitRequest("scope", "subject", 1, 10, 10, TimeSpan.FromSeconds(60));

        request.Validate();
        Assert.Equal(TimeSpan.FromSeconds(60), request.EffectiveGlobalWindow);
    }

    [Fact]
    public void GlobalRefund_DoesNotRefundAcrossWindowRollover()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        var staleLease = gate.TryGrant(new RateLimitRequest("scope", "user:a", 2, 10, 10,
            TimeSpan.FromSeconds(60)));
        Assert.Equal(2, staleLease.Granted);

        clock.Advance(TimeSpan.FromSeconds(60));
        using var fresh = gate.TryGrant(new RateLimitRequest("scope", "user:b", 3, 10, 10,
            TimeSpan.FromSeconds(60)));
        Assert.Equal(3, fresh.Granted);
        staleLease.Dispose();

        using var afterStaleRefund = gate.TryGrant(new RateLimitRequest("scope", "user:c", 10, 10, 10,
            TimeSpan.FromSeconds(60)));
        Assert.Equal(7, afterStaleRefund.Granted);
    }

    [Fact]
    public void RetryAfter_ReturnsLongerOfSubjectAndGlobalWindows()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        var request = new RateLimitRequest("scope", "user:1", 1, 1, 1,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));

        using var first = gate.TryGrant(request);
        Assert.Equal(1, first.Granted);
        using var second = gate.TryGrant(request);

        Assert.Equal(0, second.Granted);
        Assert.Equal(TimeSpan.FromSeconds(10), second.RetryAfter);
    }

    [Fact]
    public void RetryAfter_IgnoresDisabledGlobalLimitWindow()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        var request = new RateLimitRequest("scope", "user:1", 2, 1, 0,
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120));

        using var first = gate.TryGrant(request);
        Assert.Equal(1, first.Granted);
        using var second = gate.TryGrant(request);

        Assert.Equal(0, second.Granted);
        Assert.Equal(TimeSpan.FromSeconds(60), second.RetryAfter);
    }

    [Fact]
    public void WindowRollover_AtExactBoundaryResetsCounter()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        var request = new RateLimitRequest("scope", "user:1", 1, 1, 10, TimeSpan.FromSeconds(60));

        using var first = gate.TryGrant(request);
        Assert.Equal(1, first.Granted);
        clock.Advance(TimeSpan.FromSeconds(60));
        using var afterRollover = gate.TryGrant(request);

        Assert.Equal(1, afterRollover.Granted);
    }

    [Fact]
    public void AutoSweep_RemovesExpiredCountersAfterSweepInterval()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new InMemoryRateLimitGate(clock);
        using (gate.TryGrant(new RateLimitRequest("old", "user:1", 1, 1, 1, TimeSpan.FromSeconds(10))))
        {
        }

        clock.Advance(TimeSpan.FromSeconds(11));
        var requests = Enumerable.Range(0, 1024)
            .Select(i => new RateLimitRequest("new", $"user:{i}", 1, 1, 0, TimeSpan.FromSeconds(60)))
            .ToArray();
        foreach (var request in requests)
            gate.TryGrant(request).Dispose();

        Assert.Equal(0, gate.SweepExpired());
    }

    public static IEnumerable<object[]> InvalidRateLimitRequests()
    {
        yield return ["", "subject", 1, 60, 0, typeof(ArgumentException)];
        yield return ["scope", "", 1, 60, 0, typeof(ArgumentException)];
        yield return ["scope", "subject", 0, 60, 0, typeof(ArgumentOutOfRangeException)];
        yield return ["scope", "subject", 1, 0, 0, typeof(ArgumentOutOfRangeException)];
        yield return ["scope", "subject", 1, 60, -1, typeof(ArgumentOutOfRangeException)];
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
