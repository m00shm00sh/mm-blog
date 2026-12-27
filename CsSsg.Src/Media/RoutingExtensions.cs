using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Observability;
using CsSsg.Src.Program;
using CsSsg.Src.Storage;

namespace CsSsg.Src.Media;

internal static class RoutingExtensions
{
    extension(WebApplication app)
    {
        public void AddMediaRoutes(Features flags, ILoggerFactory loggerFactory, Resolver resolver,
            IFusionCache cache, AppMetrics metrics, string apiPrefix)
        {
            var impl = new RoutingImpl(flags, loggerFactory, resolver, cache, metrics);
            impl.AddMediaRoutes(app, apiPrefix);
        }
    }
}
