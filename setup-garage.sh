#!/usr/bin/env bash
# Start and initialize a local Garage S3-compatible server for media storage.
# Usage: ./setup-garage.sh
# Override defaults with GARAGE_* environment variables (see below).
set -euo pipefail

container_name="${GARAGE_CONTAINER:-garage}"
config_path="${GARAGE_CONFIG:-$PWD/garage.toml}"
volume_name="${GARAGE_VOLUME:-garage-data}"
image="${GARAGE_IMAGE:-dxflrs/garage:v2.1.0}"
key_name="${GARAGE_KEY_NAME:-media-key}"
bucket_name="${GARAGE_BUCKET:-media}"
s3_port="${GARAGE_S3_PORT:-3900}"
rpc_port="${GARAGE_RPC_PORT:-3901}"
admin_port="${GARAGE_ADMIN_PORT:-3903}"

if ! command -v docker >/dev/null 2>&1; then
    echo "setup-garage: docker is required" >&2
    exit 1
fi

generate_hex() {
    local bytes="$1"
    if command -v openssl >/dev/null 2>&1; then
        openssl rand -hex "$bytes"
    else
        od -An -N"$bytes" -tx1 /dev/urandom | tr -d ' \n'
    fi
}

if [[ ! -f "$config_path" ]]; then
    mkdir -p "$(dirname "$config_path")"
    config_path="$(cd "$(dirname "$config_path")" && pwd)/$(basename "$config_path")"
    rpc_secret="$(generate_hex 32)"
    admin_token="$(generate_hex 16)"
    (
        umask 077
        cat >"$config_path" <<EOF
metadata_dir = "/var/lib/garage/meta"
data_dir = "/var/lib/garage/data"
db_engine = "sqlite"
replication_factor = 1
rpc_bind_addr = "0.0.0.0:${rpc_port}"
rpc_public_addr = "127.0.0.1:${rpc_port}"
rpc_secret = "${rpc_secret}"

[s3_api]
s3_region = "us-east-1"
api_bind_addr = "0.0.0.0:3900"
root_domain = ".s3.garage.localhost"

[admin]
api_bind_addr = "0.0.0.0:3903"
admin_token = "${admin_token}"
EOF
    )
    echo "Created Garage config at $config_path"
else
    config_path="$(cd "$(dirname "$config_path")" && pwd)/$(basename "$config_path")"
    echo "Using existing Garage config at $config_path"
fi

if docker container inspect "$container_name" >/dev/null 2>&1; then
    if [[ "$(docker container inspect -f '{{.State.Running}}' "$container_name")" == "true" ]]; then
        echo "Container '$container_name' is already running"
    else
        echo "Starting existing container '$container_name'"
        docker start "$container_name" >/dev/null
    fi
else
    echo "Creating container '$container_name'"
    docker run -d \
        --name "$container_name" \
        -p "${s3_port}:3900" \
        -p "${rpc_port}:${rpc_port}" \
        -p "${admin_port}:3903" \
        -v "${config_path}:/etc/garage.toml:ro" \
        -v "${volume_name}:/var/lib/garage" \
        "$image" >/dev/null
fi

garage_exec() {
    docker exec "$container_name" /garage "$@" 2>/dev/null
}

echo "Waiting for Garage to become ready..."
ready=false
for _ in $(seq 1 30); do
    if garage_exec node id -q >/dev/null 2>&1; then
        ready=true
        break
    fi
    sleep 1
done
if [[ "$ready" != "true" ]]; then
    echo "setup-garage: Garage did not become ready in time" >&2
    docker logs "$container_name" >&2 || true
    exit 1
fi

node_id="$(garage_exec node id -q 2>/dev/null | head -n 1 | tr -d ' \r\n@' | cut -c1-16)"
if [[ ${#node_id} -lt 16 ]]; then
    echo "setup-garage: could not determine Garage node id (got '$node_id')" >&2
    exit 1
fi

status="$(garage_exec status 2>/dev/null || true)"
if grep -q "NO ROLE ASSIGNED" <<<"$status"; then
    echo "Initializing single-node layout for $node_id"
    garage_exec layout assign -z dc1 -c 1G "$node_id" >/dev/null
    garage_exec layout apply --version 1 >/dev/null
fi

if ! garage_exec key info "$key_name" >/dev/null 2>&1; then
    echo "Creating access key '$key_name'"
    garage_exec key create "$key_name" >/dev/null
fi

if ! garage_exec bucket info "$bucket_name" >/dev/null 2>&1; then
    echo "Creating bucket '$bucket_name'"
    garage_exec bucket create "$bucket_name" >/dev/null
fi

garage_exec bucket allow --read --write --owner "$bucket_name" --key "$key_name" >/dev/null

key_info="$(garage_exec key info --show-secret "$key_name" 2>/dev/null | sed -E $'s/\x1B\\[[0-9;]*[A-Za-z]//g')"
access_key="$(sed -n 's/.*Key ID:[[:space:]]*\([^[:space:]]*\).*/\1/p' <<<"$key_info" | head -n 1)"
secret_key="$(sed -n 's/.*Secret key:[[:space:]]*\([^[:space:]]*\).*/\1/p' <<<"$key_info" | head -n 1)"
if [[ -z "$access_key" || -z "$secret_key" ]]; then
    echo "setup-garage: could not parse key info:" >&2
    printf '%s\n' "$key_info" >&2
    exit 1
fi

service_url="http://127.0.0.1:${s3_port}"
cat <<EOF

Garage S3 is ready.

Service URL: ${service_url}
Bucket:      ${bucket_name}
Access Key:  ${access_key}
Secret Key:  ${secret_key}

Add to local appsettings.Development.json:

{
  "Features": "htmlapi,jsonapi,s3mediastorage",
  "S3": {
    "Bucket": "${bucket_name}",
    "ServiceUrl": "${service_url}",
    "AccessKey": "${access_key}",
    "SecretKey": "${secret_key}"
  }
}

Or export environment variables:

export Features=htmlapi,jsonapi,s3mediastorage
export S3__Bucket=${bucket_name}
export S3__ServiceUrl=${service_url}
export S3__AccessKey=${access_key}
export S3__SecretKey=${secret_key}
EOF
