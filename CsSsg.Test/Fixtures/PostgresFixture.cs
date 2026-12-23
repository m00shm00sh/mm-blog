using System.Reflection;
using CsSsg.Src.Db;
using DbUp;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit.Sdk;

namespace CsSsg.Test.Fixtures;

public class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer Container = null!;
    public DbContextOptionsBuilder<AppDbContext> DbContextOptionsBuilder = null!;

    public string ConnectionString => Container.GetConnectionString();

    public AppDbContext CreateContext()
        => new(DbContextOptionsBuilder.Options);

    public async ValueTask InitializeAsync()
    {
        Container = new PostgreSqlBuilder("pgvector/pgvector:pg18")
            .WithDatabase("md_blog")
            .Build();
        await Container.StartAsync();
        var connectionString = Container.GetConnectionString();
        var optionsBuilder =  new DbContextOptionsBuilder<AppDbContext>();
        optionsBuilder
            .UseNpgsql(Container.GetConnectionString(), PostgresSupportExtensions.OptionsBuilder)
            .ApplyOptions();
        DbContextOptionsBuilder = optionsBuilder;
        var upgrader = DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly())
            .WithVariablesDisabled()
            .LogToConsole()
            .Build();
        var migrateResult = upgrader.PerformUpgrade();
        if (!migrateResult.Successful)
            throw new XunitException($"Could not execute PostgreSQL migration scripts: {migrateResult.Error}");
    }

    public ValueTask DisposeAsync()
        => Container.DisposeAsync();
}
