namespace CsSsg.Src.RateLimiting;

/// <summary>
/// Named rate-limit buckets. The names are part of the configuration surface and the endpoint policies.
/// </summary>
internal static class RateLimitBuckets
{
    internal const string LoginSignup = "login-signup";
    internal const string OtherUserActions = "other-user-actions";
    internal const string ViewMedia = "view-media";
    internal const string ViewMediaHistory = "view-media-history";
    internal const string ViewMediaObjects = "view-media-objects";
    internal const string ViewStatic = "view-static";
    internal const string ViewStaticHistory = "view-static-history";
    internal const string ViewStaticObjects = "view-static-objects";
    internal const string ViewPosts = "view-posts";
    internal const string BulkListing = "bulk-listing";
    internal const string BulkSearch = "bulk-search";
    internal const string ViewPostHistory = "view-post-history";
    internal const string ViewCommentHistory = "view-comment-history";
    internal const string ViewRoles = "view-roles";
    internal const string AdminRoleActions = "admin-role-actions";
    internal const string PostContentWrites = "post-content-writes";
    internal const string PostMetadataWrites = "post-metadata-writes";
    internal const string MediaWrites = "media-writes";
    internal const string MediaUploads = "media-uploads";
    internal const string StaticWrites = "static-writes";
    internal const string StaticUploads = "static-uploads";
    internal const string CommentWrites = "comment-writes";
    internal const string UserSelfWrites = "user-self-writes";
    internal const string ApiKeyManagement = "api-key-management";

    /// <summary>
    /// Retired bucket name retained as a poison sentinel. It is intentionally absent from <see cref="All"/>,
    /// default options, and the permit catalog so any endpoint or permit using it fails.
    /// </summary>
    internal const string BulkOperations = "bulk-operations";

    internal const string Unmatched = "unmatched";

    internal static readonly string[] All =
    [
        LoginSignup,
        OtherUserActions,
        ViewMedia,
        ViewMediaHistory,
        ViewMediaObjects,
        ViewStatic,
        ViewStaticHistory,
        ViewStaticObjects,
        ViewPosts,
        BulkListing,
        BulkSearch,
        ViewPostHistory,
        ViewCommentHistory,
        ViewRoles,
        AdminRoleActions,
        PostContentWrites,
        PostMetadataWrites,
        MediaWrites,
        MediaUploads,
        StaticWrites,
        StaticUploads,
        CommentWrites,
        UserSelfWrites,
        ApiKeyManagement
    ];

    /// <summary>
    /// The administrative role that receives the elevated limit for a bucket, if any.
    /// </summary>
    internal static AdminRole AdminRoleFor(string bucket) => bucket switch
    {
        LoginSignup or Unmatched => AdminRole.None,
        OtherUserActions or ViewRoles or AdminRoleActions or UserSelfWrites or ApiKeyManagement
            => AdminRole.AdminUsers,
        _ => AdminRole.AdminContent
    };

    internal enum AdminRole
    {
        None,
        AdminUsers,
        AdminContent
    }
}
