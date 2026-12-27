using Microsoft.Extensions.Options;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Observability;
using CsSsg.Src.Program;
using CsSsg.Src.Storage;

namespace CsSsg.Src.Static;

internal static class RoutingExtensions
{
    extension(WebApplication app)
    {
        public void AddStaticAssetRoutes(Features flags, ILoggerFactory loggerFactory, Resolver resolver,
            IFusionCache cache, AppMetrics metrics, IOptions<S3StorageOptions>? s3Options)
        {
            flags.Gate(Features.HtmlApi, () =>
            {
                var impl = new RoutingImpl(loggerFactory, resolver, cache, metrics, s3Options);
                impl.AddHtmlRoutes(app);
            });
        }
    }
}
