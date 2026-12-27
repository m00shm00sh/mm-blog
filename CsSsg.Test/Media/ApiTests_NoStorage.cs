using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using CsSsg.Src.SharedTypes;
using Routing = CsSsg.Src.Media.Routing;
using SharedContent = CsSsg.Src.Post.SharedContent;

using CsSsg.Test.Post;
using CsSsg.Test.StreamSupport;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    [Fact]
    public async Task TestCreateMedia_WithoutStorageHandler_Fails()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media without storage handler");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("xxx/aaa", stream);
        var name = $"smiley{_nextFileId}.png";
        var slug = Entry.SlugifyFilename(name);

        var result = await MediaRoutingNoStorage.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);

        Assert.True(result.IsLeft);
        result.IfLeft(f => Assert.Equal(Failure.NoHandler, f));
        Assert.Empty(await dbContext.Media.Where(m => m.Slug == slug).ToListAsync(
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestUpdateMedia_WithoutStorageHandler_Fails()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media with storage handler");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var createResult = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = createResult.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Update media without storage handler");
        await using var stream2 = new RepeatingByteStream(2, 2);
        var newFile = _makeMediaObject("xxx/bbb", stream2);
        var updateResult = await MediaRoutingNoStorage.DoSubmitMediaEditForNameAsync(slug, user, newFile, stream2,
            false, cToken, new StorageConnections(dbContext), TestContext.Current.CancellationToken);

        Assert.True(updateResult.IsSome);
        updateResult.IfSome(f => Assert.Equal(Failure.NoHandler, f));

        _logger.LogInformation("Verify original media is unchanged");
        var fetchResult = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
            new StorageConnections(dbContext),
                TestContext.Current.CancellationToken)).RequireSuccess(_logger, "fetch-media");
        await using var gotStream = fetchResult.Item2;
        var gotData = await gotStream.SaveToArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(cType, fetchResult.Item1.ContentType);
        Assert.Equal(1, fetchResult.Item1.Size);
        Assert.Equal(new byte[] { 1 }, gotData);
    }

    [Fact]
    public async Task TestDeleteMedia_WithoutStorageHandler_Fails()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media with storage handler");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var createResult = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = createResult.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();
        var mediaId = await dbContext.Media
            .Where(m => m.Slug == slug)
            .Select(m => m.Id)
            .SingleAsync(TestContext.Current.CancellationToken);

        _logger.LogInformation("Delete media without storage handler");
        var deleteResult = await MediaRoutingNoStorage.DoDeleteMediumAsync(slug, false, uid, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);

        Assert.True(deleteResult.IsSome);
        deleteResult.IfSome(f => Assert.Equal(Failure.NoHandler, f));

        _logger.LogInformation("Verify media metadata was not deleted");
        var gotMediaId = await dbContext.Media
            .Where(m => m.Id == mediaId)
            .Select(m => m.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(mediaId, gotMediaId);

        var fetchResult = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
            new StorageConnections(dbContext),
                TestContext.Current.CancellationToken)).RequireSuccess(_logger, "fetch-media");
        Assert.Equal(cType, fetchResult.Item1.ContentType);
    }

    [Fact]
    public async Task TestGetMedia_WithoutStorageHandler_Fails()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media with storage handler");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("xxx/aaa", stream);
        var name = $"smiley{_nextFileId}.png";
        var createResult = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = createResult.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Get media without storage handler");
        var fetchResult = await MediaRoutingNoStorage.DoGetMediaForNameAsync(slug, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);

        Assert.True(fetchResult.IsLeft);
        fetchResult.IfLeft(f => Assert.Equal(Failure.NoHandler, f));
    }
}
