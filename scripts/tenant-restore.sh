#!/usr/bin/env bash
# Restore ONE customer's encrypted backup into a NEW database on the same server and verify it table by table
# against the backup's own list (S1.03 restore drill, FR-ADM-DAT-08). See docs/runbooks/tenant-backup-restore.md.
# Usage: tenant-restore.sh <customer-code> <backup-file> <new-database-name> --as <platform e-mail> --otp <authenticator code>
# The person needs the platform role "support" (S1.17a, R-037). In a release: deploy/tenant-restore.sh, with migrator.env of the installation loaded.
# A restore never overwrites an existing database. Same settings as tenant-backup.sh (pg_restore instead of pg_dump).
set -euo pipefail
[ $# -ge 3 ] || { echo "usage: $0 <customer-code> <backup-file> <new-database-name> --as <platform e-mail> --otp <code>" >&2; exit 1; }
HERE="$(cd "$(dirname "$0")" && pwd)"
[ -f "$HERE/../migrator/Erp.Host.Migrator.dll" ] && SHIPPED="$HERE/../migrator/Erp.Host.Migrator.dll" || SHIPPED="$HERE/../src/Host/Erp.Host.Migrator/bin/Release/net10.0/Erp.Host.Migrator.dll"
exec dotnet "${ERP_MIGRATOR:-$SHIPPED}" tenant restore --code "$1" --file "$2" --target-database "$3" "${@:4}"
