# Unified rate limiting middleware

This document records the design for a bulk-friendly rate limiter that unifies interactive requests (one
request = one item permit) and bulk requests (N items, with M <= N admitted and retry-after for the rest).
The design assumes a single in-memory application instance; distributed counters remain out of scope.

## Decision summary

- Every request is billed to the **applicable item bucket** of the operation, not to a special bulk bucket.
  A bulk media upload consumes N permits of `media-uploads`, exactly like N interactive media uploads.
- Content and user/role bulk routes are API-key-only; interactive/JWT callers cannot use them. User/role bulk
  routes bill to administrative item buckets and require the applicable API-key permit plus the owner's
  current administrative roles.
- Interactive requests reserve `(itemBucket, subject, 1)`. Bulk requests reserve
  `(itemBucket, subject, N)` after authentication, permit checks, envelope/manifest validation, and batch-cap
  validation.
- Static assets use dedicated item buckets `static-uploads`, `static-writes`, `view-static`,
  `view-static-objects`, and `view-static-history`. Static uploads consume `static-uploads` per item and
  expose the matching API-key permits.
- Bulk blog listing and bulk search use dedicated item buckets `bulk-listing` and `bulk-search` instead of
  sharing `view-posts` with single-item routes. Both require the matching API-key permit; existing keys
  holding only `view-posts` must be re-scoped (hard cut, no fallback permit). Defaults per `60s` are:

  | Bucket | PermitLimit | AdminPermitLimit | GlobalPermitLimit |
  |---|---|---|---|
  | `bulk-listing` | 120 | 600 | 3000 |
  | `bulk-search` | 60 | 300 | 1500 |

  Each route preserves its existing route-level request budget (`10` requests / `300` global / `60s`) and
  processes `POST /api/v1/bulk/blog/list` and `POST /api/v1/bulk/blog/search` independently.
- The `bulk-operations` bucket and API-key permit are retired. Bulk routes instead use a **route-based coarse
  limiter** before the body is parsed. It is not a permit bucket and has no API-key permission role.
- Bulk route admission uses an **explicit per-route request budget** keyed by route template + subject, with
  the same tier for every authenticated subject, plus an explicit **process-wide cap per route**. It runs
  immediately after authentication and before permit lookup or body parsing. The one request permit is
  consumed on admission and never refunded.
- API-key permit checks use the route's single declared item bucket and run before parsing. Mixed-bucket bulk
  routes are out of scope.
- A well-formed batch returns `200` even when some or all items are rejected for rate limiting. `M < N`
  responses include a top-level `Retry-After` header and per-item `retry_after_seconds` values; the error code
  is `rate_limited`. `M = 0` on a bulk item grant still returns `200` with every item rejected; interactive
  requests (`N = 1`) return a normal whole-request `429`.
- Admitted items are consumed when processing starts. Failed, forbidden, conflicting, or cancelled items that
  started processing remain charged. When a bulk request aborts, only never-started items are released. A
  release is ignored if the fixed window has already rolled. Interactive permits are not released on abort.
- Fixed windows use the simplest model: lazy reset with a small sweep of stale subject entries. Configuration
  changes apply to existing counters at their next window reset.
- Streaming and long-lived incremental bulk grants are deferred to issue #108.

## Admission flow

### Interactive route

1. Authenticate the caller (API key snapshot or JWT).
2. Check the route's item-bucket permit/authorization.
3. Reserve one item permit: `TryGrant(itemBucket, subject, 1)`.
4. On rejection (`M = 0`) return whole-request `429` with `Retry-After`; otherwise run the endpoint.
5. An interactive permit is never released on abort.

### Bulk route (Option A)

1. Authenticate the caller.
2. **Route admission:** reserve one request permit from the route's explicit
   `(routeTemplate, subject)` budget and process-wide route cap. On rejection return whole-request `429` before
   reading the body. This permit is never refunded, including for malformed bodies, `413`, or abort.
3. **Item-bucket permit check:** verify an API key carries the permit for the route's declared item bucket.
   This uses the same item bucket metadata as the item grant; `bulk-operations` is not involved.
4. **Parse and validate:** parse the envelope or multipart manifest, validate item shape and uniqueness, and
   enforce `min(server batch cap, API key max_batch_size)`. Over-cap returns `413` before item admission.
5. **Item admission:** reserve `(itemBucket, subject, N)`. It is atomic with the item bucket's global cap and
   returns `M` granted items plus `Retry-After` when `M < N`.
6. **Execute:** process the first `M` items in request order. Results for the remaining `N - M` items are
   `429`/`rate_limited` entries with `retry_after_seconds`; the envelope still returns `200`. Callers retry
   only the rejected entries using the request item's index/id and unique target.
7. **Release on abort:** if the request aborts after starting `k < M` items, release the `M - k` never-started
   items for the bucket counters only if the counters are still in the same window generation.

## Gate API and state

The limiter is a small process-local component with no HTTP knowledge:

```csharp
internal readonly record struct RateLimitRequest(
    string Bucket,
    string SubjectKey,
    int Requested,
    int SubjectLimit,
    int GlobalLimit,
    TimeSpan Window);

internal readonly record struct RateLimitGrant(
    int Requested,
    int Granted,
    TimeSpan? RetryAfter)
{
    public bool FullyGranted => Granted == Requested;
    public int NotGranted => Requested - Granted;
}

internal interface IRateLimitGate
{
    RateLimitGrant TryGrant(RateLimitRequest request);
}
```

Implementation requirements:

- Guard both the subject counter and bucket-wide global counter with one process-local lock so a reservation is
  atomic: `M = min(N, subjectRemaining, globalRemaining)`.
- Deduct only `M`. Compute `RetryAfter` from the reset time of every exhausted counter (the maximum when both
  are exhausted), rounded up to whole seconds.
- Use injectable `TimeProvider`; fixed windows reset lazily on access. Sweep stale subject entries
  periodically.
- Route admission uses the same primitive (or an equivalent route-scoped reservation) with explicit
  `(routeTemplate, subject)` budget and explicit per-route process-wide cap. All authenticated subjects use the
  same route tier.
- Effective item subject limits come from the existing `IRateLimitSubjectResolver` and
  `IRateLimitLimitOverrides`: API keys partition as `apikey:<key-id>` and `admin`/JWT/standard tiers keep their
  current behavior. Bucket-wide global caps remain from bucket configuration, not permit overrides.
- Bulk item grants carry the window generation/window start; refunds clamp only within the originating window
  and are dropped after rollover.

## Middleware and endpoint integration

- Endpoint metadata declares a route's item bucket (one bucket per route). Interactive endpoints use their
  existing bucket as the item bucket.
- A custom admission middleware replaces the one-per-request `UseRateLimiter` acquisition: interactive
  endpoints reserve one item permit pre-body; bulk endpoints declare a deferred item grant so the middleware
  only performs the coarse route admission before parsing.
- A bulk endpoint filter runs after binding/validation and performs the item grant, ensures handlers cannot
  process more than `M` items, and turns skipped items into `rate_limited` result entries. Centralizing consume
  and refund in one bulk executor/filter keeps abort accounting consistent.
- The permitted item bucket is checked before body parsing using route metadata, so an API key without the
  applicable permit gets `403` without parsing work.
- Malformed, over-cap, or aborted bulk requests still consume their route admission permit, so parsing cannot
  bypass the route limiter.

## Response details

- Batch results use per-item `status: 429`, `error.code: "rate_limited"`, `retry_after_seconds`, `index`, and
  optional `id`; the caller already holds the target slug/identity from the request item.
- `summary.succeeded` counts `2xx` results; `summary.failed` counts rejected/failed results.
- When `0 < M < N`, process the first `M` items and include rejected entries for the rest. When `M = 0` on a
  bulk item grant, return `200` with all items rejected. Include top-level `Retry-After` whenever `M < N`.
- Interactive `M = 0` uses the existing whole-request `429` problem response.

## Observability contract

Use labels such as `bucket`, route template, `stage`, and `outcome`; never subject IDs or token prefixes.

| Situation | HTTP outcome | Metric contract |
|---|---|---|
| Route limiter rejects | `429` before parse | `rate_limit_rejections{stage="route",route=...}` |
| Key lacks item permit | `403` before parse | permit denial metric; no item charge |
| Batch exceeds cap | `413` before item grant | `rate_limit_batch_rejections{reason="cap"}` |
| Partial item grant (`M < N`) | `200`, M processed, rest `rate_limited` | requested/granted/skipped items per bucket |
| Empty item grant (`M = 0`) | `200`, all items rejected | requested/granted/skipped + all-rejected batch |
| Item fails after admission | per-item error in `200` | `bulk_item_outcomes{outcome=...}`; no refund |
| Abort with unstarted items | request aborted | `rate_limit_items_released{bucket=...}`; consumed stays charged |
| Refund after window rollover | refund dropped | `rate_limit_released_stale_window{bucket=...}` |
| Interactive rejection | `429` | `rate_limit_rejections{stage="item",bucket=...}` |

## Retiring `bulk-operations`

`bulk-operations` is retired from bucket configuration, `RateLimitBuckets.All`, `AllowedPermits`, API-key
permit surfaces, and docs. The name remains in source only as a poison constant: it is absent from the
registered buckets/defaults, `RateLimitOptions.For` throws for it, and the permit catalog rejects it, so any
inadvertent use fails tests. Existing keys with that permit are owner-driven to re-scope to the applicable
item buckets; no API keys are currently provisioned, so no compatibility shim is required.

## Out of scope

- Distributed/shared counters and multi-instance guarantees (counters remain per instance).
- Aggregate per-user limits spanning interactive sessions and all API keys.
- Mixed-bucket bulk requests; each route maps to one item bucket.
- Streaming/long-lived incremental grants (#108).
- Background bulk jobs and per-item partial success beyond the response envelope above.
