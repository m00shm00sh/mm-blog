using System.Diagnostics.CodeAnalysis;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Shared route constraints for slug-addressed content routes.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class ContentRoutePatterns
{
    private const string RX_OPT_UUID = @"(\.[0-9a-f]{{32}})?";
    private const string SLUG = @"\w+(-\w+)*";
    private const string RX_SLUG_WITH_OPT_UUID = $@"^{SLUG}{RX_OPT_UUID}(\.{SLUG})?$";

    [StringSyntax("Route")] internal const string NAME_SLUG = $"/{{name:regex({RX_SLUG_WITH_OPT_UUID})}}";
}
