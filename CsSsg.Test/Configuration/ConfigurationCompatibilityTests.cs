using Microsoft.Extensions.Configuration;

using CsSsg.Src.Program;

namespace CsSsg.Test.Configuration;

public class ConfigurationCompatibilityTests
{
    [Fact]
    public void TestS3MediaStorageAlias_EnablesS3Storage()
    {
        var features = Features.ParseFeatureFlagsString("s3mediastorage");
        Assert.True(features.Query(Features.S3Storage));
    }

    [Fact]
    public void TestObsoleteConfigSections_Throw()
    {
        var s3Config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["S3MediaStorage:Bucket"] = "bucket"
            })
            .Build();
        var s3Exception = Assert.Throws<InvalidOperationException>(
            () => ConfigurationValidation.ThrowIfObsoleteSections(s3Config));
        Assert.Contains("S3MediaStorage", s3Exception.Message);

        var gcConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MediaBlobGc:Interval"] = "00:01:00"
            })
            .Build();
        var gcException = Assert.Throws<InvalidOperationException>(
            () => ConfigurationValidation.ThrowIfObsoleteSections(gcConfig));
        Assert.Contains("MediaBlobGc", gcException.Message);

        var currentConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["S3:Bucket"] = "bucket",
                ["StorageBlobGc:Interval"] = "00:01:00"
            })
            .Build();
        ConfigurationValidation.ThrowIfObsoleteSections(currentConfig);
    }
}
