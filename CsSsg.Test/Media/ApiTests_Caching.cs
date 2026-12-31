using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Filters;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using static CsSsg.Src.Media.FilterConfigurationExtensions;
using static CsSsg.Src.Post.IManageCommand;
using SharedContent = CsSsg.Src.Post.SharedContent;
using Routing = CsSsg.Src.Media.Routing;

using CsSsg.Test.Post;
using CsSsg.Test.StreamSupport;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region if-modified-since caching tests

    [Fact]
    public async Task TestChangeMediaTags_AfterIfModifiedSinceCached_InvalidatesEntry()
    {
        await using var dbContext = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("xxx/aaa", stream);
        var name = $"smiley{_nextFileId}.png";
        var slug = (await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                new StorageConnections(dbContext), token))
            .RequireSuccess(_logger, "create-media");

        var filter = new IfModifiedSinceFilter(_loggerFactory.CreateLogger<IfModifiedSinceFilter>(), _cache,
            dbContext);
        var before = await filter.GetModifyTimeAsync(IfModifiedSinceFilterConfig, slug, token);
        var beforeValue = before.Match(value => value, () => throw new InvalidOperationException("missing mtime"));

        await dbContext.Database.ExecuteSqlAsync(
            $"UPDATE media SET updated_at = updated_at + interval '1 minute' WHERE slug = {slug}", token);

        var command = new SetTags(new PostTags { Tags = ["aux"] });
        (await MediaRouting.DoSubmitChangeTagsForNameAsync(slug, uid, command,
                new SharedContent.ConcurrencyToken(), dbContext, token))
            .RequireSuccess(_logger, "chtag");

        var after = await filter.GetModifyTimeAsync(IfModifiedSinceFilterConfig, slug, token);
        var afterValue = after.Match(value => value, () => throw new InvalidOperationException("missing mtime"));
        Assert.True(afterValue > beforeValue);
    }

    [Fact]
    public async Task TestChangeMediaAuthor_AfterIfModifiedSinceCached_InvalidatesEntry()
    {
        await using var dbContext = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var (_, user) = await _nextUserAsync(dbContext);
        var (email2, _) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("xxx/aaa", stream);
        var name = $"smiley{_nextFileId}.png";
        var slug = (await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                new StorageConnections(dbContext), token))
            .RequireSuccess(_logger, "create-media");

        var filter = new IfModifiedSinceFilter(_loggerFactory.CreateLogger<IfModifiedSinceFilter>(), _cache,
            dbContext);
        var before = await filter.GetModifyTimeAsync(IfModifiedSinceFilterConfig, slug, token);
        var beforeValue = before.Match(value => value, () => throw new InvalidOperationException("missing mtime"));

        await dbContext.Database.ExecuteSqlAsync(
            $"UPDATE media SET updated_at = updated_at + interval '1 minute' WHERE slug = {slug}", token);

        (await MediaRouting.DoSubmitSetAuthorForNameAsync(slug, uid, false, new SetAuthor(email2),
                new SharedContent.ConcurrencyToken(), dbContext, token))
            .RequireSuccess(_logger, "chauthor");

        var after = await filter.GetModifyTimeAsync(IfModifiedSinceFilterConfig, slug, token);
        var afterValue = after.Match(value => value, () => throw new InvalidOperationException("missing mtime"));
        Assert.True(afterValue > beforeValue);
    }

    #endregion

    #region location lookup caching tests

    [Fact]
    public async Task TestFetchMedia_AfterUpdate_UsesFreshLocation()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var slug = (await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                new StorageConnections(dbContext), TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Prime the location cache");
        var firstFetch = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
                new StorageConnections(dbContext), TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "first-fetch");
        await firstFetch.Item2.DisposeAsync();
        Assert.Equal(cType, firstFetch.Item1.ContentType);

        _logger.LogInformation("Update media");
        await using var stream2 = new RepeatingByteStream(2, 2);
        var cType2 = "xxx/bbb";
        var newFile = _makeMediaObject(cType2, stream2);
        (await MediaRouting.DoSubmitMediaEditForNameAsync(slug, user, newFile, stream2, false, cToken,
                new StorageConnections(dbContext), TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "update-media");

        _logger.LogInformation("Fetch media again");
        var secondFetch = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
                new StorageConnections(dbContext), TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "second-fetch");
        await secondFetch.Item2.DisposeAsync();
        Assert.Equal(cType2, secondFetch.Item1.ContentType);
    }

    [Fact]
    public async Task TestFetchMedia_AfterOutOfBandMetadataDelete_UsesCachedLocation()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var slug = (await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                new StorageConnections(dbContext), TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Prime the location cache");
        var firstFetch = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
                new StorageConnections(dbContext), TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "first-fetch");
        await firstFetch.Item2.DisposeAsync();

        _logger.LogInformation("Delete the metadata row out-of-band so the cache is not invalidated");
        dbContext.ChangeTracker.Clear();
        await dbContext.Media
            .Where(m => m.Slug == slug)
            .ExecuteDeleteAsync(TestContext.Current.CancellationToken);

        _logger.LogInformation("Fetch media again; only the cached location can satisfy this");
        var secondFetch = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
                new StorageConnections(dbContext), TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "cached-fetch");
        await secondFetch.Item2.DisposeAsync();
        Assert.Equal(cType, secondFetch.Item1.ContentType);
    }

    #endregion
}
