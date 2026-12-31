# Static assets JSON and bulk API

Static assets are admin-content managed, revision-tracked blobs served at `/static/{name}` and
`/api/v1/static/{name}`. The JSON API accepts JWT or API keys on single-item routes; bulk routes are API-key-only.
HTML forms remain available under the HTML API flag.

## Routes

Single-item routes under `Features.JsonApi`:

| Route | Authentication / permit | Purpose |
|---|---|---|
| `GET /api/v1/static` | `view-static` + `special:admin-content` | List static assets |
| `GET /api/v1/static/{name}` | Public; `view-static-objects` for API-key callers | Fetch bytes with `?revision=N` and `If-Modified-Since` |
| `GET /api/v1/static/{name}/stats` | `view-static-history` + `admin-content` | Metadata and revision history |
| `POST /api/v1/static` | `static-uploads` + `admin-content` | Upsert upload using `Content-Disposition` filename and `Content-Type` |
| `PUT /api/v1/static/{name}` | `static-uploads` + `admin-content` | Replace existing asset; `404` when absent |
| `POST /api/v1/static/{name}/rename` | `static-writes` + `admin-content` | Rename using `{ "rename_to": "..." }`; returns `{ "slug": "..." }` |
| `DELETE /api/v1/static/{name}` | `static-writes` + `admin-content` | Delete asset and all revisions/blobs |

Bulk routes under `/api/v1/bulk/static/*` are API-key-only:

| Route | Permit | Transport |
|---|---|---|
| `POST /api/v1/bulk/static/upsert` | `static-uploads` | Multipart manifest + file parts; create or replace target slug |
| `POST /api/v1/bulk/static/update` | `static-uploads` | Multipart manifest + file parts; update existing targets only |
| `POST /api/v1/bulk/static/fetch` | `view-static-objects` | JSON request; JSON metadata or `multipart/mixed` content response |
| `POST /api/v1/bulk/static/list` | `view-static` | JSON request; admin listing |
| `POST /api/v1/bulk/static/rename` | `static-writes` | JSON request with `target.slug` and `input.rename_to` |
| `POST /api/v1/bulk/static/delete` | `static-writes` | JSON request with `target.slug` |

Bulk uploads use the shared `BulkRequest<T>` envelope in one `manifest` multipart part and one file part named by
each item `id`. Static upload items require `target.slug`; the server normalizes it with the filename slug rules.

## Upsert and rename tradeoffs

Administrators normally expect an upload to replace existing content, while a rename is expected not to silently
destroy another asset. The API keeps those operations separate:

- **Upsert overwrites by appending a new revision.** `POST /api/v1/static`, `PUT /api/v1/static/{name}` (requires
  existing), and `POST /api/v1/bulk/static/upsert` replace content with an explicit new revision. Existing history
  remains queryable through `?revision=N`.
- **Rename never overwrites.** `rename A -> B` succeeds only when `B` does not exist; it updates the slug and
  preserves `A`'s entire revision history. If `B` already exists, rename returns `409 Conflict` and both assets
  remain unchanged.
- **Overwrite is an explicit, multi-step admin choice.** After a `409`, an administrator can fetch `A`'s current
  content and upload it to `B` through upsert, then delete `A` if desired. That preserves `B`'s history and appends
  `A`'s content as a new revision of `B`. Alternatively, deleting `B` first and retrying the rename preserves
  `A`'s history but intentionally discards `B`'s history.
- **No history splicing.** Earlier alternatives considered splicing `A*` onto `B*` or rejecting rename when `A`
  had multiple revisions. Those designs required copying/renumbering revision chains, mixed timestamps in one
  history, overwrite-marker schema changes, and complex blob ownership. Keeping rename as a pure relabel and
  moving overwrite into upsert is simpler, preserves the linear immutable revision model, and makes data loss an
  explicit separate operation.
- **No UUID conflict suffix.** The static-specific slug conflict trigger was removed
  (`0029_RemoveStaticSlugConflictTrigger.sql`). Upload endpoints use explicit upsert semantics and rename returns a
  conflict instead of silently changing the requested slug with a UUID suffix.

## Concurrency and locking

Static `upsert` and `rename` serialize on per-slug PostgreSQL advisory transaction locks using the
`static_asset:<slug>` lock key. `rename` locks source and destination slugs in sorted order to avoid deadlocks.

Both operations detect a concurrent counterpart:

- A rename checks the destination after acquiring the locks and returns `409 Conflict` if another writer created
  or moved an asset to that slug first.
- An upsert snapshots whether the target existed before waiting for the lock. If the target's existence changes
  while it waits for a concurrent rename or upsert, the later operation returns `409 Conflict` rather than
  silently creating over or appending to an asset that was not present when the operation began.
- Rename also snapshots source existence before waiting; if a concurrent rename moved the source away, the later
  rename returns `409 Conflict` instead of reporting a misleading `404`.

Sequential upserts against an already existing asset continue to append revisions; the conflict path is for
concurrent existence changes, not normal replacement uploads.

## Storage and permits

The API reuses the existing S3 static instance/prefix, upload size limits (`special:big-upload`), download
streaming, upload metrics, `inflight_blobs` journal, and revision bookkeeping. Static-specific API-key permits are
`static-uploads`, `static-writes`, `view-static`, `view-static-objects`, and `view-static-history`; they are
available through the existing JSON and HTML API-key management routes without a schema migration. See
[`docs/static-loader.md`](../../docs/static-loader.md) for the command-line bulk static uploader.
