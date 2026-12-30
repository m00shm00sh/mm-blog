using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;

namespace CsSsg.Src.Program;

internal static class AppServiceCollectionExtensions
{
    extension(WebApplicationBuilder builder)
    {
        internal void AddAppPasswordHasher()
            => builder.Services.AddSingleton<IPasswordHasher, Argon2IdPasswordHasher>();

        internal void AddAppDatabase()
        {
            var dbUrl = builder.Configuration.GetFromEnvironmentOrConfig("DB_URL", "ConnectionStrings:DbUrl");
            builder.Services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(dbUrl, PostgresSupportExtensions.OptionsBuilder)
                    .ApplyOptions());
        }
    }
}
