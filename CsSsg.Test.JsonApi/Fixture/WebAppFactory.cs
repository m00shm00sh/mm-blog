using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;

using CsSsg.Src.Program;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.JsonApi.Fixture;

internal class WebAppFactory(
    ITestOutputHelper outputHelper, PostgresFixture dbFixture, PasswordHashingFixture hashingFixture,
    GarageFixture garageFixture)
    : WebAppFactoryBase(outputHelper, dbFixture, hashingFixture, garageFixture)
{
    protected override string FeatureFlags =>
        string.Join(",", Features.JsonApi, Features.S3MediaStorage);

    protected override void ConfigureHost(IConfigurationBuilder configuration)
    {
        var randomBytes = RandomNumberGenerator.GetBytes(64);
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "csssg-v1-jsonapitest",
            ["Jwt:Secret"] = Convert.ToBase64String(randomBytes)
        });
    }
}
