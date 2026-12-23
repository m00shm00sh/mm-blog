using Microsoft.EntityFrameworkCore;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.ApiKeys;
using CsSsg.Src.Db;
using CsSsg.Src.RateLimiting;
using CsSsg.Test.Fixtures;

namespace CsSsg.Test.ApiKeys;

public class ApiKeyServiceTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public ApiKeyServiceTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public void TestGenerator_ProducesUniqueHashedTokens()
    {
        var first = ApiKeyGenerator.Generate();
        var second = ApiKeyGenerator.Generate();

        Assert.NotEqual(first.Token, second.Token);
        Assert.StartsWith("cssg_", first.Token, StringComparison.Ordinal);
        Assert.StartsWith(first.Prefix + "_", first.Token, StringComparison.Ordinal);
        Assert.Equal(32, first.Hash.Length);
        Assert.Equal(first.Hash, ApiKeyGenerator.Hash(first.Token));
        Assert.NotEqual(first.Hash, second.Hash);
    }

    [Fact]
    public async Task TestCreateSelfKey_StoresOnlyHashAndInheritPermit()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var service = _service(db);

        var result = await service.CreateAsync(user.Id, actorIsAdmin: false, user.Id,
            new CreateApiKeyRequest("reader", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.ViewPosts)
            ]), token);

        var created = result.Match(value => value, _ => throw new InvalidOperationException("create failed"));
        Assert.StartsWith("cssg_", created.Token, StringComparison.Ordinal);
        Assert.Null(created.Key.RevokedAt);
        Assert.Equal("inherit", Assert.Single(created.Key.Permits).Mode);

        var row = await db.ApiKeys.AsNoTracking().Include(key => key.Permits)
            .SingleAsync(key => key.Id == created.Key.Id, token);
        Assert.Equal(ApiKeyGenerator.Hash(created.Token), row.KeyHash);
        Assert.DoesNotContain(created.Token, Convert.ToHexString(row.KeyHash).ToLowerInvariant());
        Assert.Equal("inherit", row.Permits.Single().PermitMode == ApiKeyPermitMode.Inherit
            ? "inherit"
            : "limit");
    }

    [Fact]
    public async Task TestCreateSelfKey_AllowsOnlyStricterExplicitLimits()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var service = _service(db);

        var stricter = await service.CreateAsync(user.Id, actorIsAdmin: false, user.Id,
            new CreateApiKeyRequest("writer", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.PostContentWrites, PermitLimit: 10,
                    WindowSeconds: 60, MaxBatchSize: 5)
            ]), token);
        var created = stricter.Match(value => value, _ => throw new InvalidOperationException("create failed"));
        Assert.Equal("limit", Assert.Single(created.Key.Permits).Mode);

        var looserLimit = await service.CreateAsync(user.Id, actorIsAdmin: false, user.Id,
            new CreateApiKeyRequest("looser-limit", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.PostContentWrites, PermitLimit: 31, WindowSeconds: 60)
            ]), token);
        Assert.Equal(ApiKeyFailure.NotPermitted,
            looserLimit.Match(_ => throw new InvalidOperationException(), failure => failure));

        var shorterWindow = await service.CreateAsync(user.Id, actorIsAdmin: false, user.Id,
            new CreateApiKeyRequest("shorter-window", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.PostContentWrites, PermitLimit: 10, WindowSeconds: 30)
            ]), token);
        Assert.Equal(ApiKeyFailure.NotPermitted,
            shorterWindow.Match(_ => throw new InvalidOperationException(), failure => failure));
    }

    [Fact]
    public async Task TestCreateSelfKey_AllowsBulkReadPermitsWithStricterDefaults()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var service = _service(db);

        var valid = await service.CreateAsync(user.Id, actorIsAdmin: false, user.Id,
            new CreateApiKeyRequest("bulk-reader", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.BulkListing, PermitLimit: 120, WindowSeconds: 60),
                new ApiKeyPermitInput(RateLimitBuckets.BulkSearch, PermitLimit: 60, WindowSeconds: 60)
            ]), token);
        var created = valid.Match(value => value, _ => throw new InvalidOperationException("create failed"));
        Assert.Equal(2, created.Key.Permits.Count);

        var looserListing = await service.CreateAsync(user.Id, actorIsAdmin: false, user.Id,
            new CreateApiKeyRequest("looser-listing", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.BulkListing, PermitLimit: 121, WindowSeconds: 60)
            ]), token);
        Assert.Equal(ApiKeyFailure.NotPermitted,
            looserListing.Match(_ => throw new InvalidOperationException(), failure => failure));

        var looserSearch = await service.CreateAsync(user.Id, actorIsAdmin: false, user.Id,
            new CreateApiKeyRequest("looser-search", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.BulkSearch, PermitLimit: 61, WindowSeconds: 60)
            ]), token);
        Assert.Equal(ApiKeyFailure.NotPermitted,
            looserSearch.Match(_ => throw new InvalidOperationException(), failure => failure));
    }

    [Fact]
    public async Task TestAdminCreateKey_AllowsExplicitLimits()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var admin = await _createUserAsync(db, token);
        var owner = await _createUserAsync(db, token);
        var service = _service(db);

        var result = await service.CreateAsync(admin.Id, actorIsAdmin: true, owner.Id,
            new CreateApiKeyRequest("bulk", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.PostContentWrites, PermitLimit: 10,
                    WindowSeconds: 60, MaxBatchSize: 100)
            ]), token);

        var created = result.Match(value => value, _ => throw new InvalidOperationException("create failed"));
        var permit = Assert.Single(created.Key.Permits);
        Assert.Equal("limit", permit.Mode);
        Assert.Equal(10, permit.PermitLimit);
        Assert.Equal(60, permit.WindowSeconds);
        Assert.Equal(100, permit.MaxBatchSize);
    }

    [Fact]
    public async Task TestRevokeKey_RespectsOwnershipAndAdminOverride()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var owner = await _createUserAsync(db, token);
        var other = await _createUserAsync(db, token);
        var admin = await _createUserAsync(db, token);
        var service = _service(db);
        var created = (await service.CreateAsync(owner.Id, false, owner.Id,
            new CreateApiKeyRequest("owner", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.ViewPosts)
            ]), token))
            .Match(value => value, _ => throw new InvalidOperationException("create failed"));

        var forbidden = await service.RevokeAsync(other.Id, false, created.Key.Id, token);
        Assert.Equal(ApiKeyFailure.NotPermitted,
            forbidden.Match(_ => throw new InvalidOperationException(), failure => failure));

        var revoked = await service.RevokeAsync(admin.Id, true, created.Key.Id, token);
        Assert.True(revoked.Match(value => value, _ => throw new InvalidOperationException("revoke failed")));

        var row = await db.ApiKeys.AsNoTracking().SingleAsync(key => key.Id == created.Key.Id, token);
        Assert.NotNull(row.RevokedAt);
    }

    [Fact]
    public async Task TestReplacePermits_AllowsOwnerAndValidatesNames()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var owner = await _createUserAsync(db, token);
        var other = await _createUserAsync(db, token);
        var service = _service(db);
        var created = (await service.CreateAsync(owner.Id, false, owner.Id,
            new CreateApiKeyRequest("owner", Permits:
            [
                new ApiKeyPermitInput(RateLimitBuckets.ViewPosts)
            ]), token))
            .Match(value => value, _ => throw new InvalidOperationException("create failed"));

        var ownerReplace = await service.ReplacePermitsAsync(owner.Id, false, created.Key.Id,
            [new ApiKeyPermitInput(RateLimitBuckets.ViewMedia)], token);
        Assert.True(ownerReplace.Match(value => value, _ => throw new InvalidOperationException("replace failed")));

        var otherReplace = await service.ReplacePermitsAsync(other.Id, false, created.Key.Id,
            [new ApiKeyPermitInput(RateLimitBuckets.ViewPosts)], token);
        Assert.Equal(ApiKeyFailure.NotPermitted,
            otherReplace.Match(_ => throw new InvalidOperationException(), failure => failure));

        var invalid = await service.ReplacePermitsAsync(owner.Id, true, created.Key.Id,
            [new ApiKeyPermitInput("not-a-bucket")], token);
        Assert.Equal(ApiKeyFailure.Invalid,
            invalid.Match(_ => throw new InvalidOperationException(), failure => failure));

        var jwtOnlyBucket = await service.ReplacePermitsAsync(owner.Id, true, created.Key.Id,
            [new ApiKeyPermitInput(RateLimitBuckets.ApiKeyManagement)], token);
        Assert.Equal(ApiKeyFailure.Invalid,
            jwtOnlyBucket.Match(_ => throw new InvalidOperationException(), failure => failure));

        var replaced = await service.ReplacePermitsAsync(owner.Id, true, created.Key.Id,
            [new ApiKeyPermitInput(RateLimitBuckets.ViewPosts)], token);
        Assert.True(replaced.Match(value => value, _ => throw new InvalidOperationException("replace failed")));

        replaced = await service.ReplacePermitsAsync(owner.Id, true, created.Key.Id,
            [new ApiKeyPermitInput(RateLimitBuckets.ViewMedia)], token);
        Assert.True(replaced.Match(value => value, _ => throw new InvalidOperationException("replace failed")));

        var row = await db.ApiKeys.AsNoTracking().Include(key => key.Permits)
            .SingleAsync(key => key.Id == created.Key.Id, token);
        Assert.Equal(RateLimitBuckets.ViewMedia, Assert.Single(row.Permits).Permit);
    }

    [Fact]
    public async Task TestRevokePermit_DeletesGrantsAndBlocksNewAssignments()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var owner = await _createUserAsync(db, token);
        var service = _service(db);
        var permit = RateLimitBuckets.MediaUploads;

        var created = (await service.CreateAsync(owner.Id, false, owner.Id,
            new CreateApiKeyRequest("uploader", Permits: [new ApiKeyPermitInput(permit)]), token))
            .Match(value => value, _ => throw new InvalidOperationException("create failed"));

        var revoked = await service.RevokePermitAsync(permit, token);
        Assert.True(revoked.Match(value => value, _ => throw new InvalidOperationException("revoke failed")));
        Assert.False(await db.ApiKeyPermits.AnyAsync(
            row => row.ApiKeyId == created.Key.Id && row.Permit == permit, token));

        var repeated = await service.RevokePermitAsync(permit, token);
        Assert.False(repeated.Match(value => value, _ => throw new InvalidOperationException("revoke failed")));

        var create = await service.CreateAsync(owner.Id, true, owner.Id,
            new CreateApiKeyRequest("replacement", Permits: [new ApiKeyPermitInput(permit)]), token);
        Assert.Equal(ApiKeyFailure.Invalid,
            create.Match(_ => throw new InvalidOperationException(), failure => failure));

        var replace = await service.ReplacePermitsAsync(owner.Id, true, created.Key.Id,
            [new ApiKeyPermitInput(permit)], token);
        Assert.Equal(ApiKeyFailure.Invalid,
            replace.Match(_ => throw new InvalidOperationException(), failure => failure));
    }

    [Fact]
    public async Task TestRevokePermit_InvalidatesAuthCache()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var cache = new FusionCache(new FusionCacheOptions());
        var service = _service(db, cache);
        await cache.SetAsync("auth-snapshot", 1,
            new FusionCacheEntryOptions { Duration = TimeSpan.FromMinutes(1) },
            tags: [ApiKeyAuthCache.AllTag], token: token);

        var revoked = await service.RevokePermitAsync(RateLimitBuckets.ViewCommentHistory, token);
        Assert.True(revoked.Match(value => value, _ => throw new InvalidOperationException("revoke failed")));

        var cached = await cache.TryGetAsync<int>("auth-snapshot", token: token);
        Assert.False(cached.HasValue);
    }

    private static ApiKeyService _service(AppDbContext db, IFusionCache? cache = null)
        => new(db, new RateLimitOptions(), cache ?? new FusionCache(new FusionCacheOptions()));

    private static async Task<CsSsg.Src.Db.User> _createUserAsync(AppDbContext db, CancellationToken token)
    {
        var user = new CsSsg.Src.Db.User
        {
            Email = $"{Guid.CreateVersion7():N}@api-key-service.test",
            PassV2 = ""
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(token);
        return user;
    }
}
