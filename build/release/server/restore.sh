#!/usr/bin/env bash
# Brings back what backup.sh stored (CR-229, R-3214; docs/runbooks/single-server-ubuntu.md, steps 8 and 10). As root.
#
#   deploy/server/restore.sh --instance prod --trial yes [--vault-copy <file>] [--snapshot latest]
#       fetches the backup from the other place, starts a database server of its own beside the running one (no port, gone afterwards), restores every database into it, compares the number of rows
#       of every table with the numbers noted at the backup, and opens the secret store with this installation's key. Nothing in service is touched. Do it every month: a backup nobody has
#       ever restored is a hope. --vault-copy: the settings file that lies in the vault (settings-copy.sh), brought back from there: it must be today's, because without its keys no backup can be
#       used; the daily check asks for this again when a setting changed.
#   deploy/server/restore.sh --instance prod --rebuild yes [--snapshot latest]
#       the machine was lost: on a new machine, after machine.sh, with /etc/erp/<name> (erp.env, backup.env, keys) back from the vault and after instance.sh, puts databases, files and secret
#       store in their places. Refuses unless the place is empty. Then install.sh of the same release starts the installation.
#
# One customer who must go back a day is another matter: docs/runbooks/tenant-backup-restore.md.
set -euo pipefail; umask 022
HERE="$(cd "$(dirname "$0")/.." && pwd)"; . "$HERE/instances.sh"
I="" TRIAL=no REBUILD=no SNAP=latest VAULT=""
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || { echo "$1 needs a value" >&2; exit 1; }
  case "$1" in --instance) I="$2" ;; --trial) TRIAL="$2" ;; --rebuild) REBUILD="$2" ;; --snapshot) SNAP="$2" ;; --vault-copy) VAULT="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2
done
fail() { echo "restore of $I failed: $*" >&2; exit 2; }
[ "$(id -u)" = 0 ] || fail "run it as root"
instance_name_ok "$I" || fail "--instance names the installation"
case "$TRIAL$REBUILD" in yesno|noyes) ;; *) fail "say --trial yes or --rebuild yes" ;; esac
CONF="/etc/erp/$I" DBUSER="erp-$I-db" LIVE="/run/erp-$I-db"
[ -f "$CONF/backup.env" ] && [ -f "$CONF/erp.env" ] || fail "$CONF/backup.env and erp.env are needed (from the vault)"
if [ -n "$VAULT" ]; then
  [ "$TRIAL" = yes ] && [ -s "$VAULT" ] || fail "--vault-copy names a file, and goes with --trial yes"
  for f in $INSTANCE_VAULT_FILES; do
    [ -e "$CONF/$f" ] || continue
    cmp -s "$CONF/$f" <(tar -xzOf "$VAULT" "$I/$f" 2>/dev/null) || fail "$I/$f in the vault's copy is not today's: make a new one with settings-copy.sh, put it into the vault, and bring it back from there"
  done
  echo "  ok    the copy from the vault holds today's settings and keys of $I"
fi
if [ -z "${ERP_IN_SLICE:-}" ]; then
  systemd-run -q --pipe --wait --collect --slice="erp_$I.slice" -E ERP_IN_SLICE=1 -p Nice=10 "$(realpath "$0")" --instance "$I" --trial "$TRIAL" --rebuild "$REBUILD" --snapshot "$SNAP"
  [ -z "$VAULT" ] || { instance_vault_print "$I" > "$CONF/vault"; echo "delete $VAULT now, here and on your own computer; it stays in the vault only"; }
  exit 0
fi
setting() { (. "$CONF/erp.env"; printf '%s' "${!1:-}"); }
STATE="$(setting ERP_STATE)" SECRETS="$(setting ERP_SECRETS_FILE)" FILES="$(setting ERP_FILES_ROOT)" PORT="$(setting ERP_PG_PORT)"
WORK="/srv/erp-$I/restore-work"
BIN=/usr/lib/postgresql/16/bin REBUILD_TWICE=0; [ "$REBUILD" = no ] || REBUILD_TWICE=1 # the files are fetched, then copied to their place
set -a; . "$CONF/backup.env"; set +a
export RESTIC_CACHE_DIR="/var/cache/erp-backup-$I" RESTIC_PROGRESS_FPS=0.01
cd /
# Every PostgreSQL program runs as the server's own system user, never as root: what stands in a database or a dump can make such a program start others.
pg() { runuser -u "$DBUSER" -- "$@"; }
[ ! -e "$WORK" ] || fail "$WORK exists: another restore is running, or one was stopped; when none runs, delete the folder"

if [ "$REBUILD" = yes ]; then
  export PGHOST="$LIVE" PGPORT="$PORT" PGUSER=postgres
  [ "$(pg psql -d postgres -qAtXc "select count(*) from pg_database where not datistemplate and datname <> 'postgres'")" = 0 ] || fail "the database server holds databases already: a rebuild is for an empty place only"
  [ ! -e "$SECRETS" ] || fail "$STATE holds an installation already"
fi
cleanup() { instance_guest_end; [ "$TRIAL" = no ] || [ ! -d "$WORK/server" ] || runuser -u "$DBUSER" -- "$BIN/pg_ctl" -D "$WORK/server" -m immediate -w stop > /dev/null 2>&1 || true; rm -rf "$WORK"; }
GUEST=""; trap cleanup EXIT
install -d -m 711 "$WORK"
noted="$(restic dump -q --host "erp-$I" --tag complete "$SNAP" "/srv/erp-$I/backup-work/about" | sed -n 's/^bytes=//p')"
fetched="$(restic stats -q --host "erp-$I" --tag complete --mode restore-size --json "$SNAP" | sed -n 's/.*"total_size":\([0-9]*\).*/\1/p')"
[[ "$noted" =~ ^[0-9]+$ && "$fetched" =~ ^[0-9]+$ ]] || fail "this is no complete backup of $I"
instance_room "/srv/erp-$I" $((fetched * (REBUILD_TWICE + 1) + noted * 11 / 10)) "the restore"
echo "fetching $SNAP"
restic restore -q "$SNAP" --host "erp-$I" --tag complete --target "$WORK/out"
FROM="$WORK/out/srv/erp-$I/backup-work"
[ -f "$FROM/about" ] || fail "this is no complete backup of $I"
about() { sed -n "s/^$1=//p" "$FROM/about"; }
echo "backup of $(about taken), release $(about release)"

if [ "$TRIAL" = yes ]; then
  install -d -m 700 -o "$DBUSER" -g "$DBUSER" "$WORK/server" "$WORK/socket"
  runuser -u "$DBUSER" -- "$BIN/initdb" -D "$WORK/server" --username postgres --auth-local trust --auth-host reject --locale C.UTF-8 -E UTF8 > /dev/null
  runuser -u "$DBUSER" -- "$BIN/pg_ctl" -D "$WORK/server" -w -l "$WORK/server/log" -o "-c listen_addresses='' -c unix_socket_directories='$WORK/socket' -c shared_buffers=128MB -c fsync=off -c autovacuum=off" start > /dev/null
  export PGHOST="$WORK/socket" PGPORT=5432 PGUSER=postgres
fi
# The logins; the administrator and the server's own system user are there already.
grep -vE "^(CREATE|ALTER) ROLE (postgres|\"$DBUSER\")[ ;]" "$FROM/globals.sql" | pg psql -d postgres -qX -v ON_ERROR_STOP=1 > /dev/null
ROWS="select n.nspname || '.' || c.relname || '|' || (xpath('/row/c/text()', query_to_xml(format('select count(*) as c from only %I.%I', n.nspname, c.relname), false, true, '')))[1]::text
  from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relkind = 'r' and n.nspname not in ('pg_catalog', 'information_schema') order by 1"
instance_guest_begin
while read -r db; do
  [[ "$db" =~ ^[a-z_][a-z0-9_]*$ ]] || fail "a database has an unusual name"
  # The administrator makes the empty database with its owner, settings and rights to connect; what is in it is brought back with its owner's rights.
  pg pg_restore -l --create < "$FROM/$db.dump" > "$WORK/list" || fail "$db: the backup cannot be read"
  sed -nE '/^[0-9]+; [0-9]+ [0-9]+ (DATABASE|DATABASE PROPERTIES|(COMMENT|ACL|SECURITY LABEL) - DATABASE) /p' "$WORK/list" > "$WORK/list.database"
  [ -s "$WORK/list.database" ] || fail "$db: the backup names no database"
  pg pg_restore -d postgres --create --exit-on-error -L "$WORK/list.database" < "$FROM/$db.dump" || fail "$db could not be made"
  instance_guest_for "$db" || fail "$db: nobody may work in it"
  as_guest pg_restore -d "$db" --role="$GUEST_OWNER" --exit-on-error < "$FROM/$db.dump" || fail "$db could not be restored"
  as_guest psql -d "$db" -qAtX -v ON_ERROR_STOP=1 -c "$ROWS" > "$WORK/rows"
  cmp -s "$WORK/rows" "$FROM/$db.rows" || { diff "$FROM/$db.rows" "$WORK/rows" | head -5 >&2; fail "$db: the numbers of rows differ from the ones noted at the backup"; }
  echo "  ok    $db: $(wc -l < "$WORK/rows") tables, $(awk -F'|' '{s += $2} END {print s + 0}' "$WORK/rows") rows, as noted at the backup"
done < "$FROM/databases"

# The secret store must open with the key of the settings file, and hold something of every customer: without it the files and the encrypted fields cannot be read.
instance_guest_for "$(about control)" || fail "the control database cannot be read"
as_guest psql -d "$(about control)" -qAtXc "select t.code from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id where d.env_type = 'production' and d.status <> 'provisioning' order by 1" > "$WORK/customers"
ERP_SECRETS_KEY="$(setting ERP_SECRETS_KEY)" python3 -I - "$FROM/secret-store.json" "$WORK/customers" <<'P' || fail "the secret store of the backup does not open with this installation's key, or a customer is missing in it"
import base64, json, os, sys
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
raw = open(sys.argv[1], "rb").read()
magic, nonce, tag, cipher = raw[:5], raw[5:17], raw[17:33], raw[33:]
names = json.loads(AESGCM(base64.b64decode(os.environ["ERP_SECRETS_KEY"])).decrypt(nonce, cipher + tag, magic))
codes = open(sys.argv[2]).read().split()
missing = [c for c in codes if not any(n.startswith(f"tenants/{c}/") for n in names)]
if missing: sys.exit("without a secret: " + ", ".join(missing))
print(f"  ok    the secret store opens with this installation's key and knows all {len(codes)} customers")
P
echo "  ok    $(find "$WORK/out$(about files)" -type f 2>/dev/null | wc -l) files (each checked against its checksum by the backup program)"

if [ "$TRIAL" = yes ]; then
  install -d -m 755 /var/lib/erp-backup; date +%s > "/var/lib/erp-backup/$I.trial"
  echo "trial restore of $I passed; nothing in service was touched"
else
  id "erp-$I" > /dev/null 2>&1 || useradd --system --user-group --no-create-home --home-dir "$STATE" --shell /usr/sbin/nologin "erp-$I"
  install -d -m 700 "$STATE" "$(dirname "$SECRETS")" "$FILES"
  cp "$FROM/secret-store.json" "$SECRETS"; chmod 600 "$SECRETS"
  [ ! -d "$WORK/out$(about files)" ] || cp -a "$WORK/out$(about files)/." "$FILES/"
  chown -R "erp-$I:" "$STATE" "$(dirname "$SECRETS")" "$FILES"
  echo "$I" > "$CONF/installed"
  echo "$I is back as of $(about taken). Now, with release $(about release): deploy/install.sh --profile <as before> --env $CONF/erp.env --generate-keys yes --start yes"
fi
