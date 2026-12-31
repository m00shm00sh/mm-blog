using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using CsSsg.Src.SharedTypes;
using MObject = CsSsg.Src.SharedTypes.ContentBlob;
using SharedContent = CsSsg.Src.Post.SharedContent;
using Routing = CsSsg.Src.Media.Routing;

using CsSsg.Test.Post;
using CsSsg.Test.StreamSupport;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region metadata validation tests

    private static readonly string OversizedString = new('a', 256);

    private async Task _assertCreateRejectedAsync(MObject contents, Failure expected)
    {
        await using var db = _contextFactory();
        var (_, user) = await _nextUserAsync(db);
        var uid = user.RequireUid();
        var slug = $"invalid-{_nextFileId}.a";

        var result = await db.CreateNewMediaAsync(uid, slug, contents, TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "create-media", expected);
        Assert.False(await db.Media.AnyAsync(m => m.Slug == slug, TestContext.Current.CancellationToken));
    }

    [Fact]
    public Task TestCreateMedia_RejectsEmptyContentType()
        => _assertCreateRejectedAsync(new MObject("", ":inline:", 1), Failure.Conflict);

    [Fact]
    public Task TestCreateMedia_RejectsWhitespaceContentType()
        => _assertCreateRejectedAsync(new MObject("   ", ":inline:", 1), Failure.Conflict);

    [Fact]
    public Task TestCreateMedia_RejectsOversizedContentType()
        => _assertCreateRejectedAsync(new MObject(OversizedString, ":inline:", 1), Failure.TooLong);

    [Fact]
    public Task TestCreateMedia_RejectsEmptyLocation()
        => _assertCreateRejectedAsync(new MObject("a/a", "", 1), Failure.Conflict);

    [Fact]
    public Task TestCreateMedia_RejectsOversizedLocation()
        => _assertCreateRejectedAsync(new MObject("a/a", OversizedString, 1), Failure.TooLong);

    [Fact]
    public Task TestCreateMedia_RejectsNegativeSize()
        => _assertCreateRejectedAsync(new MObject("a/a", ":inline:", -1), Failure.Conflict);

    [Fact]
    public Task TestCreateMedia_RejectsOversizedSize()
        => _assertCreateRejectedAsync(new MObject("a/a", ":inline:", (long)int.MaxValue + 1), Failure.TooLong);

    [Fact]
    public async Task TestUpdateMedia_RejectsInvalidMetadataWithoutAddingRevision()
    {
        await using var db = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(db);
        var uid = user.RequireUid();

        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("a/a", stream);
        var name = $"validation{_nextFileId}.a";
        var created = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(db), TestContext.Current.CancellationToken);
        var slug = created.RequireSuccess(_logger, "create-media");
        var mediaId = await db.Media.Where(m => m.Slug == slug).Select(m => m.Id).SingleAsync(
            TestContext.Current.CancellationToken);
        var cToken = new SharedContent.ConcurrencyToken();

        var updateResult = await db.UpdateMediaObjectAsync(uid, slug, new MObject("", ":inline:", 1), cToken,
            TestContext.Current.CancellationToken);
        Failure? got = null;
        updateResult.IfSome(f => got = f);
        Assert.Equal(Failure.Conflict, got);
        Assert.Equal(1, await db.MediaRevisions.CountAsync(r => r.MediaId == mediaId,
            TestContext.Current.CancellationToken));

        var oversizedResult = await db.UpdateMediaObjectAsync(uid, slug,
            new MObject("a/a", OversizedString, 1), cToken, TestContext.Current.CancellationToken);
        got = null;
        oversizedResult.IfSome(f => got = f);
        Assert.Equal(Failure.TooLong, got);
        Assert.Equal(1, await db.MediaRevisions.CountAsync(r => r.MediaId == mediaId,
            TestContext.Current.CancellationToken));
    }

    #endregion
}
