# Admin CLI user provisioning

`CsSsg.AdminCli` creates a user directly through the shared application repositories and password hasher,
using the same configuration loading and `DB_URL` / `ConnectionStrings:DbUrl` resolution as `CsSsg.Src`.

## Usage

```text
CsSsg.AdminCli create-user <email> [-d] [-a] [-e role1,role2]
```

The plaintext password is read from the first line of standard input:

```bash
printf '%s\n' "$PASSWORD" | dotnet run --project tools/CsSsg.AdminCli -- create-user admin@example.com -a
```

Options:

- `-d`, `--no-default-roles` — omit the default roles (`view:public`, `view:unlisted`, `search:public`,
  `edit-comment:public`, `special:create-post`, `special:create-media`).
- `-a`, `--admin` — add both administrative roles (`special:admin-content`, `special:admin-users`).
- `-e`, `--extra-role <roles>` — add extra roles as comma-separated `namespace:tag` tokens. May be repeated.
  Supported namespaces are `search`, `view`, `edit`, `edit-comment`, and `special`.

Examples:

```bash
# User with defaults plus an extra editor role.
printf '%s\n' "$PASSWORD" | dotnet run --project tools/CsSsg.AdminCli -- \
  create-user editor@example.com -e view:editors,edit:editors

# No default roles, admin roles, and an additional custom role.
printf '%s\n' "$PASSWORD" | dotnet run --project tools/CsSsg.AdminCli -- \
  create-user admin@example.com -d -a -e special:ops
```

Role history revisions created by the CLI use the reserved actor
`cli-provisioning@system.invalid` (`2d29b6d9-6c38-5414-a355-e980fed7fcbe`), which is excluded from the
admin user listing. Password hashes are generated with the production Argon2id hasher.

Database configuration is read from `DB_URL`, or from `ConnectionStrings:DbUrl` in the standard application
configuration. The `dotnet run --project tools/CsSsg.AdminCli` launch profile sets `ASPNETCORE_ENVIRONMENT=Development`
and runs from the repository root, so the solution-root `appsettings.Development.json` is loaded automatically.
When running a built binary directly (or with `--no-launch-profile`), set `ASPNETCORE_ENVIRONMENT=Development` or
`DOTNET_ENVIRONMENT=Development` and run from the repository root to load `appsettings.Development.json`.
