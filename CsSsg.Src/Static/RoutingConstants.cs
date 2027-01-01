using System.Diagnostics.CodeAnalysis;

using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Static;

/// <summary>
/// Route path and pattern constants for static asset routes.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class RoutingConstants
{
    internal const string STATIC_PREFIX = "/static";

    [StringSyntax("Route")] internal const string NAME_SLUG = ContentRoutePatterns.NAME_SLUG;

    internal const string EDIT_SUFFIX = ContentRouteSuffixes.EditSuffix;
    internal const string NEW_SLUG = ContentRouteSuffixes.NewSlug;
    internal const string MANAGE_SUFFIX = ContentRouteSuffixes.ManageSuffix;
    internal const string SUBMIT_RENAME_SUFFIX = ContentRouteSuffixes.SubmitRenameSuffix;
    internal const string SUBMIT_DELETE_SUFFIX = ContentRouteSuffixes.SubmitDeleteSuffix;
    internal const string SUBMIT_PRUNE_SUFFIX = ContentRouteSuffixes.PruneSuffix;
    internal const string STATS_SUFFIX = ContentRouteSuffixes.StatsSuffix;
    internal const string RENAME_SUFFIX = ContentRouteSuffixes.RenameSuffix;
    internal const string PRUNE_SUFFIX = ContentRouteSuffixes.PruneSuffix;
}
