namespace CsSsg.Src.Program;

internal static class ConfigurationValidation
{
    internal static void ThrowIfObsoleteSections(IConfiguration configuration)
    {
        if (configuration.GetSection("S3MediaStorage").Exists())
            throw new InvalidOperationException(
                "The S3MediaStorage configuration section is obsolete; configure S3 instead.");
        if (configuration.GetSection("MediaBlobGc").Exists())
            throw new InvalidOperationException(
                "The MediaBlobGc configuration section is obsolete; configure StorageBlobGc instead.");
    }
}
