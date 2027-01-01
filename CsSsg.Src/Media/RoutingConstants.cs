using System.Diagnostics.CodeAnalysis;

using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

/// <summary>
/// Route path and pattern constants shared by the media routing classes.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class RoutingConstants
{
    internal const string MEDIA_PREFIX = "/media";
    internal const string LIST_SUFFIX = "/-list";

    [StringSyntax("Route")] internal const string NAME_SLUG = ContentRoutePatterns.NAME_SLUG;

    internal const string EDIT_SUFFIX = ContentRouteSuffixes.EditSuffix;
    internal const string NEW_SLUG = ContentRouteSuffixes.NewSlug;
    internal const string MANAGE_SUFFIX = ContentRouteSuffixes.ManageSuffix;
    internal const string SUBMIT_RENAME_SUFFIX = ContentRouteSuffixes.SubmitRenameSuffix;
    internal const string SUBMIT_TAGS_SUFFIX = ContentRouteSuffixes.TagsSuffix;
    internal const string SUBMIT_AUTHOR_SUFFIX = ContentRouteSuffixes.SubmitAuthorSuffix;
    internal const string SUBMIT_DELETE_SUFFIX = ContentRouteSuffixes.SubmitDeleteSuffix;
    internal const string SUBMIT_PRUNE_SUFFIX = ContentRouteSuffixes.PruneSuffix;

    internal const string STATS_SUFFIX = ContentRouteSuffixes.StatsSuffix;
    internal const string RENAME_SUFFIX = ContentRouteSuffixes.RenameSuffix;
    internal const string TAGS_SUFFIX = ContentRouteSuffixes.TagsSuffix;
    internal const string CHANGE_AUTHOR_SUFFIX = ContentRouteSuffixes.ChangeAuthorSuffix;
    internal const string PRUNE_SUFFIX = ContentRouteSuffixes.PruneSuffix;
}
