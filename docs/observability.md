# Observability operations

## Endpoints and headers

- `/metrics` is enabled by default in Development.
- Outside Development, `/metrics` is disabled unless `Observability:Prometheus:Enabled=true`.
- Production scraping requires `Observability:Prometheus:AllowedNetworks` CIDRs. Requests outside the
  allowlist get an empty `404`, not an auth challenge.
- The resolved connection IP is checked. `X-Forwarded-For` is not trusted by default; configure
  ASP.NET Core forwarded headers with known proxies at the reverse proxy if the app is not directly exposed.
- Responses include `X-Trace-Id` and `X-Request-Id`. Incoming W3C `traceparent` is honored.

## Configuration

```json
"Observability": {
  "Enabled": true,
  "ServiceName": "CsSsg",
  "Prometheus": {
    "Enabled": true,
    "Path": "/metrics",
    "AllowedNetworks": [ "10.0.0.0/8", "2001:db8::/32" ]
  },
  "Tracing": {
    "SampleRatio": 1.0,
    "TraceIdHeaderName": "X-Trace-Id",
    "ExposeRequestIdHeader": true,
    "RequestIdHeaderName": "X-Request-Id"
  },
  "Otlp": {
    "Enabled": false,
    "Endpoint": "https://collector.example:4318",
    "Protocol": "http/protobuf",
    "Headers": {
      "Authorization": "Bearer <token>"
    },
    "TimeoutMilliseconds": 10000
  }
}
```

OTLP supports `grpc`, `http`, and `http/protobuf`. TLS is selected by the endpoint scheme: use `https://`
for TLS and `http://` for plaintext. OTLP is disabled by default; local startup and tests never require a
collector. Logs are not exported over OTLP; existing logs are correlated with trace IDs.

## Metrics

| Metric | Type | Tags |
|---|---|---|
| `csssg.content.operations` | counter | `content.type`, `operation`, `result` |
| `csssg.content.operation.duration` | histogram (s) | `content.type`, `operation`, `result` |
| `csssg.auth.attempts` | counter | `auth.action`, `result` |
| `csssg.rate_limit.rejections` | counter | `bucket` |
| `csssg.media.uploads` | counter | `operation`, `result` |
| `csssg.media.upload.bytes` | histogram (By) | `operation`, `result` |
| `csssg.static.uploads` | counter | `operation`, `result` |
| `csssg.static.upload.bytes` | histogram (By) | `operation`, `result` |
| `csssg.storage.gc.sweeps` | counter | none |
| `csssg.storage.gc.deleted_blobs` | counter | none |
| `csssg.storage.gc.failures` | counter | none |
| `csssg.media.migration.sweeps` | counter | none |
| `csssg.media.migration.migrated_blobs` | counter | none |
| `csssg.media.migration.failed_blobs` | counter | none |
| `csssg.media.migration.failures` | counter | none |

Cardinality budgets:

| Metric | Maximum series |
|---|---|
| `csssg.content.operations` | 200 |
| `csssg.content.operation.duration` | 200 |
| `csssg.auth.attempts` | 16 |
| `csssg.rate_limit.rejections` | 24 |
| `csssg.media.uploads` | 16 |
| `csssg.media.upload.bytes` | 16 |
| `csssg.static.uploads` | 16 |
| `csssg.static.upload.bytes` | 16 |
| `csssg.storage.gc.*` | 1 each |
| `csssg.media.migration.*` | 1 each |

Allowed tag values:

- `content.type`: `post`, `media`, `static`, `comment`
- `operation`: content operation name (`read`, `list`, `create`, `update`, `delete`, `rename`, `tags`,
  `author`, `history`, `redact`) or media upload operation (`create`, `edit`)
- `result`: `success`, `not_found`, `forbidden`, `conflict`, `bad_request`, `error`, `failure`,
  `locked_out`, `invalid`
- `auth.action`: `login`, `signup`, `signout`, `api_key`
- `bucket`: configured rate-limit bucket name or `unmatched`

## Redaction rules

Custom spans and metrics may only use the attributes and tags in
`CsSsg.Src/Observability/TelemetryAllowlist.cs`. Never add:

- SQL text, `db.statement`, query text, parameters, or `PostgresException` details
- request headers, query strings, or raw URLs
- emails, user IDs, slugs, filenames, storage URIs, roles, or content/comment text

`TelemetryRedactionTests` fails if a custom span attribute or metric tag is outside the allowlist, if a DB
span records exception details, or if a metric exceeds its cardinality budget. Database spans only carry
stable operation names, `db.operation.name`, result classification, command count, and compile/exec durations.

## Runbook

1. Verify a local scrape:
   ```bash
   curl -i http://127.0.0.1:8888/metrics
   ```
2. Verify trace propagation and correlation headers:
   ```bash
   curl -i \
     -H 'traceparent: 00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01' \
     http://127.0.0.1:8888/
   ```
3. In production, check that the monitoring source IP is inside `AllowedNetworks` and that a public client
   receives `404` with an empty body.
4. If metrics are missing, check `Observability:Enabled`, `Prometheus:Enabled`, the endpoint path, and whether
   the app is behind a proxy that rewrites the client IP.
5. If OTLP exports fail, verify the endpoint scheme, protocol, headers, and collector reachability. Exporter
   failures are background failures and do not take the application down.

## Access and retention

- Keep `/metrics` and trace backends internal or behind authenticated access.
- Restrict trace/log read access to operators who need it.
- Set retention according to incident-response and privacy requirements; traces contain operation timings and
  route/status metadata even when no identifiers are attached.
- Review third-party exporter contracts, data residency, and retention before enabling OTLP.
