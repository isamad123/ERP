#!/usr/bin/env bash
# What two installations on one machine may not share, without a machine: instances.sh compares a new installation with one whose units and settings stand in a folder of this test.
# (The whole of it, on a virtual server: two-instances-test.sh.) Run by install-test.sh.
set -euo pipefail
export INSTANCE_UNITS; INSTANCE_UNITS="$(mktemp -d)"; trap 'rm -rf "$INSTANCE_UNITS"' EXIT
. "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
one="$INSTANCE_UNITS/one"; mkdir -p "$one"
printf '%s\n' "User=erp-one" "EnvironmentFile=$one/api.env" "X-State=/srv/erp-one/state" "X-EntitlementKey=other" > "$INSTANCE_UNITS/erp-api-one.service"
theirs() { # the S3 settings of the installation that is there
  { echo "ConnectionStrings__ControlPlane='Host=127.0.0.1;Port=5432;Password=one'"; echo "Files__Root='/srv/erp-one/state/files'"; echo "ERP_SECRETS_FILE='/srv/erp-one/state/secrets/s.json'"
    printf '%s\n' "$@"; } > "$one/api.env"
}
SERVICE_USER=erp-two ERP_STATE=/srv/erp-two/state ERP_SECRETS_FILE=/srv/erp-two/state/secrets/s.json ERP_PG_HOST=127.0.0.1 ERP_PG_PORT=5433 API_URLS=http://127.0.0.1:5180
ERP_CONSOLE_HOST=two.test ERP_AUTH_ISSUER=https://two.test ERP_SECRETS_KEY=a ERP_BACKUP_KEY=b ERP_CP_API_PASSWORD=two ERP_ENTITLEMENT_PUBLIC_KEY=/dev/null
expect() { # what, the words expected (empty: nothing is shared)
  local said; said="$(instance_collisions two 2>&1 || true)"
  if [ -z "$2" ]; then [ -z "$said" ]; else [[ "$said" == *"$2"* ]]; fi || { echo "$1: $said" >&2; exit 1; }
  echo "  ok    $1"
}
theirs; expect "two installations with everything of their own" ""
ERP_FILES_S3_BUCKET=files ERP_FILES_S3_SERVICE_URL=https://s3.test
theirs "Files__S3__Bucket='files'" "Files__S3__ServiceUrl='https://s3.test/'"; expect "the same bucket of the same store" "the S3 bucket files is also used by the installation 'one'"
theirs "Files__S3__Bucket='files'" "Files__S3__ServiceUrl='https://other.test'"; expect "a bucket of the same name in another store" ""
theirs "Files__S3__Bucket='others'" "Files__S3__ServiceUrl='https://s3.test'"; expect "another bucket of the same store" ""
theirs; expect "a store beside a folder" ""
ERP_FILES_S3_SERVICE_URL=""; theirs "Files__S3__Bucket='files'"; expect "the same bucket at Amazon" "the S3 bucket files"
ERP_FILES_S3_BUCKET=""; expect "a folder beside a store" ""
ERP_FILES_ROOT=/srv/erp-one/state/files/two; expect "a folder inside the other's files" "the folder /srv/erp-one/state/files/two"
