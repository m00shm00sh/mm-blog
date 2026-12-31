# Database migrations CLI

`CsSsg.Migrations` runs the DbUp PostgreSQL migration scripts embedded from
`CsSsg.Src/Sql/Postgres/*.sql`. It reads the database connection from `DB_URL` or
`ConnectionStrings:DbUrl` using the same configuration loading as `CsSsg.Src`.

## Usage

```bash
# Apply all pending migration scripts to the current database state.
dotnet run --project tools/CsSsg.Migrations -- migrate

# Record every embedded script as already executed without running it.
# Useful when an existing database was initialized manually before adopting DbUp.
dotnet run --project tools/CsSsg.Migrations -- mark-migrated
```

Both commands use DbUp's `schemaversions` journal table. `mark-migrated` only records the version rows
and does not execute any schema SQL. Run it only when the target database already matches the embedded
scripts.

The default launch profile runs from the repository root with `ASPNETCORE_ENVIRONMENT=Development`, loading
`appsettings.Development.json`. When running a built binary directly, set `DB_URL` or provide the root
`appsettings.Development.json` configuration with `ASPNETCORE_ENVIRONMENT=Development` or
`DOTNET_ENVIRONMENT=Development`.
