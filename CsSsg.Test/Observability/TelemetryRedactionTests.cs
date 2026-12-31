using System.Diagnostics;
using System.Diagnostics.Metrics;

using CsSsg.Src.Observability;

using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.Observability;

public class TelemetryRedactionTests
{
    [Fact]
    public void CustomSpanAttributesAreAllowlisted()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AppTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (activities)
                    activities.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);

        var metrics = TestMetrics.Create();
        using (var operation = ContentOperation.Start(metrics, "post", "create"))
        {
            operation.SetResult("success");
        }
        using (var operation = AuthOperation.Start(metrics, "login"))
        {
            operation.SetResult("success");
        }
        using (var operation = RepositoryOperation.Start("repo.test.redaction", "select"))
        {
            operation.SetResult("success");
        }

        Activity[] activitySnapshot;
        lock (activities)
            activitySnapshot = activities.ToArray();
        Assert.NotEmpty(activitySnapshot);
        foreach (var activity in activitySnapshot)
        {
            foreach (var tag in activity.TagObjects)
            {
                Assert.True(TelemetryAllowlist.IsAllowedSpanAttribute(tag.Key),
                    $"{activity.DisplayName} emitted disallowed attribute {tag.Key}");
                Assert.False(TelemetryAllowlist.ForbiddenSpanAttributes.Contains(tag.Key));
            }
        }
    }

    [Fact]
    public void DbSpanDoesNotRecordExceptionDetails()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AppTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (activities)
                    activities.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);

        try
        {
            using var operation = RepositoryOperation.Start("repo.test.exception", "select");
            throw new InvalidOperationException("boom: SELECT secret FROM users");
        }
        catch (InvalidOperationException)
        {
            // expected
        }

        Activity[] activitySnapshot;
        lock (activities)
            activitySnapshot = activities.ToArray();
        var activity = Assert.Single(activitySnapshot, a => a.DisplayName == "repo.test.exception");
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
        Assert.Equal("error", activity.GetTagItem("csssg.result"));
        Assert.Empty(activity.Events);
        Assert.DoesNotContain(activity.TagObjects, tag => tag.Key.Contains("exception", StringComparison.Ordinal));
    }

    [Fact]
    public void MetricTagsAreAllowlistedAndCardinalityIsBounded()
    {
        var metrics = TestMetrics.Create();
        var measurements = new List<Measurement>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (ReferenceEquals(instrument.Meter, metrics.Meter))
                    meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            Record(measurements, instrument.Name, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            Record(measurements, instrument.Name, tags));
        listener.Start();

        using (var operation = ContentOperation.Start(metrics, "post", "create"))
        {
            operation.SetResult("success");
        }
        using (var operation = AuthOperation.Start(metrics, "login"))
        {
            operation.SetResult("success");
        }
        using (var operation = AuthOperation.Start(metrics, "api_key"))
        {
            operation.SetResult("success");
        }
        using (var operation = ContentUploadOperation.Start(metrics, UploadMetricKind.Media, "create", 100))
        {
            operation.SetResult("success");
        }

        Measurement[] measurementSnapshot;
        lock (measurements)
            measurementSnapshot = measurements.ToArray();
        var series = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var measurement in measurementSnapshot)
        {
            foreach (var tag in measurement.Tags)
            {
                Assert.True(TelemetryAllowlist.IsAllowedMetricTag(tag.Key),
                    $"{measurement.Instrument} emitted disallowed tag {tag.Key}");
                if (TelemetryAllowlist.MetricTagValues.TryGetValue(tag.Key, out var allowedValues))
                    Assert.Contains(tag.Value, allowedValues);
            }

            var key = string.Join(";", measurement.Tags.OrderBy(tag => tag.Key)
                .Select(tag => $"{tag.Key}={tag.Value}"));
            if (!series.TryGetValue(measurement.Instrument, out var values))
                series[measurement.Instrument] = values = [];
            values.Add(key);
        }

        foreach (var (instrument, values) in series)
        {
            var budget = TelemetryAllowlist.MetricCardinalityBudgets[instrument];
            Assert.True(values.Count <= budget,
                $"{instrument} emitted {values.Count} series, budget is {budget}");
        }
    }

    private static void Record(List<Measurement> measurements, string instrument,
        ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in tags)
            values[tag.Key] = tag.Value?.ToString() ?? string.Empty;
        lock (measurements)
            measurements.Add(new Measurement(instrument, values));
    }

    private sealed record Measurement(string Instrument, IReadOnlyDictionary<string, string> Tags);
}
