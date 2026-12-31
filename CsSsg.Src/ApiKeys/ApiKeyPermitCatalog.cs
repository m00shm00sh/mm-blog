using System.Collections.Frozen;

using CsSsg.Src.RateLimiting;

namespace CsSsg.Src.ApiKeys;

/// <summary>
/// The buckets an API key may be granted. Kept separate from validation so the HTML management form renders the
/// same catalog that the service enforces.
/// </summary>
internal static class ApiKeyPermitCatalog
{
    // API keys are accepted by bulk JSON routes (content and administrative). Single-item user, role, admin,
    // login, and key-management routes stay JWT-only, but bulk user/role routes accept administrative permits.
    internal static readonly IReadOnlyList<string> AllowedPermits =
    [
        RateLimitBuckets.ViewRoles,
        RateLimitBuckets.AdminRoleActions,
        RateLimitBuckets.UserSelfWrites,
        RateLimitBuckets.ViewMedia,
        RateLimitBuckets.ViewMediaHistory,
        RateLimitBuckets.ViewMediaObjects,
        RateLimitBuckets.ViewStatic,
        RateLimitBuckets.ViewStaticHistory,
        RateLimitBuckets.ViewStaticObjects,
        RateLimitBuckets.ViewPosts,
        RateLimitBuckets.BulkListing,
        RateLimitBuckets.BulkSearch,
        RateLimitBuckets.ViewPostHistory,
        RateLimitBuckets.ViewCommentHistory,
        RateLimitBuckets.PostContentWrites,
        RateLimitBuckets.PostMetadataWrites,
        RateLimitBuckets.MediaWrites,
        RateLimitBuckets.MediaUploads,
        RateLimitBuckets.StaticWrites,
        RateLimitBuckets.StaticUploads,
        RateLimitBuckets.CommentWrites
    ];

    private static readonly FrozenSet<string> AllowedPermitSet =
        AllowedPermits.ToFrozenSet(StringComparer.Ordinal);

    internal static bool IsAllowed(string permit)
        => AllowedPermitSet.Contains(permit);
}
