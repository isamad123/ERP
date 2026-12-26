#!/usr/bin/env bash
# Encrypted backup of ONE customer database (S1.03, FR-ADM-DAT-08). See docs/runbooks/tenant-backup-restore.md.
# Usage: tenant-backup.sh <customer-code> <output-file> --as <platform e-mail> --otp <authenticator code>
# The person needs the platform role "support" (S1.17a, R-037). In a release: deploy/tenant-backup.sh, with migrator.env of the installation loaded.
# Needs: ERP_CONTROL_PLANE, ERP_SECRETS_FILE, ERP_SECRETS_KEY, ERP_BACKUP_KEY, ERP_PLATFORM_ACTOR (or ERP_PLATFORM_ADMIN_EMAIL);
# pg_dump 16 on PATH (or ERP_PG_BIN); ERP_MIGRATOR (path to Erp.Host.Migrator.dll, default: the release's own, else the local build).
set -euo pipefail
[ $# -ge 2 ] || { echo "usage: $0 <customer-code> <output-file> --as <platform e-mail> --otp <code>" >&2; exit 1; }
HERE="$(cd "$(dirname "$0")" && pwd)"
[ -f "$HERE/../migrator/Erp.Host.Migrator.dll" ] && SHIPPED="$HERE/../migrator/Erp.Host.Migrator.dll" || SHIPPED="$HERE/../src/Host/Erp.Host.Migrator/bin/Release/net10.0/Erp.Host.Migrator.dll"
exec dotnet "${ERP_MIGRATOR:-$SHIPPED}" tenant backup --code "$1" --out "$2" "${@:3}"
