namespace CsSsg.Src.Storage;

/// <summary>
/// A row from the transient in-flight blob journal.
/// </summary>
internal readonly record struct InflightBlobRow(DateTime StartedAt, string Location);
