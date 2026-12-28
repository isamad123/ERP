#!/usr/bin/env bash
# Runs the operator program with the settings and the release of ONE installation, so nobody loads the wrong file (CR-229). As root.
#
#   deploy/server/migrator.sh <name> tenant list
#   deploy/server/migrator.sh prod tenant backup --code acme --out /root/acme.enc --as <e-mail> --otp <code>
set -euo pipefail; umask 022
. "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
[ $# -ge 2 ] && [ "$(id -u)" = 0 ] || { echo "usage (as root): $0 <installation> <command> ...; installations here: $(instance_list | tr '\n' ' ')" >&2; exit 1; }
I="$1"; shift
instance_exists "$I" || { echo "there is no installation '$I' on this machine; there are: $(instance_list | tr '\n' ' ')" >&2; exit 1; }
set -a; . "$(instance_settings "$I")/migrator.env"; set +a
export ERP_PG_BIN="${ERP_PG_BIN:-/usr/lib/postgresql/16/bin}"
# The program replaces the secret store's file when it writes to it; as root the new file would belong to root, and the hosts could no longer write or even read it.
user="$(instance_unit_value "$I" User)"; secrets="$(dirname "$ERP_SECRETS_FILE")"
trap 'chown -R "$user:" "$secrets"' EXIT
dotnet "$(instance_release "$I")/migrator/Erp.Host.Migrator.dll" "$@"
