using LanguageExt;

using Microsoft.Extensions.Logging;

using CsSsg.Src.Post;
using static CsSsg.Src.Post.SharedContent;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Log messages shared by the post and media routing implementations.
/// </summary>
internal static partial class ContentRoutingLogging
{
    [LoggerMessage(LogLevel.Debug,
        "{context}: slug {name}: invalidate cache: uid={uid} public={isPublic}")]
    internal static partial void LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(ILogger logger,
        string context, string name, Guid uid, bool isPublic);

    [LoggerMessage(LogLevel.Information, "updater: commit slug {name}")]
    internal static partial void LogUpdater_CommitBySlugName(ILogger logger, string name);

    [LoggerMessage(LogLevel.Debug, "insert result: {insertStatus}")]
    internal static partial void LogSubmitNew_InsertResultByStatus(ILogger logger,
        Either<Failure, InsertResult> insertStatus);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: rename to {newName}")]
    internal static partial void LogSubmitManage_RenameBySlug(ILogger logger,
        string name, Guid uid, string newName);

    [LoggerMessage(LogLevel.Debug, "rename result: {renameStatus}")]
    internal static partial void LogSubmitManage_RenameResultByStatus(ILogger logger,
        Either<Failure, string> renameStatus);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: change tags to {newTags}")]
    internal static partial void LogSubmitManage_ChangeTagsBySlug(ILogger logger,
        string name, Guid uid, IManageCommand.PostTags newTags);

    [LoggerMessage(LogLevel.Debug, "change permission result: {status}")]
    internal static partial void LogSubmitManage_ChangeTagsResultByStatus(ILogger logger, Option<Failure> status);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: change owner to email={newAuthor}")]
    internal static partial void LogSubmitManage_ChangeAuthorBySlug(ILogger logger,
        string name, Guid uid, string newAuthor);

    [LoggerMessage(LogLevel.Debug, "change author result: {authorResult}")]
    internal static partial void LogSubmitManage_ChangeAuthorResultByStatus(ILogger logger,
        Either<Failure, Guid> authorResult);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: execute delete")]
    internal static partial void LogSubmitManage_ExecuteDeleteForSlug(ILogger logger, string name, Guid uid);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: prune revisions")]
    internal static partial void LogSubmitManage_ExecutePruneForSlug(ILogger logger, string name, Guid uid);

    [LoggerMessage(LogLevel.Debug, "prune revisions result: {status}")]
    internal static partial void LogSubmitManage_PruneResultByStatus(ILogger logger, Option<Failure> status);
}
