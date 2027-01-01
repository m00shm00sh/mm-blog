using CsSsg.Src.Storage;

namespace CsSsg.Test.Storage;

public class S3StorageOptionsTests
{
    [Fact]
    public void Resolve_SingleImplicitInstanceAppliesDefaultsAndNormalizesValues()
    {
        var options = new S3StorageOptions
        {
            Bucket = "  media-bucket  ",
            Region = "  us-east-1  ",
            AccessKey = " access ",
            SecretKey = " secret ",
            SessionToken = " token ",
            Prefix = " /assets/v1/ "
        };

        var resolved = options.Resolve();

        Assert.Equal("default", resolved.DefaultLabel);
        var instance = Assert.Single(resolved.Instances).Value;
        Assert.Equal("default", instance.Label);
        Assert.Equal("media-bucket", instance.Bucket);
        Assert.Equal("us-east-1", instance.Region);
        Assert.Equal("access", instance.AccessKey);
        Assert.Equal("secret", instance.SecretKey);
        Assert.Equal("token", instance.SessionToken);
        Assert.Equal("assets/v1", instance.Prefix);
    }

    [Fact]
    public void Resolve_NullPrefixUsesDefaultAndEmptyPrefixUsesBucketRoot()
    {
        var defaultPrefix = new S3StorageOptions { Bucket = "b", Region = "us-east-1" };
        Assert.Equal(S3StorageOptions.DefaultPrefix, defaultPrefix.Resolve().Instances["default"].Prefix);

        var rootPrefix = new S3StorageOptions { Bucket = "b", Region = "us-east-1", Prefix = "" };
        Assert.Equal("", rootPrefix.Resolve().Instances["default"].Prefix);
    }

    [Fact]
    public void Resolve_NamedInstanceInheritsTopLevelSettingsAndExplicitLabel()
    {
        var options = new S3StorageOptions
        {
            ServiceUrl = "http://127.0.0.1:3900",
            AccessKey = "access",
            SecretKey = "secret",
            Prefix = "media",
            Instances =
            {
                ["primary"] = new S3StorageInstanceOptions
                {
                    Label = "custom",
                    Bucket = "bucket-a",
                    Prefix = "custom-prefix"
                }
            }
        };

        var resolved = options.Resolve();

        Assert.Equal("custom", resolved.DefaultLabel);
        var instance = resolved.Instances["custom"];
        Assert.Equal("bucket-a", instance.Bucket);
        Assert.Equal("http://127.0.0.1:3900", instance.ServiceUrl);
        Assert.Equal("access", instance.AccessKey);
        Assert.Equal("secret", instance.SecretKey);
        Assert.Equal("custom-prefix", instance.Prefix);
    }

    [Fact]
    public void Resolve_MultipleInstancesUseDefaultNamedInstanceWhenPresent()
    {
        var options = new S3StorageOptions
        {
            Region = "us-east-1",
            Instances =
            {
                ["default"] = new S3StorageInstanceOptions { Bucket = "bucket-default" },
                ["secondary"] = new S3StorageInstanceOptions { Bucket = "bucket-secondary" }
            }
        };

        var resolved = options.Resolve();

        Assert.Equal("default", resolved.DefaultLabel);
        Assert.Equal(2, resolved.Instances.Count);
        Assert.Equal("bucket-secondary", resolved.Instances["secondary"].Bucket);
    }

    [Fact]
    public void Resolve_NumericInstanceKeyRequiresExplicitLabel()
    {
        var options = new S3StorageOptions
        {
            Region = "us-east-1",
            Instances =
            {
                ["123"] = new S3StorageInstanceOptions { Bucket = "bucket" }
            }
        };

        var ex = Assert.Throws<InvalidOperationException>(() => options.Resolve());
        Assert.Contains("non-empty label", ex.Message);

        options.Instances["123"].Label = "numbered";
        Assert.Equal("numbered", options.Resolve().DefaultLabel);
    }

    [Theory]
    [InlineData("-leading")]
    [InlineData("bad/path")]
    [InlineData("bad label")]
    [InlineData("bad@name")]
    public void Resolve_RejectsInvalidLabels(string label)
    {
        var options = new S3StorageOptions
        {
            Label = label,
            Bucket = "bucket",
            Region = "us-east-1"
        };

        var ex = Assert.Throws<InvalidOperationException>(() => options.Resolve());
        Assert.Contains("is invalid", ex.Message);
    }

    [Fact]
    public void Resolve_RejectsDuplicateLabels()
    {
        var options = new S3StorageOptions
        {
            Region = "us-east-1",
            Instances =
            {
                ["first"] = new S3StorageInstanceOptions { Label = "duplicate", Bucket = "a" },
                ["second"] = new S3StorageInstanceOptions { Label = "duplicate", Bucket = "b" }
            }
        };

        var ex = Assert.Throws<InvalidOperationException>(() => options.Resolve());
        Assert.Contains("duplicate S3 instance label", ex.Message);
    }

    [Fact]
    public void Resolve_RejectsMissingBucket()
    {
        var options = new S3StorageOptions { Region = "us-east-1" };

        var ex = Assert.Throws<InvalidOperationException>(() => options.Resolve());
        Assert.Contains("requires Bucket", ex.Message);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("us-east-1", "http://127.0.0.1:3900")]
    public void Resolve_RequiresExactlyOneOfRegionOrServiceUrl(string? region, string? serviceUrl)
    {
        var options = new S3StorageOptions
        {
            Bucket = "bucket",
            Region = region,
            ServiceUrl = serviceUrl
        };

        var ex = Assert.Throws<InvalidOperationException>(() => options.Resolve());
        Assert.Contains("exactly one of Region or ServiceUrl", ex.Message);
    }

    [Theory]
    [InlineData("access", null)]
    [InlineData(null, "secret")]
    public void Resolve_RequiresAccessKeyAndSecretKeyTogether(string? accessKey, string? secretKey)
    {
        var options = new S3StorageOptions
        {
            Bucket = "bucket",
            Region = "us-east-1",
            AccessKey = accessKey,
            SecretKey = secretKey
        };

        var ex = Assert.Throws<InvalidOperationException>(() => options.Resolve());
        Assert.Contains("AccessKey and SecretKey together", ex.Message);
    }

    [Fact]
    public void Resolve_RequiresDefaultInstanceForUnnamedMultipleInstances()
    {
        var options = new S3StorageOptions
        {
            Region = "us-east-1",
            Instances =
            {
                ["one"] = new S3StorageInstanceOptions { Bucket = "a" },
                ["two"] = new S3StorageInstanceOptions { Bucket = "b" }
            }
        };

        var ex = Assert.Throws<InvalidOperationException>(() => options.Resolve());
        Assert.Contains("DefaultInstance is required", ex.Message);
    }

    [Fact]
    public void Resolve_RejectsDefaultInstanceNotConfigured()
    {
        var options = new S3StorageOptions
        {
            Region = "us-east-1",
            DefaultInstance = "missing",
            Instances =
            {
                ["one"] = new S3StorageInstanceOptions { Bucket = "a" }
            }
        };

        var ex = Assert.Throws<InvalidOperationException>(() => options.Resolve());
        Assert.Contains("does not match a configured instance", ex.Message);
    }

    [Fact]
    public void TryValidate_ReportsSuccessOrFailureMessage()
    {
        var valid = new S3StorageOptions { Bucket = "bucket", Region = "us-east-1" };
        Assert.True(valid.TryValidate(out var validError));
        Assert.Null(validError);

        var invalid = new S3StorageOptions { Bucket = "bucket" };
        Assert.False(invalid.TryValidate(out var invalidError));
        Assert.Contains("exactly one of Region or ServiceUrl", invalidError);
    }
}
