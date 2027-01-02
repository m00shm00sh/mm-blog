using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using CsSsg.Src.ApiKeys;
using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.User;

namespace CsSsg.Test.RateLimiting;

public class RateLimitPolicyTests
{
    [Fact]
    public void Load_UsesDefaultsAndAppliesPartialOverrides()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:Enabled"] = "false",
                ["RateLimiting:Buckets:view-posts:PermitLimit"] = "7",
                ["RateLimiting:LoginEmail:FailureLimit"] = "3"
            })
            .Build();

        var options = RateLimitOptions.Load(configuration);

        Assert.False(options.Enabled);
        Assert.Equal(7, options.For(RateLimitBuckets.ViewPosts).PermitLimit);
        Assert.Equal(1200, options.For(RateLimitBuckets.ViewPosts).AdminPermitLimit);
        Assert.Equal(60, options.For(RateLimitBuckets.LoginSignup).WindowSeconds);
        Assert.Equal(60, options.Unmatched.PermitLimit);
        Assert.Equal(3, options.LoginEmail.FailureLimit);
        Assert.Equal(900, options.LoginEmail.FailureWindowSeconds);
    }

    [Theory]
    [MemberData(nameof(DefaultBucketLimits))]
    public void Load_DefinesDefaultBucketLimits(string bucket, int permitLimit,
        int adminPermitLimit, int globalPermitLimit, int windowSeconds)
    {
        var options = RateLimitOptions.Load(new ConfigurationBuilder().Build());
        var limits = options.For(bucket);

        Assert.Multiple(
            () => Assert.Equal(permitLimit, limits.PermitLimit),
            () => Assert.Equal(adminPermitLimit, limits.AdminPermitLimit),
            () => Assert.Equal(globalPermitLimit, limits.GlobalPermitLimit),
            () => Assert.Equal(windowSeconds, limits.WindowSeconds));
    }

    [Fact]
    public void BulkOperations_IsRetiredPoisonValue()
    {
        Assert.DoesNotContain(RateLimitBuckets.BulkOperations, RateLimitBuckets.All);
        var defaults = new RateLimitOptions();
        Assert.False(defaults.Buckets.ContainsKey(RateLimitBuckets.BulkOperations));
        Assert.Throws<InvalidOperationException>(() => defaults.For(RateLimitBuckets.BulkOperations));
        Assert.False(ApiKeyPermitCatalog.IsAllowed(RateLimitBuckets.BulkOperations));
        Assert.True(ApiKeyPermitCatalog.IsAllowed(RateLimitBuckets.BulkListing));
        Assert.True(ApiKeyPermitCatalog.IsAllowed(RateLimitBuckets.BulkSearch));
        Assert.True(ApiKeyPermitCatalog.IsAllowed(RateLimitBuckets.StaticUploads));
        Assert.True(ApiKeyPermitCatalog.IsAllowed(RateLimitBuckets.StaticWrites));
        Assert.True(ApiKeyPermitCatalog.IsAllowed(RateLimitBuckets.ViewStatic));
        Assert.True(ApiKeyPermitCatalog.IsAllowed(RateLimitBuckets.ViewStaticObjects));
        Assert.True(ApiKeyPermitCatalog.IsAllowed(RateLimitBuckets.ViewStaticHistory));

        var configured = RateLimitOptions.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:Buckets:bulk-operations:PermitLimit"] = "10"
            }).Build());
        Assert.False(configured.Buckets.ContainsKey(RateLimitBuckets.BulkOperations));
        Assert.Throws<InvalidOperationException>(() => configured.For(RateLimitBuckets.BulkOperations));

        var injected = new RateLimitOptions();
        injected.Buckets[RateLimitBuckets.BulkOperations] = new BucketLimitOptions();
        Assert.Throws<InvalidOperationException>(() => injected.For(RateLimitBuckets.BulkOperations));
    }

    [Theory]
    [MemberData(nameof(AdminRoleCases))]
    public void AdminRoleFor_UsesExpectedAdministrativeTier(string bucket, string expected)
        => Assert.Equal(expected, RateLimitBuckets.AdminRoleFor(bucket).ToString());

    [Fact]
    public void BucketPolicy_UsesStandardLimitForRegularUser()
    {
        var options = OptionsWithViewPostLimits(permitLimit: 1, adminPermitLimit: 2);
        using var limiter = CreateLimiter(options, UserWithRoles(isAdminContent: false));

        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.False(limiter.AttemptAcquire().IsAcquired);
    }

    [Fact]
    public void BucketPolicy_UsesAdminLimitForAdminContent()
    {
        var options = OptionsWithViewPostLimits(permitLimit: 1, adminPermitLimit: 2);
        using var limiter = CreateLimiter(options, UserWithRoles(isAdminContent: true));

        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.False(limiter.AttemptAcquire().IsAcquired);
    }

    [Fact]
    public void BucketPolicy_NoLimiterWhenDisabled()
    {
        var options = OptionsWithViewPostLimits(permitLimit: 1, adminPermitLimit: 2);
        options.Enabled = false;

        var partition = RateLimitingExtensions.CreateBucketPartition(options, RateLimitBuckets.ViewPosts,
            ContextFor(UserWithRoles(isAdminContent: false)));
        using var limiter = partition.Factory(partition.PartitionKey);

        for (var i = 0; i < 10; i++)
            Assert.True(limiter.AttemptAcquire().IsAcquired);
    }

    [Fact]
    public void ApiKeySubject_UsesKeyPartitionAndBulkWorkerTier()
    {
        var context = ContextFor(UserWithRoles(isAdminContent: false));
        var apiKey = ApiKeyContextFor(new ApiKeyPermitPolicy(
            RateLimitBuckets.ViewPosts, ApiKeyPermitMode.Inherit, null, null, null));
        context.Items[ApiKeyContext.ItemKey] = apiKey;

        var subject = DefaultRateLimitSubjectResolver.Instance.Resolve(context, RateLimitBuckets.ViewPosts);

        Assert.Equal(RateLimitTier.BulkWorker, subject.Tier);
        Assert.Equal($"apikey:{apiKey.KeyId:N}:bulk-worker", subject.PartitionKey);
    }

    [Fact]
    public void ApiKeyLimitOverride_UsesExplicitLimitAndInheritsOtherwise()
    {
        var context = ContextFor(UserWithRoles(isAdminContent: false));
        var explicitKey = ApiKeyContextFor(new ApiKeyPermitPolicy(
            RateLimitBuckets.ViewPosts, ApiKeyPermitMode.Limit, 7, 30, null));
        context.Items[ApiKeyContext.ItemKey] = explicitKey;
        var subject = DefaultRateLimitSubjectResolver.Instance.Resolve(context, RateLimitBuckets.ViewPosts);

        var options = new ApiKeyRateLimitOverrides().Resolve(context, RateLimitBuckets.ViewPosts, subject);
        Assert.NotNull(options);
        Assert.Equal(7, options.PermitLimit);
        Assert.Equal(30, options.WindowSeconds);

        var inheritKey = ApiKeyContextFor(new ApiKeyPermitPolicy(
            RateLimitBuckets.ViewPosts, ApiKeyPermitMode.Inherit, null, null, null));
        context.Items[ApiKeyContext.ItemKey] = inheritKey;
        var inherited = new ApiKeyRateLimitOverrides().Resolve(context, RateLimitBuckets.ViewPosts, subject);
        Assert.Null(inherited);
    }

    [Fact]
    public void ApiKeyLimitOverride_AppliesInsideBucketPartition()
    {
        var options = OptionsWithViewPostLimits(permitLimit: 1, adminPermitLimit: 1);
        var context = ContextFor(UserWithRoles(isAdminContent: false));
        context.RequestServices = new ServiceCollection()
            .AddSingleton<IRateLimitLimitOverrides, ApiKeyRateLimitOverrides>()
            .BuildServiceProvider();
        context.Items[ApiKeyContext.ItemKey] = ApiKeyContextFor(new ApiKeyPermitPolicy(
            RateLimitBuckets.ViewPosts, ApiKeyPermitMode.Limit, 2, 60, null));

        var partition = RateLimitingExtensions.CreateBucketPartition(options, RateLimitBuckets.ViewPosts, context);
        using var limiter = partition.Factory(partition.PartitionKey);

        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.False(limiter.AttemptAcquire().IsAcquired);
    }

    private sealed record BucketDefaults(
        string Bucket, int PermitLimit, int AdminPermitLimit, int GlobalPermitLimit, int WindowSeconds,
        RateLimitBuckets.AdminRole AdminRole);

    private static readonly BucketDefaults[] BucketCases =
    [
        new(RateLimitBuckets.LoginSignup, 10, 10, 300, 60, RateLimitBuckets.AdminRole.None),
        new(RateLimitBuckets.OtherUserActions, 120, 600, 3000, 60, RateLimitBuckets.AdminRole.AdminUsers),
        new(RateLimitBuckets.ViewMedia, 300, 1200, 6000, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.ViewMediaHistory, 120, 600, 3000, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.ViewMediaObjects, 120, 600, 3000, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.ViewStatic, 300, 1200, 6000, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.ViewStaticHistory, 120, 600, 3000, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.ViewStaticObjects, 120, 600, 3000, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.ViewPosts, 300, 1200, 6000, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.BulkListing, 120, 600, 3000, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.BulkSearch, 60, 300, 1500, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.ViewPostHistory, 120, 600, 3000, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.ViewCommentHistory, 60, 300, 1500, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.ViewRoles, 60, 300, 1500, 60, RateLimitBuckets.AdminRole.AdminUsers),
        new(RateLimitBuckets.AdminRoleActions, 30, 60, 300, 60, RateLimitBuckets.AdminRole.AdminUsers),
        new(RateLimitBuckets.PostContentWrites, 30, 150, 900, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.PostMetadataWrites, 20, 100, 600, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.MediaWrites, 20, 100, 600, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.MediaUploads, 10, 50, 300, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.StaticWrites, 20, 100, 600, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.StaticUploads, 10, 50, 300, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.CommentWrites, 20, 100, 600, 60, RateLimitBuckets.AdminRole.AdminContent),
        new(RateLimitBuckets.UserSelfWrites, 20, 100, 600, 60, RateLimitBuckets.AdminRole.AdminUsers),
        new(RateLimitBuckets.ApiKeyManagement, 10, 30, 100, 60, RateLimitBuckets.AdminRole.AdminUsers),
    ];

    public static IEnumerable<object[]> DefaultBucketLimits()
        => BucketCases.Select(item => new object[]
        {
            item.Bucket, item.PermitLimit, item.AdminPermitLimit, item.GlobalPermitLimit, item.WindowSeconds
        });

    public static IEnumerable<object[]> AdminRoleCases()
        => BucketCases.Select(item => new object[] { item.Bucket, item.AdminRole.ToString() });

    private static ApiKeyContext ApiKeyContextFor(params ApiKeyPermitPolicy[] permits)
        => new(Guid.NewGuid(), "test", "cssg_test", Guid.NewGuid(),
            permits.ToDictionary(permit => permit.Permit, permit => permit, StringComparer.OrdinalIgnoreCase));

    private static RateLimitOptions OptionsWithViewPostLimits(int permitLimit, int adminPermitLimit)
    {
        var options = new RateLimitOptions();
        options.Buckets[RateLimitBuckets.ViewPosts] = new BucketLimitOptions
        {
            PermitLimit = permitLimit,
            AdminPermitLimit = adminPermitLimit,
            GlobalPermitLimit = 100,
            WindowSeconds = 60
        };
        return options;
    }

    private static RateLimiter CreateLimiter(RateLimitOptions options, ClaimsPrincipal user)
    {
        var partition = RateLimitingExtensions.CreateBucketPartition(options, RateLimitBuckets.ViewPosts,
            ContextFor(user));
        return partition.Factory(partition.PartitionKey);
    }

    private static DefaultHttpContext ContextFor(ClaimsPrincipal user) => new()
    {
        User = user,
        RequestServices = new ServiceCollection().BuildServiceProvider()
    };

    private static ClaimsPrincipal UserWithRoles(bool isAdminContent)
    {
        List<Claim> claims = [new(AuthenticationExtensions.UID_CLAIM_NAME, Guid.NewGuid().ToString())];
        if (isAdminContent)
            claims.Add(new Claim("special", RepositoryConstants.TAG_ADMIN_CONTENT));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }
}
