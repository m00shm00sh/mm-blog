namespace CsSsg.Src.Storage;

/// <summary>
/// Supporting helpers shared by storage repository extensions.
/// </summary>
internal static class RepositorySupport
{
    /// <summary>
    /// Lifecycle columns are <c>timestamp without time zone</c>, so the DateTime kind must be stripped
    /// before Npgsql will write them.
    /// </summary>
    internal static DateTime AsUnspecified(DateTime value)
        => value.Kind == DateTimeKind.Unspecified ? value : DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
}
