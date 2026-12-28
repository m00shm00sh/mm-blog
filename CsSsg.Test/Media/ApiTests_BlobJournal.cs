using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using CsSsg.Src.SharedTypes;
using MObject = CsSsg.Src.SharedTypes.ContentBlob;

using CsSsg.Test.Post;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region in-flight blob journal tests

    [Fact]
    public async Task TestCreateMedia_ClearsInflightWriteOnCommit()
    {
        await using var db = _contextFactory();
        var data = new byte[] { 1, 2, 3 };
        await using var stream = new MemoryStream(data);

        var saved = await _makeResolver().SaveBlobAsync(new StorageConnections(db),
            new BlobStoreRequest(data.Length, "a/a"), stream, TestContext.Current.CancellationToken);
        var location = saved.RequireSuccess(_logger, "save-blob");
        Assert.True(await _inflightExistsAsync(db, location));

        var (_, user) = await _nextUserAsync(db);
        var createResult = await db.CreateNewMediaAsync(user.RequireUid(), $"journal-create-{_nextFileId}.a",
            new MObject("a/a", location, data.Length), TestContext.Current.CancellationToken);
        createResult.RequireSuccess(_logger, "create-media");

        Assert.False(await _inflightExistsAsync(db, location));
    }

    [Fact]
    public async Task TestUpdateMedia_ClearsInflightWriteOnCommit()
    {
        await using var db = _contextFactory();
        var (_, user) = await _nextUserAsync(db);
        var uid = user.RequireUid();

        var initial = await _insertBlobAsync(db, 1, 4);
        var slug = $"journal-update-{_nextFileId}.a";
        var created = await db.CreateNewMediaAsync(uid, slug,
            new MObject("a/a", _blobLocation(initial), 4), TestContext.Current.CancellationToken);
        created.RequireSuccess(_logger, "create-media");

        var data = new byte[] { 2, 2, 2, 2, 2 };
        await using var stream = new MemoryStream(data);
        var saved = await _makeResolver().SaveBlobAsync(new StorageConnections(db),
            new BlobStoreRequest(data.Length, "a/a"), stream, TestContext.Current.CancellationToken);
        var location = saved.RequireSuccess(_logger, "save-blob");
        Assert.True(await _inflightExistsAsync(db, location));

        var cToken = new CsSsg.Src.Post.SharedContent.ConcurrencyToken();
        var update = await db.UpdateMediaObjectAsync(uid, slug,
            new MObject("a/a", location, data.Length), cToken, TestContext.Current.CancellationToken);
        Assert.True(update.IsNone);

        Assert.False(await _inflightExistsAsync(db, location));
    }

    [Fact]
    public async Task TestDeleteMedia_RecordsAndClearsInflightDeletes()
    {
        await using var db = _contextFactory();
        var (_, user) = await _nextUserAsync(db);
        var uid = user.RequireUid();

        var blob = await _insertBlobAsync(db, 3, 3);
        var location = _blobLocation(blob);
        var slug = $"journal-delete-{_nextFileId}.a";
        var created = await db.CreateNewMediaAsync(uid, slug, new MObject("a/a", location, 3),
            TestContext.Current.CancellationToken);
        created.RequireSuccess(_logger, "create-media");

        var cToken = new CsSsg.Src.Post.SharedContent.ConcurrencyToken();
        var deleteResult = await db.DeleteMediaAsync(uid, slug, cToken,
            _ => LanguageExt.Option<Failure>.None, TestContext.Current.CancellationToken);
        var toDelete = deleteResult.RequireSuccess(_logger, "delete-media");
        Assert.Contains(location, toDelete);
        // the metadata delete transaction leaves a record for the storage step
        Assert.True(await _inflightExistsAsync(db, location));

        var handlerResults = (await _makeResolver()
            .DeleteBlobsAsync(new StorageConnections(db), toDelete, TestContext.Current.CancellationToken)).ToList();
        await db.RemoveCompletedInflightBlobsAsync(handlerResults, TestContext.Current.CancellationToken);

        Assert.False(await _blobExistsAsync(db, blob));
        Assert.False(await _inflightExistsAsync(db, location));
    }

    #endregion
}
