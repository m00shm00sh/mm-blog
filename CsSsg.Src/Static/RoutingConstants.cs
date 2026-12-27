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

    private const string RX_OPT_UUID = @"(\.[0-9a-f]{{32}})?";
    private const string SLUG = @"\w+(-\w+)*";
    private const string RX_SLUG_WITH_OPT_UUID = $@"^{SLUG}{RX_OPT_UUID}(\.{SLUG})?$";
    [StringSyntax("Route")] internal const string NAME_SLUG = $"/{{name:regex({RX_SLUG_WITH_OPT_UUID})}}";

    internal const string EDIT_SUFFIX = ContentRouteSuffixes.EditSuffix;
    internal const string NEW_SLUG = ContentRouteSuffixes.NewSlug;
    internal const string MANAGE_SUFFIX = ContentRouteSuffixes.ManageSuffix;
    internal const string SUBMIT_RENAME_SUFFIX = ContentRouteSuffixes.SubmitRenameSuffix;
    internal const string SUBMIT_DELETE_SUFFIX = ContentRouteSuffixes.SubmitDeleteSuffix;
}
