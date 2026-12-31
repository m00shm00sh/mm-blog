# Static loader CLI

`CsSsg.StaticLoader` uploads a list of local files to the bulk static upsert API
(`POST /api/v1/bulk/static/upsert`). Unlike `CsSsg.ConsoleLoader`, it does not scan directories: pass one or more
file paths as command-line arguments, and each file name is converted to the target static slug.

## Configuration

Copy [`static-loader.toml.example`](../tools/CsSsg.StaticLoader/static-loader.toml.example) to `static-loader.toml`:

```toml
server = "http://localhost:8888"
# Optional; defaults to 50.
# batch_size = 50

[Login]
apikey = "cssg_<prefix>_<secret>"

[Logging]
default = "Information"
```

The config path defaults to `static-loader.toml` in the current directory. Use `--config <path>` to override it.
`batch_size` is the maximum number of files sent in one bulk request.

## Usage

```bash
dotnet run --project tools/CsSsg.StaticLoader -- path/to/site.css path/to/app.js path/to/logo.png
```

Preflight checks every argument is an existing file and rejects duplicate derived slugs before uploading.
Successful uploads are logged per file; per-item or request errors are reported and produce a non-zero exit code.
Uploads use the static API's revision-preserving upsert semantics: an existing slug receives a new revision.

## API key setup

The loader needs an API key whose owner has the `special:admin-content` role and whose permit set includes
`static-uploads`. If `[Login] apikey` is missing or empty, the loader prints the same setup instructions and exits.

Create a least-privilege loader user and key:

```bash
# 1. Provision a user with the admin-content role (requires the app DB configuration).
printf '%s\n' "$PASSWORD" | dotnet run --project tools/CsSsg.AdminCli -- \
  create-user loader@example.com -d -e special:admin-content

# 2. Log in to obtain a JWT.
TOKEN=$(curl -fsS -X POST http://localhost:8888/api/v1/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"email":"loader@example.com","password":"YOUR_PASSWORD"}' \
  | python3 -c 'import json,sys; print(json.load(sys.stdin)["token"])')

# 3. Create an API key with the static-uploads permit.
curl -fsS -X POST http://localhost:8888/api/v1/user/api-keys \
  -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"name":"static-loader","permits":[{"permit":"static-uploads","max_batch_size":50}]}'
```

Copy the returned token into `[Login] apikey` in `static-loader.toml`. The token is only returned once. The same
key can also be created through the HTML page `/user/api-keys`. `max_batch_size` is optional but can be used to cap
each request independently of the config's `batch_size`.
