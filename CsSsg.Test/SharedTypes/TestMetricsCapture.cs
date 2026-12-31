using System.Diagnostics.Metrics;

using CsSsg.Src.Observability;

namespace CsSsg.Test.SharedTypes;

/// <summary>
/// Captures counter measurements from one AppMetrics meter for assertions.
/// </summary>
internal sealed class LongMetricCapture : IDisposable
{
    private readonly MeterListener _listener;
    private readonly List<(string Instrument, double Value)> _measurements = [];

    internal LongMetricCapture(AppMetrics metrics)
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, metrics.Meter))
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            lock (_measurements)
                _measurements.Add((instrument.Name, value));
        });
        _listener.Start();
    }

    internal IReadOnlyList<(string Instrument, double Value)> Measurements
    {
        get
        {
            lock (_measurements)
                return [.. _measurements];
        }
    }

    public void Dispose() => _listener.Dispose();
}
