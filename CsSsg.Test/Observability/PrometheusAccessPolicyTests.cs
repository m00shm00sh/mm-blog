using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;

using CsSsg.Src.Observability;

namespace CsSsg.Test.Observability;

public class PrometheusAccessPolicyTests
{
    [Fact]
    public void DevelopmentAllowsAnyClient()
    {
        var policy = Policy("Development");

        Assert.True(policy.IsAllowed(null, isDevelopment: true));
        Assert.True(policy.IsAllowed(IPAddress.Parse("203.0.113.10"), isDevelopment: true));
    }

    [Fact]
    public void ProductionDeniesMissingRemoteIp()
    {
        var policy = Policy("Production", "10.0.0.0/8");

        Assert.False(policy.IsAllowed(null, isDevelopment: false));
    }

    [Fact]
    public void ProductionAllowsIpv4Range()
    {
        var policy = Policy("Production", "10.0.0.0/8");

        Assert.True(policy.IsAllowed(IPAddress.Parse("10.1.2.3"), isDevelopment: false));
        Assert.False(policy.IsAllowed(IPAddress.Parse("11.1.2.3"), isDevelopment: false));
    }

    [Fact]
    public void ProductionAllowsIpv6Range()
    {
        var policy = Policy("Production", "2001:db8::/32");

        Assert.True(policy.IsAllowed(IPAddress.Parse("2001:db8::1"), isDevelopment: false));
        Assert.False(policy.IsAllowed(IPAddress.Parse("2001:db9::1"), isDevelopment: false));
    }

    [Fact]
    public void ProductionMatchesIpv4MappedIpv6Addresses()
    {
        var policy = Policy("Production", "10.0.0.0/8");

        Assert.True(policy.IsAllowed(IPAddress.Parse("::ffff:10.1.2.3"), isDevelopment: false));
    }

    [Fact]
    public void EmptyAllowlistDenies()
    {
        var policy = Policy("Production");

        Assert.False(policy.IsAllowed(IPAddress.Parse("10.1.2.3"), isDevelopment: false));
    }

    [Fact]
    public void DisabledTelemetryDeniesEvenInDevelopment()
    {
        var options = Options("10.0.0.0/8");
        options.Enabled = false;
        var policy = new PrometheusAccessPolicy(options, new TestWebHostEnvironment("Development"));

        Assert.False(policy.IsAllowed(IPAddress.Parse("10.1.2.3"), isDevelopment: true));
    }

    [Fact]
    public void AddressFamilyMismatchDoesNotMatch()
    {
        var policy = Policy("Production", "10.0.0.0/8");

        Assert.False(policy.IsAllowed(IPAddress.Parse("2001:db8::1"), isDevelopment: false));
    }

    [Fact]
    public void InvalidAllowlistNetwork_ThrowsOnConstruction()
    {
        var options = Options("not-a-cidr");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new PrometheusAccessPolicy(options, new TestWebHostEnvironment("Production")));

        Assert.Contains("Invalid CIDR", exception.Message);
    }

    private static PrometheusAccessPolicy Policy(string environment, params string[] networks)
        => new(Options(networks), new TestWebHostEnvironment(environment));

    private static ObservabilityOptions Options(params string[] networks)
        => new()
        {
            Prometheus = new PrometheusOptions
            {
                Enabled = true,
                AllowedNetworks = [.. networks]
            }
        };
}

internal sealed class TestWebHostEnvironment(string environmentName) : IWebHostEnvironment
{
    public string EnvironmentName { get; set; } = environmentName;

    public string ApplicationName { get; set; } = "test";

    public string WebRootPath { get; set; } = string.Empty;

    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

    public string ContentRootPath { get; set; } = string.Empty;

    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
