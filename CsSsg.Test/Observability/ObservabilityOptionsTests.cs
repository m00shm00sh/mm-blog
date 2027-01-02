using Microsoft.Extensions.Configuration;

using CsSsg.Src.Observability;

namespace CsSsg.Test.Observability;

public class ObservabilityOptionsTests
{
    [Theory]
    [MemberData(nameof(PrometheusDevelopmentDefaults))]
    public void Load_DefaultsPrometheusToDevelopment(bool isDevelopment, bool expected)
    {
        var options = ObservabilityOptions.Load(Configuration(), isDevelopment);

        Assert.Equal(expected, options.Prometheus.Enabled);
    }

    [Theory]
    [MemberData(nameof(PrometheusExplicitSettings))]
    public void Load_HonorsExplicitPrometheusSetting(string value)
    {
        var options = ObservabilityOptions.Load(
            Configuration(("Observability:Prometheus:Enabled", value)), isDevelopment: false);

        Assert.Equal(bool.Parse(value), options.Prometheus.Enabled);
    }

    [Theory]
    [MemberData(nameof(SupportedOtlpProtocols))]
    public void Load_AcceptsOtlpConfiguration(string protocol)
    {
        var configuration = Configuration(
            ("Observability:Otlp:Enabled", "true"),
            ("Observability:Otlp:Endpoint", "https://collector.example:4318"),
            ("Observability:Otlp:Protocol", protocol),
            ("Observability:Otlp:Headers:Authorization", "Bearer test"),
            ("Observability:Otlp:TimeoutMilliseconds", "5000"));

        var options = ObservabilityOptions.Load(configuration, isDevelopment: true);

        Assert.True(options.Otlp.Enabled);
        Assert.Equal("https://collector.example:4318", options.Otlp.Endpoint);
        Assert.Equal(protocol, options.Otlp.Protocol);
        Assert.Equal("Bearer test", options.Otlp.Headers["Authorization"]);
        Assert.Equal(5000, options.Otlp.TimeoutMilliseconds);
    }

    [Fact]
    public void Load_DefaultsTracingAndOtlpSettings()
    {
        var options = ObservabilityOptions.Load(Configuration(), isDevelopment: false);

        Assert.True(options.Enabled);
        Assert.Equal("CsSsg", options.ServiceName);
        Assert.Equal("X-Trace-Id", options.Tracing.TraceIdHeaderName);
        Assert.True(options.Tracing.ExposeRequestIdHeader);
        Assert.Equal("X-Request-Id", options.Tracing.RequestIdHeaderName);
        Assert.Equal(1.0, options.Tracing.SampleRatio);
        Assert.Equal("grpc", options.Otlp.Protocol);
        Assert.Equal(10_000, options.Otlp.TimeoutMilliseconds);
    }

    [Theory]
    [MemberData(nameof(RejectedObservabilityConfigurations))]
    public void Load_RejectsInvalidConfiguration(string caseName, bool isDevelopment,
        Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ObservabilityOptions.Load(configuration, isDevelopment));
        Assert.True(exception.Message.StartsWith("Observability:", StringComparison.Ordinal), caseName);
    }

    public static IEnumerable<object[]> PrometheusDevelopmentDefaults()
    {
        yield return [true, true];
        yield return [false, false];
    }

    public static IEnumerable<object[]> PrometheusExplicitSettings()
    {
        yield return ["true"];
        yield return ["false"];
    }

    public static IEnumerable<object[]> SupportedOtlpProtocols()
    {
        yield return ["grpc"];
        yield return ["http"];
        yield return ["http/protobuf"];
    }

    public static IEnumerable<object[]> RejectedObservabilityConfigurations()
    {
        yield return
        [
            "invalid prometheus path", true,
            Settings(("Observability:Prometheus:Path", "/metrics?x=1"))
        ];
        yield return
        [
            "invalid allowed network", false,
            Settings(("Observability:Prometheus:AllowedNetworks:0", "not-a-cidr"))
        ];
        yield return
        [
            "invalid sample ratio below zero", true,
            Settings(("Observability:Tracing:SampleRatio", "-0.1"))
        ];
        yield return
        [
            "invalid sample ratio above one", true,
            Settings(("Observability:Tracing:SampleRatio", "1.1"))
        ];
        yield return
        [
            "otlp without endpoint", true,
            Settings(("Observability:Otlp:Enabled", "true"))
        ];
        yield return
        [
            "invalid otlp protocol", true,
            Settings(
                ("Observability:Otlp:Enabled", "true"),
                ("Observability:Otlp:Endpoint", "http://collector:4317"),
                ("Observability:Otlp:Protocol", "carrier-pigeon"))
        ];
        yield return
        [
            "invalid otlp endpoint", true,
            Settings(
                ("Observability:Otlp:Enabled", "true"),
                ("Observability:Otlp:Endpoint", "not-an-absolute-uri"))
        ];
        yield return
        [
            "zero otlp timeout", true,
            Settings(
                ("Observability:Otlp:Enabled", "true"),
                ("Observability:Otlp:Endpoint", "http://collector:4317"),
                ("Observability:Otlp:TimeoutMilliseconds", "0"))
        ];
        yield return
        [
            "negative otlp timeout", true,
            Settings(
                ("Observability:Otlp:Enabled", "true"),
                ("Observability:Otlp:Endpoint", "http://collector:4317"),
                ("Observability:Otlp:TimeoutMilliseconds", "-1"))
        ];
        yield return
        [
            "empty service name", true,
            Settings(("Observability:ServiceName", " "))
        ];
        yield return
        [
            "missing request id header", true,
            Settings(
                ("Observability:Tracing:ExposeRequestIdHeader", "true"),
                ("Observability:Tracing:RequestIdHeaderName", " "))
        ];
        yield return
        [
            "empty otlp header name", true,
            Settings(
                ("Observability:Otlp:Enabled", "true"),
                ("Observability:Otlp:Endpoint", "http://collector:4317"),
                ("Observability:Otlp:Headers: ", "value"))
        ];
    }

    private static Dictionary<string, string?> Settings(params (string Key, string Value)[] values)
        => values.ToDictionary(item => item.Key, item => (string?)item.Value);

    private static IConfiguration Configuration(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(Settings(values))
            .Build();
}
