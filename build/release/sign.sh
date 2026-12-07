#!/usr/bin/env bash
# Signs a release (slice S1.53b, review findings 1 and 2): a detached ECDSA P-256 / SHA-256 signature of SHA256SUMS (which lists the archive and, from the
# release workflow, the image tarballs), written as SHA256SUMS.sig, with the key's id in SHA256SUMS.key-id. Offline, with the vendor's release key; run
# after any reproducibility comparison (an ECDSA signature differs on every run, so it is never inside the archive).
#   build/release/sign.sh --out out/release --key-id rel-2026-1 --private-key /vault/release-private.pem
# The operator checks it before unpacking, with no code of the release:
#   openssl dgst -sha256 -verify release-public.pem -signature SHA256SUMS.sig SHA256SUMS && sha256sum -c SHA256SUMS
set -euo pipefail
OUT="" KEY_ID="" PRIVATE_KEY=""
while [ $# -gt 0 ]; do
  case "$1" in
    --out) OUT="$2"; shift 2 ;;
    --key-id) KEY_ID="$2"; shift 2 ;;
    --private-key) PRIVATE_KEY="$2"; shift 2 ;;
    *) echo "unknown option $1" >&2; exit 1 ;;
  esac
done
[ -f "$OUT/SHA256SUMS" ] && [ -n "$KEY_ID" ] && [ -f "$PRIVATE_KEY" ] || { echo "usage: $0 --out <folder with SHA256SUMS> --key-id <id> --private-key <pem>" >&2; exit 1; }
[[ "$KEY_ID" =~ ^[A-Za-z0-9._-]+$ ]] || { echo "--key-id: letters, digits, dot, underscore, hyphen" >&2; exit 1; }
openssl dgst -sha256 -sign "$PRIVATE_KEY" -out "$OUT/SHA256SUMS.sig" "$OUT/SHA256SUMS"
printf '%s\n' "$KEY_ID" > "$OUT/SHA256SUMS.key-id"
echo "signed: $OUT/SHA256SUMS.sig (key $KEY_ID)"
