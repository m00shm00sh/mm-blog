extern alias Migrations;

using DbUp.Engine.Output;
using Npgsql;

using CsSsg.Test.Fixtures;
using Migrations::CsSsg.Migrations;

namespace CsSsg.Test.Migrations;

public class MigrationsToolTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task TestMigrate_AppliesAllScriptsToEmptyDatabase()
    {
        var token = TestContext.Current.CancellationToken;
        var database = await CreateDatabaseAsync(token);
        var connectionString = ConnectionStringFor(database);
        try
        {
            var result = MigrationsRunner.Migrate(connectionString, new NoOpUpgradeLog());
            Assert.True(result.Successful);
            var scriptNames = result.Scripts.Select(script => script.Name).ToList();
            Assert.Contains("0001_CreateTables.sql", scriptNames);
            Assert.Contains("0029_RemoveStaticSlugConflictTrigger.sql", scriptNames);

            var journalCount = await ScalarAsync(connectionString, "SELECT count(*) FROM schemaversions", token);
            Assert.Equal(scriptNames.Count, journalCount);
            var usersTableCount = await ScalarAsync(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'users'",
                token);
            Assert.Equal(1L, usersTableCount);

            var secondRun = MigrationsRunner.Migrate(connectionString, new NoOpUpgradeLog());
            Assert.True(secondRun.Successful);
            Assert.Empty(secondRun.Scripts);
        }
        finally
        {
            await DropDatabaseAsync(database, token);
        }
    }

    [Fact]
    public async Task TestMarkMigrated_RecordsJournalWithoutRunningScripts()
    {
        var token = TestContext.Current.CancellationToken;
        var database = await CreateDatabaseAsync(token);
        var connectionString = ConnectionStringFor(database);
        try
        {
            var discovered = MigrationsRunner.CreateEngine(connectionString, new NoOpUpgradeLog())
                .GetDiscoveredScripts()
                .ToList();
            var result = MigrationsRunner.MarkMigrated(connectionString, new NoOpUpgradeLog());
            Assert.True(result.Successful);

            var journalCount = await ScalarAsync(connectionString, "SELECT count(*) FROM schemaversions", token);
            Assert.Equal(discovered.Count, journalCount);
            var usersTableCount = await ScalarAsync(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'users'",
                token);
            Assert.Equal(0L, usersTableCount);

            var migrateAfterMark = MigrationsRunner.Migrate(connectionString, new NoOpUpgradeLog());
            Assert.True(migrateAfterMark.Successful);
            Assert.Empty(migrateAfterMark.Scripts);
            Assert.Equal(0L, await ScalarAsync(connectionString,
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'users'",
                token));
        }
        finally
        {
            await DropDatabaseAsync(database, token);
        }
    }

    [Theory]
    [InlineData("migrate", MigrationCommand.Migrate, true)]
    [InlineData("mark-migrated", MigrationCommand.MarkMigrated, true)]
    [InlineData("", default(MigrationCommand), false)]
    [InlineData("unknown", default(MigrationCommand), false)]
    public void TestTryParseCommand(string arg, MigrationCommand expected, bool success)
    {
        var args = string.IsNullOrEmpty(arg) ? Array.Empty<string>() : [arg];
        var parsed = MigrationsRunner.TryParseCommand(args, out var command);
        Assert.Equal(success, parsed);
        if (success)
            Assert.Equal(expected, command);
    }

    private async Task<string> CreateDatabaseAsync(CancellationToken token)
    {
        var database = "csssg_migrations_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(AdminConnectionString());
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", connection);
        await command.ExecuteNonQueryAsync(token);
        return database;
    }

    private async Task DropDatabaseAsync(string database, CancellationToken token)
    {
        NpgsqlConnection.ClearAllPools();
        await using var connection = new NpgsqlConnection(AdminConnectionString());
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync(token);
    }

    private string ConnectionStringFor(string database)
        => new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database }.ConnectionString;

    private string AdminConnectionString()
        => new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Database = "postgres",
            Pooling = false
        }.ConnectionString;

    private static async Task<long> ScalarAsync(string connectionString, string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token));
    }
}
