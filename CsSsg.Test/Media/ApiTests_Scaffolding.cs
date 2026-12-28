using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;
using MObject = CsSsg.Src.SharedTypes.ContentBlob;

using CsSsg.Test.Fixtures;
using CsSsg.Test.SharedTypes;
using CsSsg.Test.StreamSupport;
using CsSsg.Test.User;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region scaffolding

    private readonly Func<AppDbContext> _contextFactory;
    private readonly IPasswordHasher _passwordSvc;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ApiTests> _logger;
    private readonly GarageFixture _garageFixture;

    private readonly IFusionCache _cache = new FusionCache(new FusionCacheOptions());

    private CsSsg.Src.Post.RoutingImpl PostRouting { get; }
    private CsSsg.Src.User.RoutingImpl UserRouting { get; }

    // this must be static for adequate sharing as xunit seems to be producing multiple instances
    private static int _fileCounter;

    const string IMPOSSIBLE_SLUG = "-"; // this slug can never appear because it is invalid

    /// <summary>
    /// Media routing with database-backed storage enabled.
    /// </summary>
    private CsSsg.Src.Media.RoutingImpl MediaRouting { get; }

    /// <summary>
    /// Media routing without any storage handler available.
    /// </summary>
    private CsSsg.Src.Media.RoutingImpl MediaRoutingNoStorage { get; }

    public ApiTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture,
        GarageFixture garageFixture, ITestOutputHelper outputHelper)
    {
        _garageFixture = garageFixture;
        _loggerFactory = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper));
        fixture.DbContextOptionsBuilder.UseLoggerFactory(_loggerFactory);
        _contextFactory = fixture.CreateContext;
        _passwordSvc = hashingFixture.Hasher;
        _logger = _loggerFactory.CreateLogger<ApiTests>();

        var mediaRouting = new CsSsg.Test.Media.MediaRouting(_loggerFactory, _cache);
        MediaRouting = mediaRouting.Shared;
        MediaRoutingNoStorage = mediaRouting.NoStorage;
        PostRouting = new CsSsg.Test.Post.PostRouting(_loggerFactory, _cache).Shared;
        UserRouting = new CsSsg.Test.User.UserRouting(_passwordSvc, _cache, _loggerFactory).Shared;
    }

    private static int _nextFileId => Interlocked.Increment(ref _fileCounter);

    private Task<(string, ClaimsPrincipal)> _nextUserAsync(AppDbContext continueContext)
        => TestUserFactory.SignUpAsync(UserRouting, continueContext, _logger, "media",
            TestContext.Current.CancellationToken);

    private static MObject _makeMediaObject(string cType, RepeatingByteStream stream)
        => new(cType, ":inline:", stream.DeclaredLength);

    #endregion
}
