#!/usr/bin/env bash
# The daily backup of ONE installation to another place, encrypted before it leaves the machine (CR-229, R-3214; docs/runbooks/single-server-ubuntu.md, step 8). As root.
#
#   deploy/server/backup.sh --instance prod [--init yes]            --init yes: the first time, makes the store at the other place
#   deploy/server/backup.sh --instance prod --schedule 21:30        every day at that time (UTC) through systemd; --schedule off ends it
#
# Settings: /etc/erp/<name>/backup.env (RESTIC_REPOSITORY, RESTIC_PASSWORD and the store's login; any store restic knows). Each installation has a store and a password of its own.
# In it: the control database first, then every customer database (one pg_dump each, with the number of rows of every table at that very moment), the logins, the secret store and
# the file store. In this order a later part never lacks what an earlier one names. NOT in it: the keys ERP_SECRETS_KEY and ERP_BACKUP_KEY and the settings file: they belong in the vault, never beside
# the backup. The customers go on working meanwhile. Kept: 14 days, 8 weeks, 12 months.
set -euo pipefail; umask 022
. "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
SELF="$(realpath "$0")"
I="" INIT=no SCHEDULE=""
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || { echo "$1 needs a value" >&2; exit 1; }
  case "$1" in --instance) I="$2" ;; --init) INIT="$2" ;; --schedule) SCHEDULE="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2
done
fail() { echo "backup of $I failed: $*" >&2; exit 2; }
[ "$(id -u)" = 0 ] || fail "run it as root"
[ "$I" != - ] && instance_exists "$I" || fail "there is no installation '$I' on this machine"
CONF="/etc/erp/$I"

if [ -n "$SCHEDULE" ]; then
  if [ "$SCHEDULE" = off ]; then systemctl disable -q --now "erp-backup-$I.timer"; echo "no daily backup of $I any more"; exit 0; fi
  [[ "$SCHEDULE" =~ ^([01][0-9]|2[0-3]):[0-5][0-9]$ ]] || fail "--schedule is a time like 21:30 (UTC), or off"
  # Through the unit of the API the job always uses the release in service, also after an upgrade.
  printf '%s\n' "[Unit]" "Description=ERP: daily backup of $I" "[Service]" "Type=oneshot" \
    "ExecStart=/bin/bash -c 'exec \"\$(dirname \"\$(sed -n s/^WorkingDirectory=//p $INSTANCE_UNITS/erp-api-$I.service)\")/deploy/server/backup.sh\" --instance $I'" > "$INSTANCE_UNITS/erp-backup-$I.service"
  printf '%s\n' "[Unit]" "Description=ERP: daily backup of $I" "[Timer]" "OnCalendar=*-*-* $SCHEDULE:00 UTC" "RandomizedDelaySec=300" "Persistent=true" "[Install]" "WantedBy=timers.target" > "$INSTANCE_UNITS/erp-backup-$I.timer"
  systemctl daemon-reload; systemctl enable -q --now "erp-backup-$I.timer"; echo "backup of $I every day at $SCHEDULE UTC"; exit 0
fi
if [ -z "${ERP_IN_SLICE:-}" ]; then
  instance_own_store "$I" RESTIC_REPOSITORY || fail "nothing was copied"
  instance_apart "$I" "$SELF" --instance "$I" --init "$INIT"; exit
fi

store() { instance_store "$I" RESTIC_REPOSITORY "$@"; } # the storage's login and password go nowhere else
STATE="$(instance_state "$I")" WORK="/srv/erp-$I/backup-work" SOCKET="/run/erp-$I-db" PORT="$(instance_cp_field "$I" Port)" CP="$(instance_cp_field "$I" Database)"
FILES="$(instance_value "$I" Files__Root)"; SECRETS="$(instance_value "$I" ERP_SECRETS_FILE)"
exec 9> "/run/erp-backup-$I.lock"; flock -n 9 || fail "one is running already"
cd /
# Every PostgreSQL program runs as the server's own system user, never as root: what stands in a database can make such a program start others.
pg() { instance_as "erp-$I-db" "$@"; }
export PGHOST="$SOCKET" PGPORT="$PORT" PGUSER=postgres
if [ "$INIT" = yes ]; then store cat config > /dev/null 2>&1 || store init -q; fi
store cat config > /dev/null || fail "the store cannot be opened (the first time: --init yes)"
store unlock -q || true # what a run that was cut short left behind; a lock of a program that lives stays
rm -rf "$WORK"; install -d -m 700 "$WORK"; GUEST=""; trap 'instance_guest_end; rm -rf "$WORK"' EXIT
instance_guest_begin

ROWS="select n.nspname || '.' || c.relname || '|' || (xpath('/row/c/text()', query_to_xml(format('select count(*) as c from only %I.%I', n.nspname, c.relname), false, true, '')))[1]::text
  from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relkind = 'r' and n.nspname not in ('pg_catalog', 'information_schema') order by 1"
instance_databases "$CP" "" > "$WORK/databases" || fail "nothing was stored"
bytes="$(pg psql -d postgres -qAtXc "select coalesce(sum(pg_database_size(datname)), 0) from pg_database where not datistemplate")"
instance_room "/srv/erp-$I" $((bytes / 2)) "the backup"
for folder in "$FILES" "$(dirname "$SECRETS")"; do [ -d "$folder" ] && [ ! -L "$folder" ] || fail "$folder is not an ordinary folder"; done
while read -r db; do
  # One open transaction gives pg_dump and the count the same moment.
  [[ "$db" =~ ^[a-z_][a-z0-9_]*$ ]] || fail "a database has a name this product does not make: $(printf %q "$db")" # it becomes a file name
  instance_guest_for "$db" || fail "$db: nobody may read it"
  coproc KEEP { as_guest psql -d "$db" -qAtX -v ON_ERROR_STOP=1; }
  in="${KEEP[1]}" out="${KEEP[0]}" pid="$KEEP_PID"
  echo "begin isolation level repeatable read, read only; select pg_export_snapshot();" >&"$in"
  IFS= read -r -t 60 -u "$out" snapshot || fail "$db: no snapshot"
  as_guest pg_dump -d "$db" --snapshot="$snapshot" -Fc < /dev/null > "$WORK/$db.dump" || fail "$db: pg_dump"
  printf '%s;\nselect %s;\n' "$ROWS" "'end of list'" >&"$in"
  : > "$WORK/$db.rows"; line=""
  while IFS= read -r -t 900 -u "$out" line && [ "$line" != "end of list" ]; do echo "$line" >> "$WORK/$db.rows"; done
  [ "$line" = "end of list" ] || fail "$db: its rows could not be counted"
  echo "\\q" >&"$in"; wait "$pid" || true
done < "$WORK/databases"
instance_guest_end # not among the logins that are stored
pg pg_dumpall --globals-only > "$WORK/globals.sql"
{ echo "instance=$I"; echo "taken=$(date -u +%FT%TZ)"; echo "release=$(cat "$(instance_release "$I")/VERSION")"; echo "port=$PORT"; echo "control=$CP"; echo "files=$FILES"; echo "secrets=$SECRETS"; echo "bytes=$bytes"; } > "$WORK/about"
instance_secret_store "$I" "$WORK/secret-store.json" || fail "nothing was stored"
[ "$(instance_value "$I" Files__Store)" != s3 ] || echo "  NOTE  the files of $I lie in the bucket $(instance_value "$I" Files__S3__Bucket) and are not in this backup: let that provider keep versions of them" >&2
store backup -q --host "erp-$I" --tag complete "$WORK" "$FILES"
store forget -q --host "erp-$I" --tag complete --keep-daily 14 --keep-weekly 8 --keep-monthly 12
if [ "$(date -u +%u)" = 7 ]; then store prune -q; store check -q --read-data-subset=5%; fi
install -d -m 755 /var/lib/erp-backup; date +%s > "/var/lib/erp-backup/$I.last"
echo "backup of $I done: $(wc -l < "$WORK/databases") databases, $(cat "$WORK"/*.rows | awk -F'|' '{s += $2} END {print s + 0}') rows, $(find "$FILES" -type f | wc -l) files"
