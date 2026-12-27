using System.Collections.Frozen;
using System.Reflection;

namespace CsSsg.Src.Program;

internal interface IFeatureGater
{
    /// <summary>
    /// Queries whether a flag is active.
    /// </summary>
    /// <param name="flag">the feature flag</param>
    public bool Query(string flag);
    
    /// <summary>
    /// Call some conditional initialization function based on whether a feature is enabled.
    /// </summary>
    /// <param name="flag">The feature flag</param>
    /// <param name="func">The function to conditionally call</param>   
    public void Gate(string flag, Action func)
    {
        if (Query(flag))
            func();
    }

}

/// <summary>
/// Feature flags handler.
/// </summary>
public class Features : IFeatureGater
{
    /// <summary>
    /// This feature flag enables features corresponding to HTML (form) API.
    /// </summary>
    [FeatureFlag] public const string HtmlApi = "htmlapi";
    /// <summary>
    /// This feature flag enables features corresponding to JSON API.
    /// </summary>
    [FeatureFlag] public const string JsonApi = "jsonapi";
    /// <summary>
    /// This feature flag enables S3-compatible blob storage.
    /// </summary>
    [FeatureFlag] public const string S3Storage = "s3storage";

    /// <summary>Deprecated alias for <see cref="S3Storage"/>.</summary>
    internal const string LegacyS3MediaStorage = "s3mediastorage";

    /// <summary>
    /// Deprecated: enables the legacy database media storage (media_blobs) for reading, cleanup, and migration.
    /// </summary>
    [Obsolete("Database media storage is deprecated; use S3Storage. Retained for migration and legacy reads.")]
    [FeatureFlag] public const string DbMediaStorage = "dbmediastorage";

    // use reflection to collect the [FeatureFlag] marked strings to create a lookup set
    private static readonly FrozenSet<string> FlagValues =
        typeof(Features).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(fi => fi.GetCustomAttribute<FeatureFlag>() != null)
            .Select(fi =>
                fi.GetValue(null) as string
                    ?? throw new InvalidOperationException("unexpected: feature flag with null value")
            )
            .ToFrozenSet();

    /// <summary>
    /// Parses a comma separated list of features to enable, creating a new <see cref="Features"/> to store them.
    /// <br />
    /// Unused parameters are printed to standard error.
    /// </summary>
    internal static Features ParseFeatureFlagsString(string flagsStr)
    {
        var unused = new HashSet<string>();
        var deprecated = new HashSet<string>();
        var flags = new HashSet<string>();
        foreach (var flag in 
                 flagsStr
                     .Split(',')
                     .Select(s => s.Trim())
                     .Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            if (FlagValues.Contains(flag))
                flags.Add(flag);
            else if (flag == LegacyS3MediaStorage)
            {
                flags.Add(S3Storage);
                deprecated.Add(flag);
            }
            else
                unused.Add(flag);
        }

        if (deprecated.Count > 0)
        {
            // this function is invoked during building so we don't have a ready logger yet
            Console.Error.WriteLine(
                $"deprecated features: {string.Join(",", deprecated)}; use {S3Storage}");
        }

        if (unused.Count > 0)
        {
            // this function is invoked during building so we don't have a ready logger yet
            Console.Error.WriteLine($"unused features: {string.Join(",", unused)}");
        }

        return new Features(flags);
    }

    private Features(IReadOnlySet<string> flags)
    {
        _flags = flags;
    }

    private readonly IReadOnlySet<string> _flags;

    public bool Query(string flag)
        => _flags.Contains(flag);
}

/// <summary>
/// Environment mode handler.
/// </summary>
public class EnvironmentFeature : IFeatureGater
{
    public static readonly string Dev = Environments.Development;
    public static readonly string Prod = Environments.Production;
    public static readonly string Staging = Environments.Staging;
    
    internal static EnvironmentFeature FromEnvironment(IWebHostEnvironment env)
    {
        if (env.IsDevelopment())
            return new EnvironmentFeature(Dev);
        if (env.IsProduction())
            return new EnvironmentFeature(Prod);
        if (env.IsStaging())
            return new EnvironmentFeature(Staging);
        throw new InvalidOperationException($"unexpected environment state {env}");
    }

    private EnvironmentFeature(string envMode)
    {
        _envMode = envMode;
    }

    private readonly string _envMode;

    public bool Query(string flag)
        => _envMode == flag;
}

internal static class Gater
{
    extension<T>(T feature) where T : IFeatureGater
    {
        public void Gate(string flag, Action func)
            => (feature).Gate(flag, func);
    }
}

[AttributeUsage(AttributeTargets.Field)]
file class FeatureFlag : Attribute;