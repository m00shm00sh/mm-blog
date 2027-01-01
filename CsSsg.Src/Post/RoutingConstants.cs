using System.Diagnostics.CodeAnalysis;

using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Post;

/// <summary>
/// Route path and pattern constants shared by the post routing classes.
/// </summary>
internal static class RoutingConstants
{
    internal const string BLOG_PREFIX = "/blog";
    internal const string SEARCH_PATH = "/search";
    internal const string NEW_SLUG = ContentRouteSuffixes.NewSlug;

    private const string RX_SLUG_WITH_OPT_UUID = @"^\w+(-\w+)*(\.[0-9a-f]{{32}})?$";
    [StringSyntax("Route")] internal const string NAME_SLUG = $"/{{name:regex({RX_SLUG_WITH_OPT_UUID})}}";

    internal const string EDIT_SUFFIX = ContentRouteSuffixes.EditSuffix;
    internal const string MANAGE_SUFFIX = ContentRouteSuffixes.ManageSuffix;
    internal const string SUBMIT_RENAME_SUFFIX = ContentRouteSuffixes.SubmitRenameSuffix;
    internal const string SUBMIT_TAGS_SUFFIX = "/perms";
    internal const string SUBMIT_AUTHOR_SUFFIX = ContentRouteSuffixes.SubmitAuthorSuffix;
    internal const string SUBMIT_DELETE_SUFFIX = ContentRouteSuffixes.SubmitDeleteSuffix;
    internal const string SUBMIT_PRUNE_SUFFIX = ContentRouteSuffixes.PruneSuffix;

    internal const string STATS_SUFFIX = ContentRouteSuffixes.StatsSuffix;
    internal const string RENAME_SUFFIX = ContentRouteSuffixes.RenameSuffix;
    internal const string TAGS_SUFFIX = ContentRouteSuffixes.TagsSuffix;
    internal const string CHANGE_AUTHOR_SUFFIX = ContentRouteSuffixes.ChangeAuthorSuffix;
    internal const string PRUNE_SUFFIX = ContentRouteSuffixes.PruneSuffix;

    internal const string COMMENTS_SUFFIX = "/comments";
    internal const string COMMENT_ID_SUFFIX = COMMENTS_SUFFIX + "/{commentId:guid}";
    internal const string COMMENT_EDIT_SUFFIX = "/edit";
    internal const string COMMENT_REPLY_SUFFIX = "/reply";
    internal const string COMMENT_REVISIONS_SUFFIX = "/revisions";
    internal const string COMMENT_REDACT_SUFFIX = "/redact";
    internal const string COMMENT_DELETE_SUFFIX = "/delete";
}
