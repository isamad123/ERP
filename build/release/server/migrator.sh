#!/usr/bin/env bash
# Runs the operator program with the settings and the release of ONE installation, so nobody loads the wrong file (CR-229). As root.
#
#   deploy/server/migrator.sh <name> tenant list
#   deploy/server/migrator.sh prod tenant backup --code acme --out acme.enc --as <e-mail> --otp <code>
#
# It may write only into the secret store's folder, for the test copies (tenant environment ...) also into the file store, for the installation's mark (migrate, installation mark) into it and the backup folder, and into a new folder of root's; the file of --out is brought from there to where it was asked for (R-3219, R-3324).
set -euo pipefail; umask 022
. "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
[ $# -ge 2 ] && [ "$(id -u)" = 0 ] || { echo "usage (as root): $0 <installation> <command> ...; installations here: $(instance_list | tr '\n' ' ')" >&2; exit 1; }
I="$1"; shift
instance_exists "$I" || { echo "there is no installation '$I' on this machine; there are: $(instance_list | tr '\n' ' ')" >&2; exit 1; }
set -a; . "$(instance_settings "$I")/migrator.env"; set +a
export ERP_PG_BIN="${ERP_PG_BIN:-/usr/lib/postgresql/16/bin}"
# The program replaces the secret store's file when it writes to it; as root the new file would belong to root, and the hosts could no longer write or even read it.
user="$(instance_unit_value "$I" User)"; secrets="$(dirname "$ERP_SECRETS_FILE")"
out="" hold="" args=()
while [ $# -gt 0 ]; do
  if [ "$1" = --out ] && [ $# -ge 2 ]; then
    out="$(realpath -m "$2")"; [ ! -e "$out" ] || { echo "$out exists already; nothing was done" >&2; exit 1; }
    hold="$(mktemp -d "$(dirname "$out")/.erp-out.XXXXXXXX")"; args+=(--out "$hold/file"); shift 2
  else args+=("$1"); shift; fi
done
files=""
case "${args[0]:-} ${args[1]:-}" in
  "tenant environment") [ "${Files__Store:-}" != local ] || files="${Files__Root:-}" ;;
  "installation mark"|"migrate "*) files="${ERP_BACKUP_FOLDER:-}"; [ "${Files__Store:-}" != local ] || files="$files ${Files__Root:-}" # G19: the mark in the stores
    for i in "${!args[@]}"; do [ "${args[$i]}" != --exchange-folder ] || files="$files ${args[$((i + 1))]:-}"; done ;;
esac
trap 'chown -R "$user:" "$secrets"; [ -z "$files" ] || find $files -user root -exec chown -h "$user:" {} +; [ -z "$hold" ] || rm -rf "$hold"' EXIT
instance_sandbox "$I" "$secrets${files:+ $files}${hold:+ $hold}" dotnet "$(instance_release "$I")/migrator/Erp.Host.Migrator.dll" "${args[@]}"
[ -z "$hold" ] || mv -nT "$hold/file" "$out"
