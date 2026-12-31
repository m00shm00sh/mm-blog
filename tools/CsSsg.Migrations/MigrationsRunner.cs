using System.Reflection;

using DbUp;
using DbUp.Engine;
using DbUp.Engine.Output;

namespace CsSsg.Migrations;

public enum MigrationCommand
{
    Migrate,
    MarkMigrated
}

internal static class MigrationsRunner
{
    internal static UpgradeEngine CreateEngine(string connectionString, IUpgradeLog? log = null)
    {
        var builder = DeployChanges.To.PostgresqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly())
            .WithVariablesDisabled();
        builder = log is null ? builder.LogToConsole() : builder.LogTo(log);
        return builder.Build();
    }

    internal static DatabaseUpgradeResult Migrate(string connectionString, IUpgradeLog? log = null)
        => CreateEngine(connectionString, log).PerformUpgrade();

    internal static DatabaseUpgradeResult MarkMigrated(string connectionString, IUpgradeLog? log = null)
        => CreateEngine(connectionString, log).MarkAsExecuted();

    internal static bool TryParseCommand(string[] args, out MigrationCommand command)
    {
        command = default;
        if (args.Length != 1)
            return false;
        switch (args[0])
        {
            case "migrate":
                command = MigrationCommand.Migrate;
                return true;
            case "mark-migrated":
                command = MigrationCommand.MarkMigrated;
                return true;
            default:
                return false;
        }
    }
}
