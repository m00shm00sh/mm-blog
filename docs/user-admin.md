# HTML API user administration

This document describes the HTML API admin panel for listing and searching users and their roles
([gh-98](https://github.com/m00shm00sh/mm-blog/issues/98)). It complements the existing per-user HTML
management pages and the JSON API; it does not replace or change the JSON API.

## Decision summary

- Add one new cookie-authenticated HTML route, `GET /admin/users`, gated by `Features.HtmlApi`.
- The page lists users with their email, timestamps, and roles, and supports exact role-token filtering so an
  administrator can answer "which users have this role?".
- Roles are rendered as highlighted tokens with a distinct style per namespace (`search`, `view`, `edit`,
  `edit-comment`, `special`), following the issue's request to visually separate role kinds.
- Each displayed role links to the filtered user list. The list links to the existing per-user HTML management
  pages instead of introducing duplicate role-change or delete endpoints.
- Only users with the `special:admin-users` role may access the panel. Unauthenticated requests get `401`,
  authenticated non-admins get `403`.
- Listing is not cached in the first version. Role changes and deletions are visible on the next request, and
  the existing cache-invalidation paths for role updates and user deletion are reused unchanged.
- A small composite index on `user_roles(namespace, tag, user_id)` supports role-filtered lookups. Nothing else
  in the schema changes.

## Current state and scope

The HTML API already has per-user administration under `/user`:

| Route | Access | Purpose |
|---|---|---|
| `GET /user/details?user=<email>` | self or `admin-users` | view details; admins see the role form and delete form |
| `GET /user/details/roles?user=<email>` | authenticated users | read a user's current roles |
| `GET /user/details/roles/history?user=<email>` | self or `admin-users` | read role revision history |
| `POST /user/roles` | `admin-users` | replace non-admin roles |
| `POST /user/delete` | self or `admin-users` | delete a user |

Admins can manage a user if they already know the email, but there is no way to discover users, browse their
roles, or search for users holding a role. The JSON API has the same per-target operations and likewise has no
user listing/search endpoint; this proposal only addresses the HTML panel.

Out of scope for this change: editing another user's email/password, changing `special:admin-*` roles (the
existing role replacement deliberately preserves admin roles), impersonation, password resets, inline bulk
actions on the list page, and any JSON API list/search endpoint.

## Route and query contract

The route follows the top-level HTML API convention alongside `/blog`, `/media`, and `/user`:

```text
GET /admin/users
GET /admin/users?role=view%3Apublic
GET /admin/users?role=view%3Apublic&role=edit%3Aeditors
GET /admin/users?role=edit%3Aeditors&limit=50&after=user%40example.com
```

Query parameters:

| Parameter | Rules |
|---|---|
| `role` | Optional and repeatable. Each value is a space-separated list of exact `namespace:tag` tokens, matching the existing role form/parser. Tokens are trimmed, namespaces are parsed case-insensitively, and tags are lower-cased with `RoleTokens`. Duplicate tokens are collapsed. All supplied roles must be present (logical AND). A malformed token or more than 20 distinct role tokens returns `400`. |
| `limit` | Optional positive integer, default `50`, maximum `200`. Non-integer or out-of-range values return `400`. The HTML page does not need to expose this control; it exists for paging links and tests. |
| `after` | Optional keyset cursor: the URL-encoded email of the last user on the previous page. Empty is treated as absent; values longer than 256 characters return `400`. Filtering from the form drops the cursor so a new search starts at the first page. |

Filtering uses the same normalized role representation as writes (`RoleTokens.TryParseToken`), so
`?role=View:Public` and `?role=view:public` select the same users. Matching is exact per token; there are no
wildcards or namespace-only filters. An unknown but well-formed token is a valid search that returns an empty
result, not an error.

Responses:

| Status | Condition |
|---|---|
| `200` | page rendered, including an empty result state |
| `400` | invalid role token, too many role filters, or invalid `limit`/`after` |
| `401` | no valid cookie session (cookie auth challenge is `401`, not a redirect) |
| `403` | authenticated but missing `special:admin-users` |
| `429` | rate limited by the `view-roles` bucket |

The JSON API, API-key authentication, and JWT authentication are not accepted by this route.

## Page behavior and links

The page is a read-only discovery view with links into existing management pages:

- Header/title "User administration"; a link back to the user home/profile.
- A GET filter form with a role-token input (accepts one or more space-separated tokens) and a submit button.
  Active filters render as removable chips, each removing only its own token; a "Clear filters" link returns to
  `/admin/users`. Form submission preserves other active filters but resets `after`.
- User rows/cards ordered by email ascending, showing email, created/updated timestamps, and all roles as
  highlighted tokens. Each role token on this page is a link to `/admin/users?role=<encoded-token>`, so clicking
  a role acts as "show users with this role".
- Per-user links:
  - Details: `/user/details?user=<url-encoded email>` (from here an admin can change non-admin roles and delete
    the user, using the existing CSRF-protected forms),
  - Roles: `/user/details/roles?user=<url-encoded email>`,
  - Role history: `/user/details/roles/history?user=<url-encoded email>`.
- A "Next" link when more users exist, carrying the current `role` filters and `limit` plus `after` set to the
  last shown email. There is no total-count query.
- Empty states distinguish "no users match the current role filter" from an empty listing, with a link to clear
  filters.

A conditional "Admin users" link/button is added to the existing `/user` home page for callers with
`admin-users`. The link is hidden for everyone else, and the route still enforces the permission server-side.
Admin-facing existing role/history pages may also link back to the filtered list; non-admin viewers never see
those admin links.

## Usage visibility

Storage usage is computed from revision rows on demand and exposed under the existing self-or-admin
access rule:

- `GET /user`, `GET /user/details`, and `GET /user/details?user=<email>` show owned article and media
  counts plus summed storage across all revisions. Admins (`special:admin-users`) may pass `user`; other
  users receive `403` when targeting another account.
- `GET /admin/users` shows the same usage on each listed user entry.
- `GET /api/v1/user` includes the authenticated user\'s `usage` in `UserDetails`.
- `GET /api/v1/user/{email}/usage` returns `UserUsage` for the authenticated user or, for admins, any
  user. It is JWT-only and missing users return `404` for admins; unauthorized targets return `403`.
- Article usage reports both character count and UTF-8 byte count; media usage is byte-counted.

## Role highlighting

Role display is centralized in a shared Razor view model and partial so the list, details, current-roles, and
role-history pages render the same tokens consistently.

Each token remains a single text node containing the exact existing token, for example `view:public`, wrapped in
markup with namespace metadata:

```html
<span class="role-token role-token--view" data-role-namespace="view">view:public</span>
```

On the admin list, the wrapper is an anchor with the same classes added to the filter link.

Namespace-to-style mapping:

| Namespace token | CSS modifier | Notes |
|---|---|---|
| `search` | `role-token--search` | search grants |
| `view` | `role-token--view` | read grants |
| `edit` | `role-token--edit` | write grants |
| `edit-comment` | `role-token--edit-comment` | comment-edit grants, visually related to but distinct from `edit` |
| `special` | `role-token--special` | special grants, including admin roles |

`public/index.css` defines a baseline token style and one highlight color/border treatment per namespace. The
namespace text is always present in the token itself, and the admin page includes a compact legend, so the
distinction does not rely on color alone. Existing role tokens remain readable in text/plain contexts.

The editable role field on the details page stays a plain textarea with its existing space-separated syntax;
only read-only role renderings use the highlighted partial. Role history added/deleted lists use the same
highlighted tokens (with their existing add/delete context) rather than introducing a new syntax.

## Authorization, CSRF, caching, and limits

- The route is registered inside `AddUserHtmlRoutes`, so it exists only when `Features.HtmlApi` is enabled.
- Use cookie authentication and check `auth.HasAdminUsersPermission()` before querying the database. Return
  `Forbid()` for authenticated users without the role. Cookie authentication's existing `PVer` validation
  already invalidates sessions after role changes.
- GET has no antiforgery requirement. All mutations remain on the existing POST routes, which continue to use
  their existing antiforgery fields/middleware and `UserCacheInvalidation` calls.
- Reuse the existing `view-roles` rate-limit bucket for `/admin/users`. It already gives `admin-users` holders
  the elevated admin limit (`AdminPermitLimit`) and keeps the batch/global limits consistent with role reads.
  Existing role-change/delete routes keep `admin-role-actions` and `user-self-writes`.
- Do not cache the listing initially. It avoids adding cache tags/invalidation to the user role/delete paths
  and ensures permission changes are immediately reflected; the query is bounded by `limit` and backed by an
  index.
- The query uses `AsNoTracking()` and projects only email, timestamps, and roles. Password hashes (`PassV2`),
  auth versions, and API-key data are never selected or rendered.
- Log `actor uid`, number of role filters, returned count, and whether another page exists; do not log filter
  role tags or user emails in the new log message. Wrap the repository query in a safe
  `RepositoryOperation.Start("repo.user.admin_list", "select")` span consistent with existing repository
  operations. No new metric/tag is needed.

## Repository and view shape

Add a repository query under `CsSsg.Src/User` (for example in `RepositoryExtensions.cs` or a new
`RepositoryExtensions.Admin.cs` partial):

```csharp
public Task<(IReadOnlyList<UserEntry> Users, bool HasMore)> ListUsersAsync(
    IReadOnlyCollection<Role> requiredRoles,
    string? afterEmail,
    int limit,
    CancellationToken token)
```

Behavior:

- Start from `ctx.Users.AsNoTracking()`.
- For each required role, add an `Any` predicate on `u.Tags` matching normalized namespace and tag, giving AND
  semantics across roles.
- Apply the keyset predicate for `afterEmail` when present, order by email ascending, and fetch `limit + 1`
  rows to compute `HasMore`. Keep the cursor comparison database-translatable and cover it with a Postgres
  integration test.
- Project to `UserEntry` (or an equivalent list DTO) with roles materialized from `u.Tags`, ordered by role
  namespace and tag for stable rendering.
- Parse/validate query tokens with a small `RoleTokens` helper returning either a normalized deduplicated role
  list or an error message; do not duplicate role syntax parsing in the route.

Add a migration (for example `0022_AddUserRoleLookupIndex.sql`, using the next free number) and the matching
`HasIndex` metadata in `AppDbContext.Users.cs`:

```sql
CREATE INDEX userrole_ns_tag_uid ON user_roles (namespace, tag, user_id);
```

The existing unique `(user_id, namespace, tag)` index and `userrole_uid` index are optimized for looking up one
user's roles, not for role-to-users filtering. The unique `users_email_key` already supports email ordering and
keyset paging.

## Implementation map

| Area | Proposed change |
|---|---|
| Constants/routing | `User/RoutingConstants.cs`: add `ADMIN_USERS_ENDPOINT = "/admin/users"`. `User/RoutingImpl.HtmlApi.cs`: register the GET route with cookie auth and `view-roles` limiting, validate filters, enforce `admin-users`, render the slice. |
| Repository/models | `User/Models.cs` / `User/RepositoryExtensions*.cs`: role filter parsing and the list/search projection; new index migration and EF metadata. |
| View models | New admin-users page/list/role-chip records under `Slices/ViewModels/User/`; extend `UserHome` with an optional admin link. |
| Razor slices | New `Slices/User/AdminUsersView.cshtml` and shared `_RoleTokens.cshtml` partial; update `UpdateDetailsView.cshtml`, `UserRolesView.cshtml`, `UserRoleHistoryView.cshtml`, and `UserHomeView.cshtml` to use the shared role rendering and conditional admin link. |
| Styling | `public/index.css`: `.role-token` baseline and per-namespace highlight modifiers. |
| Logging | `User/RoutingImpl.cs`: safe admin-list log message; no role tags or emails. |
| Tests | New HTML API tests under `CsSsg.Test.HtmlApi/User/` (for example `ApiTests_AdminUsers.cs`); existing user role/details tests remain green after the token markup refactor. |
| Docs | Link this design from `README.md`; no JSON API/OpenAPI document change. |

## Test plan

Use unique synthetic role tags per test (for example `view:search-<guid>`) because the integration test database
is shared and every user has default `view:public` roles. Cover:

1. `/admin/users` returns `401` without a cookie and `403` for an authenticated user without `admin-users`.
2. An admin sees their own and another user's email, timestamps, and roles; the page includes highlight classes
   and namespace metadata for multiple role kinds (`view`, `edit`, `special`, etc.) and does not expose hashes.
3. Filtering by a unique role includes holders and excludes non-holders; multiple `role` values require all
   roles; duplicate/case-varied tokens normalize; an unknown well-formed role yields an empty state.
4. Clicking/rendering a role filter link produces the expected encoded `/admin/users?role=...` URL; removing a
   filter preserves the remaining role filters; clearing returns to `/admin/users`.
5. Malformed role tokens, over-limit filter counts, invalid `limit`, and overlong `after` return `400`.
6. Keyset paging with `limit` and `after` returns every matching user once in email order and exposes a working
   next link; the next link preserves role filters.
7. The `/user` home page shows the admin link for an `admin-users` holder and hides it for a normal user.
8. Follow the list links to the existing details/roles/history pages, change roles as admin, and confirm the
   list reflects the updated roles and pattern highlighting on existing views; delete a user and confirm the
   list no longer shows them and their old session is invalidated.
9. Existing role/details/history HTML tests still pass, proving the highlighted-token markup keeps the literal
   role text (`view:public`, etc.) and existing form behavior intact.
10. A Postgres-backed test for the role-filter/paging query confirms translation (no client-side evaluation) and
    uses the role lookup index in the query plan where practical.

## Suggested implementation order

1. Repository query, role-filter parsing, migration/index, and query tests.
2. `GET /admin/users` route, view models, Razor slice, navigation link, and route tests.
3. Shared role-token partial/highlight styling and migration of existing role views, with regression tests.
4. README/doc link and final acceptance pass (`dotnet test` and `./inspect-code.sh`).

## Acceptance criteria

- An `admin-users` holder can open `/admin/users`, browse users and their roles, filter by one or more exact
  role tokens, follow role links to filter, page through results, and reach the existing HTML details, role
  history, role replacement, and delete workflows.
- Non-admins cannot access the panel (`403`) or see the admin navigation link; anonymous requests get `401`.
- Role namespaces are visually distinguished by highlight styles across read-only role renderings, with the
  literal token and namespace text still present.
- Invalid filters fail with `400`; listing changes are immediately visible after role updates/deletions; no
  password or API-key fields are queried/rendered/logged.
- The feature is limited to `Features.HtmlApi`, leaves JSON API behavior unchanged, and has integration coverage
  for authorization, filtering, paging, highlights, navigation, and management links.
