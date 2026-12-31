# Console loader CLI

`CsSsg.ConsoleLoader` scans configured directories and loads media and Markdown content through the bulk APIs.
Unlike `CsSsg.StaticLoader`, it uses TOML `[[Dir]]` blocks instead of command-line file arguments.

## Configuration

Create `console-loader.toml` in the repository root:

```toml
server = "http://localhost:8888"

[Login]
apikey = "cssg_<prefix>_<secret>"

[Logging]
default = "Information"

[[Dir]]
path = "content/media"
filter = "end:.png"
type = "media"

[[Dir]]
path = "content/blog"
filter = "end:.md"
type = "content"
```

`filter` accepts either a single `(start|end):<str>` constraint or an array of constraints, for example
`filter = ["start:post-", "end:.md"]`; all constraints in the array must match. Omitting `filter` matches all
files.

## Usage

Run from the repository root:

```bash
dotnet run --project tools/CsSsg.ConsoleLoader
```

The loader uploads media first, rewrites Markdown media links to resolved `/media/{slug}` URLs, and then uploads
blog content and applies tags.

## API key setup

The loader needs an API key whose owner has `special:create-media` and `special:create-post` roles (both are in
default user roles) and whose permit set includes:

- `media-uploads` — `POST /api/v1/bulk/media/upsert`
- `media-writes` — `POST /api/v1/bulk/media/tags`
- `post-content-writes` — `POST /api/v1/bulk/blog/upsert`
- `post-metadata-writes` — `POST /api/v1/bulk/blog/tags`

If `[Login] apikey` is missing or blank, the loader prints the same setup instructions and exits non-zero. A
least-privilege user and key can be created with:

```bash
printf '%s\n' "$PASSWORD" | dotnet run --project tools/CsSsg.AdminCli -- \
  create-user loader@example.com -d -e special:create-media,special:create-post

TOKEN=$(curl -fsS -X POST http://localhost:8888/api/v1/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"email":"loader@example.com","password":"YOUR_PASSWORD"}' \
  | python3 -c 'import json,sys; print(json.load(sys.stdin)["token"])')

curl -fsS -X POST http://localhost:8888/api/v1/user/api-keys \
  -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"name":"console-loader","permits":[
        {"permit":"media-uploads","max_batch_size":50},
        {"permit":"media-writes","max_batch_size":50},
        {"permit":"post-content-writes","max_batch_size":50},
        {"permit":"post-metadata-writes","max_batch_size":50}]}'
```

Copy the returned token into `[Login] apikey`. The same key can be created through the HTML page
`/user/api-keys`.
