using Microsoft.AspNetCore.Builder;

using CsSsg.Migrations;
using CsSsg.Src.Program;

return Run(args);

static int Run(string[] args)
{
    if (args is ["-h"] or ["--help"])
    {
        PrintUsage();
        return 0;
    }

    if (!MigrationsRunner.TryParseCommand(args, out var command))
    {
        PrintUsage();
        return 2;
    }

    string connectionString;
    try
    {
        var builder = WebApplication.CreateSlimBuilder();
        connectionString = builder.Configuration.GetFromEnvironmentOrConfig(
            "DB_URL", "ConnectionStrings:DbUrl");
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 2;
    }

    var result = command == MigrationCommand.Migrate
        ? MigrationsRunner.Migrate(connectionString)
        : MigrationsRunner.MarkMigrated(connectionString);
    if (!result.Successful)
    {
        Console.Error.WriteLine($"migration failed: {result.Error}");
        if (result.ErrorScript is not null)
            Console.Error.WriteLine($"failed script: {result.ErrorScript.Name}");
        return 1;
    }

    var action = command == MigrationCommand.Migrate ? "applied" : "marked";
    Console.WriteLine($"{action} {result.Scripts.Count()} migration script(s)");
    return 0;
}

static void PrintUsage()
{
    Console.Error.WriteLine("""
        Usage:
          dotnet run --project tools/CsSsg.Migrations -- migrate
          dotnet run --project tools/CsSsg.Migrations -- mark-migrated

        migrate        apply pending PostgreSQL migration scripts with DbUp.
        mark-migrated  record all embedded scripts as executed without running them.

        Database configuration is read from DB_URL or ConnectionStrings:DbUrl using the
        same configuration loading as CsSsg.Src.
        """);
}
