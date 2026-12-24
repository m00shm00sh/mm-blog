using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

using CsSsg.Src.Program;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.HtmlApi.Fixture;

internal class WebAppFactory(
    ITestOutputHelper outputHelper, PostgresFixture dbFixture, PasswordHashingFixture hashingFixture,
    GarageFixture garageFixture)
    : WebAppFactoryBase(outputHelper, dbFixture, hashingFixture, garageFixture)
{
    protected override string FeatureFlags =>
        string.Join(",", Features.HtmlApi, Features.S3MediaStorage);

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo("./keys"))
            .SetApplicationName("csssg-htmlapitest");
    }
}
