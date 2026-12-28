using System.Diagnostics;
using System.Diagnostics.Metrics;
using LanguageExt;

using CsSsg.Src.Observability;
using CsSsg.Src.SharedTypes;

using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.Observability;

public class DomainOperationTests
{
    [Fact]
    public void ContentOperationRecordsSpanAndMetric()
    {
        var appMetrics = TestMetrics.Create();
        using var metrics = new MetricCapture(appMetrics.Meter);
        using var activities = new ActivityCapture();

        using (var operation = ContentOperation.Start(appMetrics, "test-post", "test-create"))
        {
            operation.SetResult(Either<Failure, int>.Right(1));
        }

        Assert.Contains(metrics.Measurements, m =>
            m.Instrument == "csssg.content.operations"
            && m.Tags["content.type"] == "test-post"
            && m.Tags["operation"] == "test-create"
            && m.Tags["result"] == "success");
        Assert.Contains(metrics.Measurements, m =>
            m.Instrument == "csssg.content.operation.duration"
            && m.Tags["content.type"] == "test-post");
        Assert.Contains(activities.Activities, a =>
            a.DisplayName == "content.test-post.test-create"
            && Equals(a.GetTagItem("csssg.result"), "success"));
    }

    [Theory]
    [InlineData("NotFound", "not_found")]
    [InlineData("NotPermitted", "forbidden")]
    [InlineData("Conflict", "conflict")]
    [InlineData("TooLong", "bad_request")]
    [InlineData("NoHandler", "error")]
    public void ContentOperationMapsFailureResults(string failureName, string expected)
    {
        var appMetrics = TestMetrics.Create();
        using var metrics = new MetricCapture(appMetrics.Meter);
        var failure = Enum.Parse<Failure>(failureName);

        using (var operation = ContentOperation.Start(appMetrics, "test-post", "test-result"))
        {
            operation.SetResult(Option<Failure>.Some(failure));
        }

        Assert.Contains(metrics.Measurements, m =>
            m.Instrument == "csssg.content.operations"
            && m.Tags["content.type"] == "test-post"
            && m.Tags["operation"] == "test-result"
            && m.Tags["result"] == expected);
    }

    [Fact]
    public void AuthOperationRecordsSpanAndMetric()
    {
        var appMetrics = TestMetrics.Create();
        using var metrics = new MetricCapture(appMetrics.Meter);
        using var activities = new ActivityCapture();

        using (var operation = AuthOperation.Start(appMetrics, "test-login"))
        {
            operation.SetResult("locked_out");
        }

        Assert.Contains(metrics.Measurements, m =>
            m.Instrument == "csssg.auth.attempts"
            && m.Tags["auth.action"] == "test-login"
            && m.Tags["result"] == "locked_out");
        Assert.Contains(activities.Activities, a =>
            a.DisplayName == "auth.test-login"
            && Equals(a.GetTagItem("csssg.result"), "locked_out"));
    }

    [Fact]
    public void MediaUploadOperationRecordsBytesWithoutIdentifiers()
    {
        var appMetrics = TestMetrics.Create();
        using var metrics = new MetricCapture(appMetrics.Meter);

        using (var operation = ContentUploadOperation.Start(appMetrics, UploadMetricKind.Media, "test-upload", 123))
        {
            operation.SetResult(Either<Failure, string>.Right("slug"));
        }

        var upload = Assert.Single(metrics.Measurements,
            m => m.Instrument == "csssg.media.uploads"
                 && m.Tags.GetValueOrDefault("operation") == "test-upload");
        Assert.Equal(1d, upload.Value);
        Assert.Equal("test-upload", upload.Tags["operation"]);
        Assert.Equal("success", upload.Tags["result"]);
        Assert.DoesNotContain(upload.Tags.Keys,
            key => key.Contains("filename", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(upload.Tags.Keys,
            key => key.Contains("uri", StringComparison.OrdinalIgnoreCase));

        var bytes = Assert.Single(metrics.Measurements,
            m => m.Instrument == "csssg.media.upload.bytes"
                 && m.Tags.GetValueOrDefault("operation") == "test-upload");
        Assert.Equal(123d, bytes.Value);
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener;
        private readonly Meter _meter;
        private readonly List<Measurement> _measurements = [];

        internal MetricCapture(Meter meter)
        {
            _meter = meter;
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (ReferenceEquals(instrument.Meter, _meter))
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                Record(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
                Record(instrument, value, tags));
            _listener.Start();
        }

        internal Measurement[] Measurements
        {
            get
            {
                lock (_measurements)
                    return _measurements.ToArray();
            }
        }

        private void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var converted = Convert.ToDouble(value);
            var tagMap = new Dictionary<string, string>();
            foreach (var tag in tags)
                tagMap[tag.Key] = tag.Value?.ToString() ?? string.Empty;
            lock (_measurements)
                _measurements.Add(new Measurement(instrument.Name, converted, tagMap));
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed record Measurement(
        string Instrument, double Value, IReadOnlyDictionary<string, string> Tags);

    private sealed class ActivityCapture : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<Activity> _activities = [];

        internal ActivityCapture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == AppTelemetry.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    lock (_activities)
                        _activities.Add(activity);
                }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        internal Activity[] Activities
        {
            get
            {
                lock (_activities)
                    return _activities.ToArray();
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
