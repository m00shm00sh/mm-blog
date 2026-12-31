# Multiuser Markdown Blog (formerly CsSsg), a multiuser blog engine whose posts render as Markdown

## Requirements:
- .NET 10
- PostgreSQL 18+ with the `pgvector` extension (server-side UUIDv7 support for slug conflict resolution;
  hybrid post search uses the `vector` type from migration `0023_AddPostSearch.sql`)

## Usage:
- Apply database migrations: `dotnet run --project tools/CsSsg.Migrations -- migrate`
  (see [docs/migrations.md](docs/migrations.md))
- `./launch-dev-server.sh`
- Browse 127.0.0.1:8888 or use the REST+JSON API
- OpenAPI document for the JSON API (development only): http://127.0.0.1:8888/openapi/v1.json
- Sign up: http://127.0.0.1:8888/user/signup
- Log in: http://127.0.0.1:8888/user/login
- Admin user list (HTML API): see [docs/user-admin.md](docs/user-admin.md)
- Provision a user from the command line: see [Admin CLI user provisioning](#admin-cli-user-provisioning)
  and [docs/admin-cli.md](docs/admin-cli.md)
- Bulk-upload static files from the command line: see [docs/static-loader.md](docs/static-loader.md)
- Load media and blog content from directories: see [docs/console-loader.md](docs/console-loader.md)
- API-key management (HTML API): see [docs/api-keys-html.md](docs/api-keys-html.md)

## Admin CLI user provisioning:
- `CsSsg.AdminCli` creates users through the shared user repository and Argon2id password hasher, using the same
  `DB_URL` / `ConnectionStrings:DbUrl` configuration loading as `CsSsg.Src`. No manual SQL or password-hash
  provisioning is needed.
- Usage:
  ```text
  CsSsg.AdminCli create-user <email> [-d] [-a] [-e role1,role2]
  ```
- The plaintext password is read from the first line of standard input:
  ```bash
  printf '%s\n' "$PASSWORD" | \
    dotnet run --project tools/CsSsg.AdminCli -- create-user admin@example.com -a
  ```
- Options:
  - `-d`, `--no-default-roles`: omit the default roles (`view:public`, `view:unlisted`, `search:public`,
    `edit-comment:public`, `special:create-post`, `special:create-media`). Default roles are included otherwise.
  - `-a`, `--admin`: add both administrative roles (`special:admin-content`, `special:admin-users`). Admin roles
    are not granted unless this option is given.
  - `-e`, `--extra-role <roles>`: add extra roles as comma-separated `namespace:tag` tokens. Repeatable.
    Supported namespaces are `search`, `view`, `edit`, `edit-comment`, and `special`.
- Examples:
  ```bash
  # Default roles plus extra editor roles.
  printf '%s\n' "$PASSWORD" | \
    dotnet run --project tools/CsSsg.AdminCli -- create-user editor@example.com -e view:editors,edit:editors

  # No default roles, admin roles, and one extra custom role.
  printf '%s\n' "$PASSWORD" | \
    dotnet run --project tools/CsSsg.AdminCli -- create-user admin@example.com -d -a -e special:ops
  ```
- Role history revisions created by the CLI are attributed to the reserved actor
  `cli-provisioning@system.invalid` (`2d29b6d9-6c38-5414-a355-e980fed7fcbe`), which is excluded from the admin
  user listing. Password hashes use the production Argon2id hasher so provisioned users can log in normally.
- Database configuration is read from `DB_URL` or `ConnectionStrings:DbUrl`. The
  `dotnet run --project tools/CsSsg.AdminCli` launch profile loads the solution-root `appsettings.Development.json`
  automatically; when running a built binary directly, set `ASPNETCORE_ENVIRONMENT=Development` or
  `DOTNET_ENVIRONMENT=Development` from the repository root. See [docs/admin-cli.md](docs/admin-cli.md) for the
  detailed reference.

## Testing:
- `dotnet test`
- `./inspect-code.sh` (after a build/test) runs ReSharper InspectCode and writes SARIF and
  text reports to `artifacts/inspectcode/`; only ERROR-level findings fail the run

## Rate limiting:
- Enabled by default; disable with `RateLimiting:Enabled=false` (environment form: `RateLimiting__Enabled=false`).
- Each endpoint selects a named bucket. Authenticated requests are limited per user; anonymous requests are
  limited per remote IP. Every bucket also has an overall per-instance cap.
- `admin-users` gets the elevated limit for user/role buckets; `admin-content` gets it for content buckets.
- Normal role reads use `view-roles`; role updates and role history share the administrative `admin-role-actions`
  bucket. Post writes are split into `post-content-writes` and `post-metadata-writes`, mirroring the media
  upload/metadata split.
- Login/signup is limited per-IP and globally. Login also has a per-email failed-attempt lockout keyed by a
  normalized email hash before the password verification/DB lookup; it increments on failure and clears on
  success. The lockout window is a per-cache-insert TTL, so it expires automatically and retries cannot extend
  it. Configure it with `RateLimiting:LoginEmail` (`FailureLimit`, `FailureWindowSeconds`). The singleton
  `ILoginAttemptLimiter` is the swap point: the current `FusionCacheLoginAttemptLimiter` can be replaced later by
  a Redis implementation using atomic `INCR`/`EXPIRE` without changing the login routing. Distributed attempts
  against one account are still only fully covered when FusionCache's L2 is configured; with memory-only cache
  the counters are per instance. Users behind a shared NAT share the per-IP budget.
- Defaults live in `CsSsg.Src/RateLimiting/RateLimitOptions.cs` and can be overridden per bucket, for example:
  ```json
  "RateLimiting": {
    "Enabled": true,
    "Buckets": {
      "view-posts": { "PermitLimit": 600, "AdminPermitLimit": 2400, "GlobalPermitLimit": 12000 },
      "login-signup": { "PermitLimit": 5, "GlobalPermitLimit": 120 }
    }
  }
  ```
- Limits are in-memory per app instance. If the app runs on multiple instances, the effective limit is the
  configured limit multiplied by the instance count; use a gateway or a shared counter store for a single
  cluster-wide limit. Anonymous IP partitioning also requires the real client IP to reach the app (configure
  forwarded headers at the reverse proxy if applicable).
- API keys use their own `apikey:<key-id>` partitions and the `BulkWorker` tier. A permit may inherit the
  bucket default or set an explicit per-key limit. Content bulk routes bill each item to its applicable
  item bucket and use explicit route request budgets; `bulk-listing` (`120`/`600`/`3000` per `60s`) and
  `bulk-search` (`60`/`300`/`1500` per `60s`) are dedicated permits for blog bulk reads, while single-item
  listing/search remain on `view-posts`; `bulk-operations` is retired. `api-key-management` limits key
  management.

## API keys:
- Content JSON routes accept `X-Api-Key: cssg_<prefix>_<secret>`. API keys and JWT access tokens are both
  accepted there; all bulk routes (`/api/v1/bulk/*`) are API-key-only, including user/role bulk routes via
  administrative item-bucket permits. Single-item user, role, admin, login, and key-management routes remain
  JWT-only.
- Keys are user-owned and inherit the owner's current roles. A key is further restricted by an opt-in permit
  allowlist: a missing permit means the key cannot use that rate-limit bucket.
- A permit is either `inherit` (use the user/global bucket default) or `limit` with an explicit positive
  request count and window. `max_batch_size` is an optional independent cap for bulk endpoints.
- Create, list, get, revoke, and re-scope keys at `/api/v1/user/api-keys` with a JWT. Users may set explicit
  limits only when they are stricter than the bucket defaults: the permit limit may not exceed the default
  limit and the window may not be shorter. `admin-users` may set any limit and manage another user's keys
  under `/api/v1/user/{email}/api-keys`.
- Self-service keys may include write or bulk permits. A permit does not grant roles: effective access is
  still the intersection of the permit allowlist and the owner's current roles. Write/bulk permits are allowed
  by policy because they cannot exceed the owner's permissions.
- Permit bucket names are monotonically revocable: revoking a bucket tombstones the name immutably and deletes
  existing grants; the database rejects new grants for revoked names. Global permit revocation is operational
  and clears auth snapshots through the service path.
- The plaintext token is returned exactly once at creation. Only its SHA-256 hash and display prefix are
  stored.
- API-key auth snapshots are cached for 30 seconds. Revocation and permit changes invalidate the key entry
  immediately on the handling instance; without cluster-wide invalidation propagation, other instances can
  remain stale for up to the cache TTL. Role changes are checked through PVer; expiry is checked on every
  request. Out-of-band database edits can remain visible for the cache TTL. See
  [docs/api-keys.md](docs/api-keys.md) for the shared-cache race and staleness caveats.
- Limits are per API key, not aggregated per owner: an aggregate per-user rate limit spanning interactive
  sessions and all of a user's API keys is left unimplemented. Live counters remain in the in-memory rate
  limiter. See [docs/api-keys.md](docs/api-keys.md) for the full API-key contract and
  [docs/rate-limiting.md](docs/rate-limiting.md) for the unified interactive/bulk rate-limit middleware design.

## Observability:
- `Observability:Enabled` (default `true`) toggles telemetry registration and the correlation middleware.
- `/metrics` is enabled by default in Development. In other environments it is disabled unless
  `Observability:Prometheus:Enabled=true` is set explicitly.
- Production scraping requires an IP allowlist. Set `Observability:Prometheus:AllowedNetworks` to CIDR ranges
  (IPv4 or IPv6) for cloud monitoring or other trusted scrapers. Requests outside the allowlist return an empty
  `404`; an enabled endpoint with no allowlist fails closed. Example:
  ```json
  "Observability": {
    "Prometheus": {
      "Enabled": true,
      "Path": "/metrics",
      "AllowedNetworks": [ "10.0.0.0/8", "2001:db8::/32" ]
    }
  }
  ```
- `X-Forwarded-For` is not trusted by default. If the app is behind a reverse proxy, configure ASP.NET Core
  forwarded headers with the known proxies/networks so the resolved client IP is checked against the allowlist.
- Responses include `X-Trace-Id` and `X-Request-Id`; incoming W3C `traceparent` headers are honored. Set
  `Observability:Tracing:TraceIdHeaderName` or `RequestIdHeaderName` to change the response headers.
- OTLP trace/metric export is opt-in with `Observability:Otlp:Enabled=true`; set `Endpoint`, `Protocol`
  (`grpc`, `http`, `http/protobuf`), optional `Headers`, and `TimeoutMilliseconds`. TLS follows the endpoint
  scheme (`https://`). OTLP is disabled by default and requires no collector for local startup or tests.
- See [docs/observability.md](docs/observability.md) for metric names/tags, cardinality budgets, redaction
  rules, retention/access guidance, and the operational runbook.

## Media storage:
- Media and static asset blobs use an S3-compatible object store under the `s3storage` feature flag
  (the deprecated `s3mediastorage` flag is aliased with a warning); static assets use the `static`
  S3 instance/prefix and replace `UseStaticFiles` at `/static/{slug}`. The legacy PostgreSQL
  `media_blobs` backend (`dbmediastorage`) is deprecated and a background worker migrates existing
  blobs to S3.
- S3 instance labels are persisted in the `s3_labels` table mapping each label to `(region, bucket)` for AWS S3
  or `(service_url, bucket)` for Garage/testing mocks and custom S3-compatible endpoints; credentials stay in
  configuration/secrets keyed by label and path-style addressing is derived from whether `service_url` is set.
- Configure `S3` options for AWS S3 or any compatible endpoint, see
  [CsSsg.Src/Storage/README.md](CsSsg.Src/Storage/README.md) for configuration, migration, and local development.
- Static assets expose JSON/bulk management APIs and API-key permits; see
  [CsSsg.Src/Static/README.md](CsSsg.Src/Static/README.md) for routes, permits, upsert/rename semantics, and
  concurrency behavior.

## Search:
- Post search uses EF Core queries over `post_search_documents`: weighted English full-text `tsvector` search
  over `(title, contents)` plus `pgvector` cosine similarity, fused with reciprocal rank fusion after the
  candidate queries return. Results use keyset pagination with a default page limit of 20 and a higher hard
  cap; rows are filtered by the viewer's current `search` tag roles.
- The current searchable revision is maintained automatically from `posts.latest_revision_id`; title/body
  changes clear the stored embedding so the background worker re-embeds it.
- Embeddings are pluggable via `IEmbeddingGenerator` and disabled by default. Built-in providers are the
  deterministic `hashing` provider for development and `bge-onnx` (BAAI/bge-small-en-v1.5 on CPU via ONNX
  Runtime with BERT tokenization); replace the DI registration for other providers. JSON search is available
  at `GET /api/v1/search`; HTML search is at `GET /search` with a search bar in the post layout; bulk search
  is at `POST /api/v1/bulk/blog/search`. See [docs/search.md](docs/search.md) for configuration, model files,
  backfill, and extension setup.

## TODO:
- implement non-static functionality for static content (media, styling, etc)
- document the rest+json api

## Projects:
- CsSsg.Src: app code
- tools/CsSsg.AdminCli: command-line user provisioning tool
- tools/CsSsg.StaticLoader: command-line bulk static asset uploader
- tools/CsSsg.ConsoleLoader: a console loader
- tools/CsSsg.Migrations: DbUp database migration tool
- tools/CsSsg.Tooling: shared CLI configuration and bulk HTTP client
- CsSsg.Test: unit(ish) tests
