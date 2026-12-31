
namespace CsSsg.Src.RateLimiting;

/// <summary>
/// Configuration for the application's rate-limit buckets.
/// </summary>
public sealed class RateLimitOptions
{
    private const string SectionName = "RateLimiting";

    /// <summary>
    /// Whether rate limiting is enforced. When disabled, endpoint policies allow every request.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Per-email failed-login lockout settings. These entries are stored in the application cache and expire
    /// automatically after the configured window.
    /// </summary>
    public LoginEmailLimitOptions LoginEmail { get; set; } = new();

    /// <summary>
    /// Limits for requests that do not resolve to an endpoint (unknown paths and other probes).
    /// </summary>
    public BucketLimitOptions Unmatched { get; set; } = new()
    {
        PermitLimit = 60,
        AdminPermitLimit = 60,
        GlobalPermitLimit = 0,
        WindowSeconds = 60
    };

    /// <summary>
    /// Per-bucket limits, keyed by <see cref="RateLimitBuckets"/> names.
    /// </summary>
    public Dictionary<string, BucketLimitOptions> Buckets { get; set; } = DefaultBuckets();

    internal BucketLimitOptions For(string bucket)
    {
        if (bucket == RateLimitBuckets.BulkOperations)
            throw new InvalidOperationException($"retired rate-limit bucket {bucket}");

        return Buckets.TryGetValue(bucket, out var options)
            ? options
            : throw new InvalidOperationException($"missing rate-limit options for bucket {bucket}");
    }

    internal static RateLimitOptions Load(IConfiguration configuration)
    {
        var options = new RateLimitOptions();
        configuration.GetSection(SectionName).Bind(options);

        // Configuration binding can replace the dictionary, so make sure every named bucket exists before
        // applying its section. This also keeps code defaults when the section only overrides one value.
        var defaults = DefaultBuckets();
        foreach (var (bucket, defaultOptions) in defaults)
        {
            if (!options.Buckets.TryGetValue(bucket, out var bucketOptions))
                options.Buckets[bucket] = bucketOptions = defaultOptions;
            configuration.GetSection($"{SectionName}:Buckets:{bucket}").Bind(bucketOptions);
        }

        configuration.GetSection($"{SectionName}:LoginEmail").Bind(options.LoginEmail);
        configuration.GetSection($"{SectionName}:Unmatched").Bind(options.Unmatched);
        options.Buckets.Remove(RateLimitBuckets.BulkOperations);
        return options;
    }

    private static Dictionary<string, BucketLimitOptions> DefaultBuckets() => new(StringComparer.OrdinalIgnoreCase)
    {
        [RateLimitBuckets.LoginSignup] = new()
        {
            PermitLimit = 10,
            AdminPermitLimit = 10,
            GlobalPermitLimit = 300,
            WindowSeconds = 60
        },
        [RateLimitBuckets.OtherUserActions] = new()
        {
            PermitLimit = 120,
            AdminPermitLimit = 600,
            GlobalPermitLimit = 3000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewMedia] = new()
        {
            PermitLimit = 300,
            AdminPermitLimit = 1200,
            GlobalPermitLimit = 6000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewMediaHistory] = new()
        {
            PermitLimit = 120,
            AdminPermitLimit = 600,
            GlobalPermitLimit = 3000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewMediaObjects] = new()
        {
            PermitLimit = 120,
            AdminPermitLimit = 600,
            GlobalPermitLimit = 3000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewStatic] = new BucketLimitOptions
        {
            PermitLimit = 300,
            AdminPermitLimit = 1200,
            GlobalPermitLimit = 6000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewStaticHistory] = new BucketLimitOptions
        {
            PermitLimit = 120,
            AdminPermitLimit = 600,
            GlobalPermitLimit = 3000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewStaticObjects] = new BucketLimitOptions
        {
            PermitLimit = 120,
            AdminPermitLimit = 600,
            GlobalPermitLimit = 3000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewPosts] = new()
        {
            PermitLimit = 300,
            AdminPermitLimit = 1200,
            GlobalPermitLimit = 6000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.BulkListing] = new()
        {
            PermitLimit = 120,
            AdminPermitLimit = 600,
            GlobalPermitLimit = 3000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.BulkSearch] = new()
        {
            PermitLimit = 60,
            AdminPermitLimit = 300,
            GlobalPermitLimit = 1500,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewPostHistory] = new()
        {
            PermitLimit = 120,
            AdminPermitLimit = 600,
            GlobalPermitLimit = 3000,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewCommentHistory] = new()
        {
            PermitLimit = 60,
            AdminPermitLimit = 300,
            GlobalPermitLimit = 1500,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ViewRoles] = new()
        {
            PermitLimit = 60,
            AdminPermitLimit = 300,
            GlobalPermitLimit = 1500,
            WindowSeconds = 60
        },
        [RateLimitBuckets.AdminRoleActions] = new()
        {
            PermitLimit = 30,
            AdminPermitLimit = 60,
            GlobalPermitLimit = 300,
            WindowSeconds = 60
        },
        [RateLimitBuckets.PostContentWrites] = new()
        {
            PermitLimit = 30,
            AdminPermitLimit = 150,
            GlobalPermitLimit = 900,
            WindowSeconds = 60
        },
        [RateLimitBuckets.PostMetadataWrites] = new()
        {
            PermitLimit = 20,
            AdminPermitLimit = 100,
            GlobalPermitLimit = 600,
            WindowSeconds = 60
        },
        [RateLimitBuckets.MediaWrites] = new()
        {
            PermitLimit = 20,
            AdminPermitLimit = 100,
            GlobalPermitLimit = 600,
            WindowSeconds = 60
        },
        [RateLimitBuckets.MediaUploads] = new()
        {
            PermitLimit = 10,
            AdminPermitLimit = 50,
            GlobalPermitLimit = 300,
            WindowSeconds = 60
        },
        [RateLimitBuckets.StaticWrites] = new BucketLimitOptions
        {
            PermitLimit = 20,
            AdminPermitLimit = 100,
            GlobalPermitLimit = 600,
            WindowSeconds = 60
        },
        [RateLimitBuckets.StaticUploads] = new BucketLimitOptions
        {
            PermitLimit = 10,
            AdminPermitLimit = 50,
            GlobalPermitLimit = 300,
            WindowSeconds = 60
        },
        [RateLimitBuckets.CommentWrites] = new()
        {
            PermitLimit = 20,
            AdminPermitLimit = 100,
            GlobalPermitLimit = 600,
            WindowSeconds = 60
        },
        [RateLimitBuckets.UserSelfWrites] = new()
        {
            PermitLimit = 20,
            AdminPermitLimit = 100,
            GlobalPermitLimit = 600,
            WindowSeconds = 60
        },
        [RateLimitBuckets.ApiKeyManagement] = new()
        {
            PermitLimit = 10,
            AdminPermitLimit = 30,
            GlobalPermitLimit = 100,
            WindowSeconds = 60
        }
    };
}

/// <summary>
/// Per-email failed-login lockout settings.
/// </summary>
public sealed class LoginEmailLimitOptions
{
    /// <summary>
    /// Whether failed-login lockout is enforced. Defaults to enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Number of failed attempts within the window that triggers the lockout.
    /// </summary>
    public int FailureLimit { get; set; } = 5;

    /// <summary>
    /// Fixed window for counting failures. The cache entry expires after this window, so the lockout does not
    /// need a separate cleanup path.
    /// </summary>
    public int FailureWindowSeconds { get; set; } = 900;
}

/// <summary>
/// Limits for one rate-limit bucket.
/// </summary>
public sealed class BucketLimitOptions
{
    /// <summary>
    /// Requests allowed per client in the window.
    /// </summary>
    public int PermitLimit { get; set; } = 60;

    /// <summary>
    /// Requests allowed per administrative client in the window.
    /// </summary>
    public int AdminPermitLimit { get; set; } = 300;

    /// <summary>
    /// Requests allowed for the whole bucket in the window. Zero disables the bucket-wide cap.
    /// </summary>
    public int GlobalPermitLimit { get; set; } = 3000;

    /// <summary>
    /// Length of the fixed window in seconds.
    /// </summary>
    public int WindowSeconds { get; set; } = 60;
}
