# API keys

API keys authenticate machine clients against the JSON content API. They are user-owned, inherit the owner's
current roles, and are further constrained by an opt-in permit allowlist.

## Request format

```http
GET /api/v1/media
X-Api-Key: cssg_<prefix>_<secret>
```

The token is returned only by the create endpoint. The database stores a SHA-256 hash and a non-secret display
prefix. Single-item user, role, admin, login, and API-key management routes remain JWT-only. All bulk routes
under `/api/v1/bulk/` are API-key-only: content bulk routes require their applicable content bucket permits,
while user/role bulk routes require the applicable administrative permit (`view-roles`, `admin-role-actions`,
or `user-self-writes`) and the key owner must hold `admin-users` where required.

## Permits

A permit is a rate-limit bucket name. A key may use an endpoint only when it has a matching permit. Permits are
opt-in. Only content and bulk buckets are valid key permits; user, role, admin, login, and key-management
buckets remain JWT-only. Bulk endpoints require the exact item-bucket permit: `bulk-listing` for
`POST /api/v1/bulk/blog/list` and `bulk-search` for `POST /api/v1/bulk/blog/search`. Both are in
`ApiKeyPermitCatalog.AllowedPermits`. Static assets use their own static-specific permits:
`static-uploads` for upload/upsert/update, `static-writes` for rename/delete, `view-static` for listing,
`view-static-objects` for blob fetches, and `view-static-history` for metadata/revisions. See
[../CsSsg.Src/Static/README.md](../CsSsg.Src/Static/README.md). A key holding only `view-posts` is not accepted on those routes and
must be re-scoped to the new permits; there is no legacy fallback.

| State | Result |
|---|---|
| no `api_key_permits` row | forbidden |
| `permit_mode = 'inherit'` | allowed; use the user/global bucket default |
| `permit_mode = 'limit'` | allowed; use the explicit positive limit and window |

`max_batch_size` is an optional independent cap used by bulk-operation endpoint filters. It does not change the
request rate.

The existing permission model still applies: the key's effective permission is the intersection of its permit
allowlist and the owner's current roles. Changing the owner's roles therefore changes what the key can do.

Permit bucket names are monotonically revocable. Revoking a permit records an immutable tombstone in
`api_key_permit_revocations` and deletes every existing grant for that bucket in the same database operation.
A revoked name can never be issued again: database triggers reject new `api_key_permits` rows for revoked
names, and the tombstone itself rejects `UPDATE` and `DELETE`. Issue/revoke paths serialize per permit name
with a transaction-scoped advisory lock, so a concurrent grant cannot slip in after revocation commits.
Revocation through `ApiKeyService.RevokePermitAsync` clears all API-key auth snapshots after commit; direct
out-of-band database revocation follows the same cache staleness rules as other out-of-band edits. Global
permit revocation is an operational path, not an HTTP management API, and reusing a retired bucket name
requires a new permit name.

## Management API

All JSON management routes require a JWT, not an API key.

The cookie-authenticated HTML API exposes the same management operations under `/user/api-keys` and
`/user/api-keys/{id}` using forms and CSRF protection. Users manage their own keys; holders of
`special:admin-users` may manage another user's keys with `?user=<email>` or the form's hidden
`owner_email`. See [docs/api-keys-html.md](api-keys-html.md) for the HTML flow and one-time token handling.

| Route | Purpose |
|---|---|
| `GET /api/v1/user/api-keys` | list own keys |
| `POST /api/v1/user/api-keys` | create own key |
| `GET /api/v1/user/api-keys/{id}` | get own key metadata |
| `DELETE /api/v1/user/api-keys/{id}` | revoke own key |
| `PUT /api/v1/user/api-keys/{id}/permits` | replace own permit set |
| `GET /api/v1/user/{email}/api-keys` | admin: list another user's keys |
| `POST /api/v1/user/{email}/api-keys` | admin: create another user's key |
| `DELETE /api/v1/user/{email}/api-keys/{id}` | admin: revoke another user's key |
| `PUT /api/v1/user/{email}/api-keys/{id}/permits` | admin: replace another user's permits |

Create request:

```json
{
  "name": "bulk worker",
  "expires_at": "2027-01-01T00:00:00Z",
  "permits": [
    { "permit": "media-uploads", "permit_limit": 10, "window_seconds": 60, "max_batch_size": 250 }
  ]
}
```

Users may choose content/bulk permits. A non-admin may set `permit_limit` and `window_seconds` only when the
result is stricter than the bucket default: the limit must not exceed the default limit and the window must
not be shorter than the default window. A positive `max_batch_size` is also stricter than the uncapped
default. `admin-users` may set any limit or window and may create keys for another user.

Self-service keys may include write or bulk permits. A permit does not grant roles: effective access is the
intersection of the key permit and the owner's current roles. Write/bulk permits are intentionally allowed for
self-service keys because they cannot exceed the owner's permissions.

The create response is the only response containing the plaintext token:

```json
{
  "key": {
    "id": "...",
    "name": "bulk worker",
    "prefix": "cssg_ab12cd34",
    "created_at": "...",
    "expires_at": "...",
    "revoked_at": null,
    "last_used_at": null,
    "permits": [
      { "permit": "media-uploads", "mode": "limit", "permit_limit": 10,
        "window_seconds": 60, "max_batch_size": 250 }
    ]
  },
  "token": "cssg_ab12cd34_..."
}
```

## Rate limiting

- Each key is partitioned as `apikey:<key-id>` in the `BulkWorker` tier.
- API keys do not automatically inherit the admin tier. If an admin-owned key needs a higher limit, use an
  explicit permit limit.
- `inherit` falls through to the normal bucket default.
- The bucket-wide global cap still applies.
- Limits are enforced per API key (`apikey:<key-id>`), not aggregated per owner. An aggregate per-user rate
  limit spanning all interactive (JWT/cookie) sessions and all of a user's API keys is left unimplemented.
  A user with multiple active keys can therefore use each key's per-key budget up to the bucket-wide global
  cap.
- Live counters are in memory and per instance, as with other rate-limit buckets. A multi-instance deployment
  should use a gateway or shared counter store for a cluster-wide limit.
- The unified interactive/bulk rate-limit design is in [docs/rate-limiting.md](rate-limiting.md): item permits
  are billed to each operation's applicable bucket, bulk routes use explicit per-route request budgets and
  process-wide caps before parsing, and `bulk-operations` is retired as a bucket and permit.
- Dedicated bulk read buckets have stricter defaults than `view-posts`: `bulk-listing` uses
  `120`/`600`/`3000` and `bulk-search` uses `60`/`300`/`1500` for
  `PermitLimit`/`AdminPermitLimit`/`GlobalPermitLimit` per `60s`. Single-item listing and search stay on
  `view-posts`. Existing keys need the new permits before calling those bulk routes.

## Authentication cache

- Authenticated key snapshots are cached in FusionCache for 30 seconds. The snapshot contains the key ID,
  owner, PVer, roles, permits, expiry, and last-used time.
- A cache hit avoids the key/roles/permits join. The owner's current PVer is checked through the existing user
  snapshot cache; a role change causes the key snapshot to be discarded and reloaded.
- Revocation and permit replacement invalidate the specific key entry by tag.
- User deletion or role replacement clears all API-key auth snapshots.
- Expiry is checked on every request, even on a cache hit.
- Out-of-band database edits can remain visible until the 30-second TTL expires.
- `last_used_at` is throttled to at most one database update per key per five minutes per instance, even on
  cache hits.
- Invalid tokens are not negatively cached. Authentication failures are converted to 401 after the rate
  limiter, so invalid-token floods are still limited per IP, but each distinct token still reaches PostgreSQL.
- The default cache is process-local. Revocation and permit invalidation are therefore local to the instance
  handling the management request; other instances can keep serving the old snapshot until the TTL expires.
- A shared cache does not by itself make invalidation cluster-wide: every instance's local L1 cache must also
  receive the invalidation (for example through a backplane), and invalidation must reach both cache levels.
  A shared L2 alone can leave another instance's local entry stale.
- Even with cluster-wide propagation, invalidation races with an in-flight authentication reload: a request can
  read the pre-change database row and write that snapshot back after the invalidation. The stale snapshot
  then remains visible for up to the TTL and, with a shared cache, can be observed by other instances. Role
  changes are still caught by the PVer check, but revocation and permit changes have no per-request version
  check and rely on invalidation plus TTL. Stronger guarantees need a version/epoch check or a reload on
  critical hits, at the cost of extra database or shared-store round trips.

## Security and operations

- The plaintext token is never stored or logged.
- Only the SHA-256 hash and display prefix are persisted.
- Revocation and permit changes from the API are immediate. Out-of-band changes are bounded by the cache TTL.
- `last_used_at` is updated at most once per five minutes per key; a failed update does not fail authentication.
- Deleting a user cascades to that user's keys and permits.
- Revoked permit bucket names are permanent tombstones; changing or deleting a tombstone is rejected by the
  database, and new grants for revoked names are rejected by trigger and service checks.
- Keys cannot manage other keys; JSON management routes remain JWT-only and HTML management
  routes require cookie authentication.
- `api-key-management` limits key management. Under the unified design in
  [docs/rate-limiting.md](rate-limiting.md), bulk operations bill each item to the applicable item bucket,
  `bulk-listing` and `bulk-search` are dedicated permits for blog bulk reads, and `bulk-operations` is
  retired.

## Out of scope

- Per-key role/scoping beyond the permit allowlist.
- Durable or distributed rate-limit counters.
- Background bulk jobs, per-item partial success, and job status tracking.
