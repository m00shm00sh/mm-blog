# Blob storage

Media and static asset blobs are stored through an S3-compatible object store using `S3StorageHandler`.
The old PostgreSQL `media_blobs` store (`DbStorageHandler` / `dbmediastorage`) is deprecated but remains
available for legacy reads, garbage collection, and background migration.

## Configuration

Enable the storage handler with the `s3storage` feature flag, for example:

```json
{
  "Features": "htmlapi,jsonapi,s3storage",
  "S3": {
    "Bucket": "media",
    "Region": "us-east-1"
  }
}
```

Options under `S3`:

| Option | Description |
| --- | --- |
| `Bucket` | Required bucket name. Part of the durable label mapping. |
| `Region` | AWS region. Set exactly one of `Region` or `ServiceUrl`; use `Region` for actual AWS S3. Part of the durable label mapping. |
| `ServiceUrl` (alias `Endpoint`) | Custom S3-compatible endpoint. Set exactly one of `Region` or `ServiceUrl`; Garage and testing mocks use `ServiceUrl`. Part of the durable label mapping. |
| `AccessKey` / `SecretKey` (aliases `AccessKeyId` / `SecretAccessKey`) | Optional explicit credentials. Set both together; when omitted the AWS SDK default credential chain is used. |
| `SessionToken` | Optional token for temporary credentials. |
| `Prefix` | Object-key prefix inside the bucket. Defaults to `media`; set `""` for bucket root. Stored with the label. |
| `DefaultInstance` | Label used for new media saves and for legacy unlabeled locations. |
| `StaticInstance` | Label used for static asset saves. Defaults to `static`; configure it as an instance with prefix `static`. |
| `Instances` | Optional map of named instances keyed by label; each entry accepts all of the options above. |

Stored locations encode the instance label and blob UUID as `s3:<label>:<uuid>` (legacy
`s3:<uuid>` locations remain readable through `DefaultInstance`). The object key is `<prefix>/<uuid>`, where
`Prefix` defaults to `media` (for example `media/01a2...`).
The label is backed by a row in the `s3_labels` table (primary key `label VARCHAR(64)`) with columns
`region` (nullable), `bucket` (required), `service_url` (nullable), and `prefix` (required, default `media`).
A database check constraint requires exactly one of `region` or `service_url` to be non-null:

- Actual AWS S3 instances use `(region, bucket, prefix)`.
- Garage, testing mocks, and other S3-compatible endpoints use `(service_url, bucket, prefix)`.

Credentials (`AccessKey`, `SecretKey`, `SessionToken`, or the AWS default chain) remain configuration/secrets-only
and are never stored in the database.

Path-style addressing is derived in code rather than configured: a label with a `service_url` uses path-style
addressing, while a label using `region` uses standard virtual-hosted-style AWS endpoints.

Configured labels are inserted into `s3_labels` at startup and on save if missing. `s3_labels` rows are immutable
(database updates are rejected by a trigger), so an existing label keeps its original region/service URL, bucket, and prefix
mapping; changing those values in configuration does not repoint it—register a new label instead.

Multiple bucket/region instances can share top-level connection defaults:

```json
{
  "Features": "htmlapi,jsonapi,s3storage",
  "S3": {
    "DefaultInstance": "media",
    "StaticInstance": "static",
    "ServiceUrl": "http://127.0.0.1:3900",
    "AccessKey": "GK...",
    "SecretKey": "...",
    "Instances": {
      "media": { "Bucket": "storage", "Prefix": "media" },
      "static": { "Bucket": "storage", "Prefix": "static" },
      "archive": { "Bucket": "media-archive", "Prefix": "media" }
    }
  }
}
```

`BlobStoreRequest.InstanceLabel` selects a non-default instance for a specific save; callers that omit it use
`DefaultInstance`.

## Migrating legacy `media_blobs`

`MediaBlobMigrationWorker` copies every revision whose location starts with `dbmediastorage:` to the configured
S3 backend, repoints the revision location transactionally, and deletes the old database blob (or leaves the
pending-delete journal entry for the garbage collector if cleanup fails). It is idempotent and safe to restart.

During a rolling migration, enable both handlers:

```json
{
  "Features": "htmlapi,jsonapi,s3storage,dbmediastorage",
  "MediaBlobMigration": {
    "Enabled": true,
    "Interval": "00:01:00",
    "BatchSize": 100
  }
}
```

`S3StorageHandler` is registered first, so new uploads go to S3 while legacy `dbmediastorage:` locations remain
readable until they are migrated. Keep `dbmediastorage` enabled until the migration and any pending deletes have
drained; after that it can be removed from `Features`.

`StorageBlobGc` remains responsible for abandoned writes and orphaned blobs across both handlers.

Migration exposes `csssg.media.migration.sweeps`, `csssg.media.migration.migrated_blobs`,
`csssg.media.migration.failed_blobs`, and `csssg.media.migration.failures` metrics plus
`media.migration.sweep` / `repo.media.migration.sweep` spans for monitoring background progress and failures.

## Local development with Garage

[Garage](https://garagehq.deuxfleurs.fr/) is a lightweight self-hosted S3-compatible server that works well for
local development and CI. This section is local setup guidance only; production deployments can point the same
`S3` options at AWS S3 or another S3-compatible service.

To automate the setup below from the repository root, run `./setup-garage.sh`. It creates `garage.toml` with
random secrets if missing, starts the Garage container, initializes the layout, creates the `media-key` key and
`media` bucket, and prints the ready-to-use S3 configuration. Container/config/volume names, key/bucket names,
and host ports can be overridden with `GARAGE_CONTAINER`, `GARAGE_CONFIG`, `GARAGE_VOLUME`, `GARAGE_IMAGE`,
`GARAGE_KEY_NAME`, `GARAGE_BUCKET`, `GARAGE_S3_PORT`, `GARAGE_RPC_PORT`, and `GARAGE_ADMIN_PORT`.

Create a local `garage.toml` (replace the secrets with random hex values):

```toml
metadata_dir = "/var/lib/garage/meta"
data_dir = "/var/lib/garage/data"
db_engine = "sqlite"
replication_factor = 1
rpc_bind_addr = "0.0.0.0:3901"
rpc_public_addr = "127.0.0.1:3901"
rpc_secret = "<64-char-hex-secret>"

[s3_api]
s3_region = "us-east-1"
api_bind_addr = "0.0.0.0:3900"
root_domain = ".s3.garage.localhost"

[admin]
api_bind_addr = "0.0.0.0:3903"
admin_token = "<admin-token>"
```

Start Garage:

```bash
docker run -d --name garage \
  -p 3900:3900 -p 3901:3901 -p 3903:3903 \
  -v "$PWD/garage.toml:/etc/garage.toml:ro" \
  -v garage-data:/var/lib/garage \
  dxflrs/garage:v2.1.0
```

Initialize the single-node layout, create a key, and create/authorize the bucket:

```bash
docker exec garage /garage node id -q
# Use the first 16 hex characters of the printed node id as <node-id-prefix>:
docker exec garage /garage layout assign -z dc1 -c 1G <node-id-prefix>
docker exec garage /garage layout apply --version 1
docker exec garage /garage key create media-key
docker exec garage /garage key info --show-secret media-key
docker exec garage /garage bucket create media
docker exec garage /garage bucket allow --read --write --owner media --key media-key
```

Copy the key id and secret from `key info --show-secret` into the application configuration, for example in a
local, untracked `appsettings.Development.json` or environment variables:

```json
{
  "Features": "htmlapi,jsonapi,s3storage",
  "S3": {
    "Bucket": "media",
    "ServiceUrl": "http://127.0.0.1:3900",
    "AccessKey": "GK...",
    "SecretKey": "..."
  }
}
```

The settings also map to environment variables such as `S3__Bucket`, `S3__ServiceUrl`, `S3__Region`,
`S3__AccessKey`, and `S3__SecretKey`.

During migration, local Garage and test mocks use `service_url` because they are not AWS regional endpoints;
real AWS S3 deployments use `region`.
