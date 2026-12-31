using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using static CsSsg.Src.Media.FilterConfigurationExtensions;
using MObject = CsSsg.Src.SharedTypes.ContentBlob;
using static CsSsg.Src.Post.IManageCommand;
using RepositoryConstants = CsSsg.Src.Post.RepositoryConstants;
using SharedContent = CsSsg.Src.Post.SharedContent;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;

using CsSsg.Test.Fixtures;
using CsSsg.Test.Post;
using CsSsg.Test.SharedTypes;
using CsSsg.Test.StreamSupport;
using CsSsg.Test.User;

namespace CsSsg.Test.Media;

public class FilterTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>
{
    #region scaffolding

    private readonly Func<AppDbContext> _contextFactory;
    private readonly IPasswordHasher _passwordSvc;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ApiTests> _logger;

    private readonly IFusionCache _cache = new FusionCache(new FusionCacheOptions());

    // this must be static for adequate sharing as xunit seems to be producing multiple instances
    private static int _fileCounter;

    /// <summary>
    /// Media routing with database-backed storage enabled.
    /// </summary>
    private CsSsg.Src.Media.RoutingImpl MediaRouting { get; }

    private CsSsg.Src.User.RoutingImpl UserRouting { get; }

    public FilterTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture,
        ITestOutputHelper outputHelper)
    {
        _loggerFactory = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper));
        fixture.DbContextOptionsBuilder.UseLoggerFactory(_loggerFactory);
        _contextFactory = fixture.CreateContext;
        _passwordSvc = hashingFixture.Hasher;
        _logger = _loggerFactory.CreateLogger<ApiTests>();

        MediaRouting = new CsSsg.Test.Media.MediaRouting(_loggerFactory, _cache).Shared;
        UserRouting = new CsSsg.Test.User.UserRouting(_passwordSvc, _cache, _loggerFactory).Shared;
    }

    private static int _nextFileId => Interlocked.Increment(ref _fileCounter);

    private Task<(string, ClaimsPrincipal)> _nextUserAsync(AppDbContext continueContext)
        => TestUserFactory.SignUpAsync(UserRouting, continueContext, _logger, "post.filter",
            TestContext.Current.CancellationToken);

    #endregion

    #region ContentAccessPermissionFilter

    [Fact]
    public async Task TestCreateMedia_ThenCheckPermissionsExistOnlyForCreator()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var cfLogger = _loggerFactory.CreateLogger<ContentAccessPermissionFilter>();
        var cfConfig = ContentAccessFilterConfig;
        var (_, uc) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create post");
        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = new MObject(cType, ":inline:", stream.DeclaredLength);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, uc,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");


        _logger.LogInformation("Fetch permissions");
        var filter = new ContentAccessPermissionFilter(cfLogger, _cache, dbContext);
        var perms = await filter.GetPermissionsAsync(cfConfig, slug, uc, TestContext.Current.CancellationToken);
        perms.Match(
            p => Assert.Multiple(
                () => Assert.Equal(AccessLevel.FullControl, p.Item1),
                () => Assert.DoesNotContain("public", p.Item2)),
            () => Assert.Fail("expected permissions but got none"));

        _logger.LogInformation("Fetch public permissions");
        var nullUser = AuthenticationExtensions.NullUser;
        var perms2 = await filter.GetPermissionsAsync(cfConfig, slug, nullUser, TestContext.Current.CancellationToken);
        perms2.Match(p => Assert.Equal(AccessLevel.None, p.Item1),
            () => Assert.Fail("expected permissions but got none"));
    }

    [Fact]
    public async Task TestCreateMedia_ThenMakeItUnlisted_ThenCheckPermissionsExistForAll()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var cfLogger = _loggerFactory.CreateLogger<ContentAccessPermissionFilter>();
        var (_, user) = await _nextUserAsync(dbContext);
        var nullUser = AuthenticationExtensions.NullUser;
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = new MObject(cType, ":inline:", stream.DeclaredLength);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions");
        var tagsCommand = new SetTags(new PostTags(visibility: PostVisibility.Unlisted));
        var manageResult = await MediaRouting.DoSubmitChangeTagsForNameAsync(slug, uid, tagsCommand, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.Match(
            failCode => Assert.Fail($"chperm failed: {failCode}"),
            () => _logger.LogInformation("chperm success"));

        _logger.LogInformation("Fetch permissions");
        var filter = new ContentAccessPermissionFilter(cfLogger, _cache, dbContext);
        var cfConfig = ContentAccessFilterConfig;
        var perms = await filter.GetPermissionsAsync(cfConfig, slug, user, TestContext.Current.CancellationToken);
        perms.Match(
            p => Assert.Multiple(
                () => Assert.Equal(AccessLevel.FullControl, p.Item1),
                () => Assert.Contains(RepositoryConstants.TAG_UNLISTED, p.Item2)),
            () => Assert.Fail("expected permissions but got none"));

        _logger.LogInformation("Fetch public permissions");
        var perms2 = await filter.GetPermissionsAsync(cfConfig, slug, nullUser, TestContext.Current.CancellationToken);
        perms2.Match(
            p => Assert.Equal(AccessLevel.Read, p.Item1),
            () => Assert.Fail("expected permissions but got none"));
    }

    #endregion

    #region WritePermissionFilter

    public static IList<object?[]> TestDataForWritePermissionFilter()
        => WritePermissionFilterTestData.Data();

    [Theory]
    [MemberData(nameof(TestDataForWritePermissionFilter))]
    public async Task TestWritePermissionFilter(object? oExistingAccessLevel, bool createUser, Type? expectedResult)
    {
        await using var dbContext = _contextFactory();
        var user = AuthenticationExtensions.NullUser;
        if (createUser)
            user = (await _nextUserAsync(dbContext)).Item2;
        var wfLogger = _loggerFactory.CreateLogger<WritePermissionFilter>();
        var filter = new WritePermissionFilter(wfLogger, dbContext);
        var wfConfig = WriteFilterConfig;
        var existingAccessLevel = (AccessLevel?)oExistingAccessLevel;
        var result = await filter.VerifyPermissionAsync(wfConfig, existingAccessLevel, "unittest.", user,
            TestContext.Current.CancellationToken);
        if (expectedResult is null)
            result.IfSome(r => Assert.Fail($"expected None but got {r}"));
        else
            result.Match(r => Assert.Equal(expectedResult, r.GetType()),
                () => Assert.Fail("expected {expectedResult} but got None"));
    }

    #endregion
}
