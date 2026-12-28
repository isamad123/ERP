#!/usr/bin/env bash
# Release package of the ERP platform (slice S1.53b, Build item 8; runbook docs/runbooks/release-and-install.md).
#
# Builds the API, worker and migrator hosts and the web application from the current commit into one versioned release folder, with the licence
# inventories, the deployment files and the operator documents; writes the release manifest (every file with its SHA-256) into the folder, and makes
# the plain archive for on-premises and SaaS hosts plus SHA256SUMS. With a release key (ECDSA P-256, like the S1.03 entitlement key) it signs SHA256SUMS
# as a detached SHA256SUMS.sig beside the archive (review S1.53b findings 1 and 2): the operator checks it with openssl before unpacking, so no code of
# the release vouches for itself, and the archive stays byte-for-byte reproducible because the signature (random ECDSA nonce) is outside it.
# The archive is reproducible: the same commit gives the same bytes (file times are the commit's time, names sorted, owner 0, gzip without a name).
#
# Usage: build/release/package.sh --version 1.0.0 [--out out/release] [--key-id rel-2026-1 --private-key /vault/release-private.pem] [--skip-web yes]
#        [--entitlement-trust /vault/entitlement-trust.json]
# --entitlement-trust (S1.74a-r1, FR-KRN-ENT-02, R-1255): the vendor's licence public keys built into the hosts; an on-premises installation verifies every
# licence only against them. Without it the release carries none, and the on-premises install refuses to install it.
# A signed release can also be signed later, after a reproducibility check: build/release/sign.sh --out out/release --key-id ... --private-key ...
# Needs: .NET SDK of global.json, Node 22 with corepack (pnpm), python3, git, tar, gzip, sha256sum.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
VERSION="" OUT="$ROOT/out/release" KEY_ID="" PRIVATE_KEY="" SKIP_WEB="no" TRUST=""
while [ $# -gt 0 ]; do
  case "$1" in
    --version) VERSION="$2"; shift 2 ;;
    --out) OUT="$2"; shift 2 ;;
    --key-id) KEY_ID="$2"; shift 2 ;;
    --private-key) PRIVATE_KEY="$2"; shift 2 ;;
    --skip-web) SKIP_WEB="$2"; shift 2 ;;
    --entitlement-trust) TRUST="$(cd "$(dirname "$2")" && pwd)/$(basename "$2")"; shift 2 ;;
    *) echo "unknown option $1" >&2; exit 1 ;;
  esac
done
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] || { echo "--version must look like 1.0.0" >&2; exit 1; }
if { [ -n "$KEY_ID" ] && [ -z "$PRIVATE_KEY" ]; } || { [ -z "$KEY_ID" ] && [ -n "$PRIVATE_KEY" ]; }; then
  echo "--key-id and --private-key go together" >&2; exit 1
fi

cd "$ROOT"
if [ -n "$(git status --porcelain --untracked-files=no)" ]; then
  echo "warning: the working tree has uncommitted changes; the release is not the commit it names" >&2
fi
COMMIT="$(git rev-parse HEAD)"
EPOCH="$(git log -1 --format=%ct)"
BUILT_AT="$(date -u -d "@$EPOCH" +%Y-%m-%dT%H:%M:%SZ)"
export SOURCE_DATE_EPOCH="$EPOCH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
NAME="erp-$VERSION"
STAGE="$OUT/$NAME"
rm -rf "$STAGE" "$OUT/$NAME-onprem.tar.gz" "$OUT/SHA256SUMS" "$OUT/SHA256SUMS.sig" "$OUT/SHA256SUMS.key-id"
mkdir -p "$STAGE"
echo "release $VERSION from $COMMIT ($BUILT_AT) into $STAGE"

# 1. The hosts: Release, deterministic, paths mapped so the build folder does not end up in the binaries. No Source Link and no git queries (R-1882):
#    they write the clone's remote address into every library, so the bytes would depend on how the repository was cloned; the commit is passed above.
TRUST_ARG=()
if [ -n "$TRUST" ]; then
  [ -f "$TRUST" ] || { echo "--entitlement-trust: no file $TRUST" >&2; exit 1; }
  TRUST_ARG=(-p:EntitlementTrustFile="$TRUST")
else
  echo "warning: no --entitlement-trust: the release carries no vendor licence key; an on-premises installation of it refuses every licence (R-1255)" >&2
fi
for host in Api Worker Migrator; do
  lower="$(echo "$host" | tr '[:upper:]' '[:lower:]')"
  dotnet publish "src/Host/Erp.Host.$host/Erp.Host.$host.csproj" -c Release -o "$STAGE/$lower" --nologo -v q \
    -p:Version="$VERSION" -p:SourceRevisionId="$COMMIT" -p:ContinuousIntegrationBuild=true -p:Deterministic=true \
    -p:PathMap="$ROOT=/src" -p:IncludeSourceRevisionInInformationalVersion=true \
    -p:EnableSourceLink=false -p:EnableSourceControlManagerQueries=false "${TRUST_ARG[@]}"
done

# 2. The web application (production build; the size budgets are checked by the build) and the shipped texts it carries.
if [ "$SKIP_WEB" != "yes" ]; then
  (cd web && corepack enable >/dev/null 2>&1 || true; pnpm install --frozen-lockfile --silent && pnpm build >/dev/null)
  cp -r web/apps/web/dist "$STAGE/web"
fi

# 3. Licence inventories (D-09): the gates must pass; their tables are the inventory shipped with the release.
mkdir -p "$STAGE/licences"
python3 build/licence-gate.py > "$STAGE/licences/nuget-packages.txt"
if [ "$SKIP_WEB" != "yes" ]; then python3 build/licence-gate.py --npm web > "$STAGE/licences/npm-packages.txt"; fi
cp docs/registers/dependencies.md "$STAGE/licences/dependencies.md"
cp build/licence-allowlist.json "$STAGE/licences/licence-allowlist.json"

# 4. Deployment files and the operator documents.
mkdir -p "$STAGE/deploy" "$STAGE/docs/runbooks" "$STAGE/docs/release" "$STAGE/docs/security"
cp build/release/install.sh build/release/trusted-proxies.sh build/release/instances.sh build/release/smoke.sh build/release/put-in-service.sh scripts/tenant-backup.sh scripts/tenant-restore.sh "$STAGE/deploy/"
cp -r build/release/profiles build/release/systemd build/release/containers build/release/server "$STAGE/deploy/"
cp docs/runbooks/*.md "$STAGE/docs/runbooks/"
# go-live-checklist-1.0.md only points to the one checklist; the security review of 1.0 names it. Only what an operator or a customer needs: the ledgers, change lists and test plans of docs/release are the vendor's own (S1.76d, R-2395).
cp docs/release/release-notes-1.md docs/release/go-live-checklist-1.md docs/release/go-live-checklist-1.0.md docs/release/acceptance-script-1.0.md "$STAGE/docs/release/"
cp docs/security/release-1.0-review.md docs/security/release-1.0-restore-drill.md docs/security/data-classification.md "$STAGE/docs/security/"
printf '%s\n' "$VERSION" > "$STAGE/VERSION"
chmod 0755 "$STAGE"/deploy/*.sh "$STAGE"/deploy/server/*.sh

# 5. The manifest of every file (the per-file check after unpacking); it is covered by the signed SHA256SUMS through the archive.
"$(command -v dotnet)" "$STAGE/migrator/Erp.Host.Migrator.dll" release manifest --folder "$STAGE" --version "$VERSION" --commit "$COMMIT" --built-at "$BUILT_AT"

# 6. The plain archive, reproducible.
find "$STAGE" -exec touch -h -d "@$EPOCH" {} +
tar --sort=name --mtime="@$EPOCH" --owner=0 --group=0 --numeric-owner --mode='u+rwX,go+rX,go-w' -C "$OUT" -cf - "$NAME" | gzip -9 -n > "$OUT/$NAME-onprem.tar.gz"
(cd "$OUT" && sha256sum "$NAME-onprem.tar.gz" > SHA256SUMS)
echo "done: $OUT/$NAME-onprem.tar.gz"
cat "$OUT/SHA256SUMS"
if [ -n "$KEY_ID" ]; then
  "$ROOT/build/release/sign.sh" --out "$OUT" --key-id "$KEY_ID" --private-key "$PRIVATE_KEY"
else
  echo "warning: no release key given; SHA256SUMS is unsigned (a test build)" >&2
fi
