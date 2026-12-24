using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace CsSsg.Test.Fixtures;

/// <summary>
/// Starts an ephemeral single-node Garage S3-compatible server for tests, initializes its cluster layout,
/// creates an access key and bucket, and tears the container down after the test class finishes.
/// </summary>
[SuppressMessage("ReSharper", "ClassNeverInstantiated.Global")]
public partial class GarageFixture : IAsyncLifetime
{
    private const string Region = "us-east-1";
    public const string Bucket = "media-test";
    public const string SecondaryBucket = "media-test-secondary";
    private const string KeyName = "media-test-key";

    private IContainer _container = null!;

    public string ServiceUrl { get; private set; } = "";
    public string AccessKey { get; private set; } = "";
    public string SecretKey { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        var rpcSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var adminToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var config =
            $"""
            metadata_dir = "/var/lib/garage/meta"
            data_dir = "/var/lib/garage/data"
            db_engine = "sqlite"
            replication_factor = 1
            rpc_bind_addr = "0.0.0.0:3901"
            rpc_public_addr = "127.0.0.1:3901"
            rpc_secret = "{rpcSecret}"

            [s3_api]
            s3_region = "{Region}"
            api_bind_addr = "0.0.0.0:3900"
            root_domain = ".s3.garage.localhost"

            [admin]
            api_bind_addr = "0.0.0.0:3903"
            admin_token = "{adminToken}"
            """;

        _container = new ContainerBuilder("dxflrs/garage:v2.1.0")
            .WithPortBinding(3900, true)
            .WithResourceMapping(Encoding.UTF8.GetBytes(config), FilePath.Of("/etc/garage.toml"), 0, 0,
                UnixFileModes.UserRead | UnixFileModes.UserWrite)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("/garage", "status"))
            .Build();

        await _container.StartAsync();
        ServiceUrl = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(3900)}";

        var nodeResult = await _container.ExecAsync(["/garage", "node", "id", "-q"]);
        EnsureSuccess(nodeResult, "garage node id");
        var nodeId = FirstToken(StripAnsi(nodeResult.Stdout));
        if (nodeId.Length < 16)
            throw new InvalidOperationException($"unexpected garage node id: '{nodeId}'");
        nodeId = nodeId[..16];

        EnsureSuccess(await _container.ExecAsync(
            ["/garage", "layout", "assign", "-z", "dc1", "-c", "1G", nodeId]), "garage layout assign");
        EnsureSuccess(await _container.ExecAsync(["/garage", "layout", "apply", "--version", "1"]),
            "garage layout apply");
        EnsureSuccess(await _container.ExecAsync(["/garage", "key", "create", KeyName]), "garage key create");

        var keyInfo = await _container.ExecAsync(["/garage", "key", "info", "--show-secret", KeyName]);
        EnsureSuccess(keyInfo, "garage key info");
        var cleanKeyInfo = StripAnsi(keyInfo.Stdout);
        var keyIdMatch = KeyIdRegex().Match(cleanKeyInfo);
        var secretMatch = SecretKeyRegex().Match(cleanKeyInfo);
        if (!keyIdMatch.Success || !secretMatch.Success)
            throw new InvalidOperationException($"could not parse garage key info:\n{cleanKeyInfo}");
        AccessKey = keyIdMatch.Groups[1].Value;
        SecretKey = secretMatch.Groups[1].Value;

        foreach (var bucket in new[] { Bucket, SecondaryBucket })
        {
            EnsureSuccess(await _container.ExecAsync(["/garage", "bucket", "create", bucket]),
                "garage bucket create");
            EnsureSuccess(await _container.ExecAsync(
                ["/garage", "bucket", "allow", "--read", "--write", "--owner", bucket, "--key", KeyName]),
                "garage bucket allow");
        }
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return _container.DisposeAsync();
    }

    private static string StripAnsi(string text)
        => AnsiRegex().Replace(text, "");

    private static string FirstToken(string text)
    {
        var trimmed = text.Trim();
        var end = trimmed.IndexOfAny([' ', '\r', '\n', '\t', '@']);
        return end < 0 ? trimmed : trimmed[..end];
    }

    private static void EnsureSuccess(ExecResult result, string operation)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"{operation} failed with exit code {result.ExitCode}:\n{result.Stdout}\n{result.Stderr}");
    }

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"Key ID:\s*(\S+)")]
    private static partial Regex KeyIdRegex();

    [GeneratedRegex(@"Secret key:\s*(\S+)")]
    private static partial Regex SecretKeyRegex();
}
