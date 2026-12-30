#!/usr/bin/env bash
# The settings and keys of the installations named, in ONE file for the vault (CR-229, R-3320; docs/runbooks/single-server-ubuntu.md, step 8). As root.
#
#   deploy/server/settings-copy.sh prod test
#
# The last thing after everything is filled in: before the first install the keys that open the secret store do not exist yet, so a copy without them is refused. Writes the file into the home
# folder of the person who called sudo, readable by nobody else; it never shows a value. The file is fetched as it is with scp (never through a PowerShell ">", which spoils it), put into the
# vault, and deleted here and on the own computer. Then restore.sh --trial yes --vault-copy proves that what lies in the vault really opens a backup.
set -euo pipefail; umask 077
. "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
fail() { echo "stopped: $*; no file was written" >&2; exit 2; }
[ "$(id -u)" = 0 ] || fail "run it as root"
[ $# -gt 0 ] || fail "name the installations, for example: settings-copy.sh prod test"
files=()
for I in "$@"; do
  instance_name_ok "$I" && instance_exists "$I" || fail "there is no installation '$I' on this machine (install.sh comes first: it makes the last keys)"
  for v in ERP_SECRETS_KEY ERP_OPERATOR_SECRETS_KEY ERP_BACKUP_KEY ERP_PG_ADMIN_PASSWORD ERP_CP_OWNER_PASSWORD; do [ -n "$(. "/etc/erp/$I/erp.env"; echo "${!v:-}")" ] || fail "$v is empty in /etc/erp/$I/erp.env: was install.sh run with --generate-keys yes?"; done
  for v in RESTIC_REPOSITORY RESTIC_PASSWORD; do [ -n "$(. "/etc/erp/$I/backup.env"; echo "${!v:-}")" ] || fail "$v is empty in /etc/erp/$I/backup.env: fill in where the backups go first"; done
  [ -s "/etc/erp/$I/ent-public.pem" ] || fail "/etc/erp/$I/ent-public.pem is missing"
  for f in $INSTANCE_VAULT_FILES; do [ ! -e "/etc/erp/$I/$f" ] || files+=("$I/$f"); done
done
person="${SUDO_USER:-root}"; home="$(getent passwd "$person" | cut -d: -f6)"; [ -d "$home" ] || fail "no home folder of $person"
name="erp-settings-$(date -u +%Y%m%d-%H%M).tar.gz"
# The home folder is the person's: the file is made elsewhere and handed over by the person's own program.
made="$(mktemp -d /root/.erp-settings.XXXXXXXX)"; trap 'rm -rf "$made"' EXIT
tar -C /etc/erp -czf "$made/$name" "${files[@]}"
runuser -u "$person" -- /bin/sh -c 'umask 077; set -C; cat > "$1"' sh "$home/$name" < "$made/$name" || fail "$home/$name could not be made"
echo "$home/$name holds the settings and keys of: $*. On your own computer:"
echo "   scp <server>:$name ."
echo "put it into the vault, then delete it here (rm ~/$name) and on your own computer. Never into a chat, a ticket or an e-mail."
