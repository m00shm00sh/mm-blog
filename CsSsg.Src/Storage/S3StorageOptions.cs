using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace CsSsg.Src.Storage;

/// <summary>
/// Configuration for one named S3-compatible media storage instance.
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
[SuppressMessage("ReSharper", "UnusedMember.Global")]
[SuppressMessage("ReSharper", "AutoPropertyCanBeMadeGetOnly.Global")]
public class S3StorageInstanceOptions
{
    /// <summary>Stable label encoded into stored media locations. Defaults to the dictionary key.</summary>
    public string? Label { get; set; }

    /// <summary>Bucket that stores media blobs for this instance.</summary>
    public string Bucket { get; set; } = "";

    /// <summary>Alias for <see cref="Bucket"/>.</summary>
    public string BucketName
    {
        get => Bucket;
        set => Bucket = value;
    }

    /// <summary>AWS region or signing region (for example <c>us-east-1</c>).</summary>
    public string? Region { get; set; }

    /// <summary>Optional custom S3-compatible endpoint URL. Leave unset for AWS S3.</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>Alias for <see cref="ServiceUrl"/>.</summary>
    public string? Endpoint
    {
        get => ServiceUrl;
        set => ServiceUrl = value;
    }

    /// <summary>Optional explicit access key. Must be set together with <see cref="SecretKey"/>.</summary>
    public string? AccessKey { get; set; }

    /// <summary>Alias for <see cref="AccessKey"/>.</summary>
    public string? AccessKeyId
    {
        get => AccessKey;
        set => AccessKey = value;
    }

    /// <summary>Optional explicit secret key. Must be set together with <see cref="AccessKey"/>.</summary>
    public string? SecretKey { get; set; }

    /// <summary>Alias for <see cref="SecretKey"/>.</summary>
    public string? SecretAccessKey
    {
        get => SecretKey;
        set => SecretKey = value;
    }

    /// <summary>Optional session token for temporary credentials.</summary>
    public string? SessionToken { get; set; }

    /// <summary>
    /// Object-key prefix inside the bucket. Defaults to <c>media</c>; an empty string places objects at the
    /// bucket root. Leading/trailing slashes are normalized away.
    /// </summary>
    public string? Prefix { get; set; }
}

/// <summary>
/// Configuration for the S3-compatible media storage backend.
/// </summary>
/// <remarks>
/// Instances are named by a stable label that is encoded into stored locations
/// (<c>s3:&lt;label&gt;:&lt;uuid&gt;</c>). A label durably maps to either (region, bucket) for AWS
/// S3 or (service URL, bucket) for custom S3-compatible endpoints such as Garage/testing mocks; credentials are
/// configuration-only. Path-style addressing is derived in code from whether ServiceUrl is set. The top-level
/// properties can define a single implicit instance (label <c>default</c> unless
/// <see cref="DefaultInstance"/> is set) or serve as shared defaults for entries in <see cref="Instances"/>.
/// </remarks>
[SuppressMessage("ReSharper", "UnusedMember.Global")]
[SuppressMessage("ReSharper", "AutoPropertyCanBeMadeGetOnly.Global")]
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
public sealed class S3StorageOptions : S3StorageInstanceOptions
{
    public const string SectionName = "S3";
    internal const string DefaultPrefix = "media";

    /// <summary>Label of the instance used for new media saves and for legacy unlabeled locations.</summary>
    public string? DefaultInstance { get; set; }

    /// <summary>
    /// Label of the S3 instance used for static asset saves. Defaults to <c>static</c> and must be configured
    /// as a separate instance label with prefix <c>static</c>.
    /// </summary>
    public string? StaticInstance { get; set; }

    /// <summary>Alias for <see cref="DefaultInstance"/>.</summary>
    public string? ActiveInstance
    {
        get => DefaultInstance;
        set => DefaultInstance = value;
    }

    /// <summary>
    /// Named storage instances. The dictionary key is the instance label unless the entry sets
    /// <see cref="S3StorageInstanceOptions.Label"/>. Entries inherit unset string settings from the top-level
    /// properties.
    /// </summary>
    public Dictionary<string, S3StorageInstanceOptions> Instances { get; set; } = new();

    internal sealed record ResolvedInstance(
        string Label,
        string Bucket,
        string? Region,
        string? ServiceUrl,
        string? AccessKey,
        string? SecretKey,
        string? SessionToken,
        string Prefix);

    internal sealed record ResolvedConfiguration(
        IReadOnlyDictionary<string, ResolvedInstance> Instances,
        string DefaultLabel);

    private static readonly Regex LabelPattern = new(
        $"^[A-Za-z0-9][A-Za-z0-9._-]{{0,{RepositoryConstants.S3_LABEL_MAXLEN - 1}}}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string? Pick(string? instanceValue, string? topLevelValue)
        => !string.IsNullOrWhiteSpace(instanceValue) ? instanceValue.Trim()
            : !string.IsNullOrWhiteSpace(topLevelValue) ? topLevelValue.Trim()
            : null;

    private static string NormalizePrefix(string? prefix)
        => prefix is null ? DefaultPrefix : prefix.Trim().Trim('/');

    internal ResolvedConfiguration Resolve()
    {
        var defaults = new ResolvedInstance(
            Label: "",
            Bucket: Bucket.Trim(),
            Region: Pick(Region, null),
            ServiceUrl: Pick(ServiceUrl, null),
            AccessKey: AccessKey?.Trim(),
            SecretKey: SecretKey?.Trim(),
            SessionToken: SessionToken?.Trim(),
            Prefix: NormalizePrefix(Prefix));

        var resolved = new Dictionary<string, ResolvedInstance>(StringComparer.Ordinal);
        if (Instances.Count == 0)
        {
            var label = Pick(Label, DefaultInstance) ?? "default";
            ValidateLabel(label);
            resolved[label] = defaults with { Label = label };
            ValidateInstance(resolved[label]);
            return new ResolvedConfiguration(resolved, label);
        }

        foreach (var (key, instance) in Instances)
        {
            var label = Pick(instance.Label, IsNumericKey(key) ? null : key);
            if (string.IsNullOrWhiteSpace(label))
                throw new InvalidOperationException("S3:Instances entries must have a non-empty label");
            ValidateLabel(label);
            if (resolved.ContainsKey(label))
                throw new InvalidOperationException($"duplicate S3 instance label '{label}'");

            var merged = new ResolvedInstance(
                Label: label,
                Bucket: Pick(instance.Bucket, defaults.Bucket) ?? "",
                Region: Pick(instance.Region, defaults.Region),
                ServiceUrl: Pick(instance.ServiceUrl, defaults.ServiceUrl),
                AccessKey: Pick(instance.AccessKey, defaults.AccessKey),
                SecretKey: Pick(instance.SecretKey, defaults.SecretKey),
                SessionToken: Pick(instance.SessionToken, defaults.SessionToken),
                Prefix: instance.Prefix is null ? defaults.Prefix : NormalizePrefix(instance.Prefix));
            ValidateInstance(merged);
            resolved[label] = merged;
        }

        var defaultLabel = Pick(DefaultInstance, null)
            ?? (resolved.Count == 1
                ? resolved.Keys.Single()
                : resolved.ContainsKey("default") ? "default" : null);
        if (defaultLabel is null)
            throw new InvalidOperationException(
                "S3:DefaultInstance is required when multiple instances are configured without one named 'default'");
        if (!resolved.ContainsKey(defaultLabel))
            throw new InvalidOperationException(
                $"S3:DefaultInstance '{defaultLabel}' does not match a configured instance");

        return new ResolvedConfiguration(resolved, defaultLabel);
    }

    internal bool TryValidate(out string? error)
    {
        try
        {
            Resolve();
            error = null;
            return true;
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool IsNumericKey(string key)
        => key.Length != 0 && key.All(char.IsDigit);

    private static void ValidateLabel(string label)
    {
        if (!LabelPattern.IsMatch(label))
            throw new InvalidOperationException(
                $"S3 instance label '{label}' is invalid; labels must match {LabelPattern}");
    }

    private static void ValidateInstance(ResolvedInstance instance)
    {
        if (string.IsNullOrWhiteSpace(instance.Bucket))
            throw new InvalidOperationException($"S3 instance '{instance.Label}' requires Bucket");
        var hasRegion = !string.IsNullOrWhiteSpace(instance.Region);
        var hasServiceUrl = !string.IsNullOrWhiteSpace(instance.ServiceUrl);
        if (hasRegion == hasServiceUrl)
            throw new InvalidOperationException(
                $"S3 instance '{instance.Label}' must set exactly one of Region or ServiceUrl");
        if (string.IsNullOrWhiteSpace(instance.AccessKey) != string.IsNullOrWhiteSpace(instance.SecretKey))
            throw new InvalidOperationException(
                $"S3 instance '{instance.Label}' must set AccessKey and SecretKey together");
    }
}
