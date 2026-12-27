using LanguageExt;

using CsSsg.Src.Filters;

namespace CsSsg.Src.Static;

internal static class FilterConfigurationExtensions
{
    internal static readonly IfModifiedSinceFilterConfigurator IfModifiedSinceFilterConfig = new("static",
        async (db, slug, token) =>
            (await db.GetModifyTimeForStaticAsync(slug, token)).ToNullable()
    );
}
