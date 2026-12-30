#!/usr/bin/env bash
# Brings back what backup.sh stored (CR-229, R-3214; docs/runbooks/single-server-ubuntu.md, steps 8 to 8b and 14). As root.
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
#   … --at "2026-12-29 10:13" | latest         (UTC) with either of them: from the continuous copy (continuous.sh) instead of the daily backup, everything as it was at that moment. The trial then
#       checks the base copy against its own list, replays the log to that moment, checks every page and reads every database in full. --at latest: the last moment that was copied. When work before
#       the moment is missing in the copies, it refuses and names the moment they do reach; --at latest takes that moment and says it (R-3877).
#       A moment may have seconds and their fraction, as this program names them.
#   … --trial yes --at <time> --bring-back <database>
#       one customer goes back to that moment: when the trial has passed, puts a copy of that ONE database beside the one in service and says its name; put-in-service.sh then changes over.
#
# One customer who must go back to a backup of days or weeks ago: docs/runbooks/tenant-backup-restore.md.
set -euo pipefail; umask 022
HERE="$(cd "$(dirname "$0")/.." && pwd)"; . "$HERE/instances.sh"
I="" TRIAL=no REBUILD=no SNAP=latest VAULT="" AT="" BRING="" MOMENT=""
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || { echo "$1 needs a value" >&2; exit 1; }
  case "$1" in --instance) I="$2" ;; --trial) TRIAL="$2" ;; --rebuild) REBUILD="$2" ;; --snapshot) SNAP="$2" ;; --vault-copy) VAULT="$2" ;; --at) AT="$2" ;; --bring-back) BRING="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2
done
fail() { echo "restore of $I failed: $*" >&2; exit 2; }
[ "$(id -u)" = 0 ] || fail "run it as root"
instance_name_ok "$I" || fail "--instance names the installation"
case "$TRIAL$REBUILD" in yesno|noyes) ;; *) fail "say --trial yes or --rebuild yes" ;; esac
[ -z "$AT" ] || [ "$AT" = latest ] || { [[ "$AT" =~ ^20[0-9]{2}-[01][0-9]-[0-3][0-9]\ [0-2][0-9]:[0-5][0-9](:[0-5][0-9](\.[0-9]{1,6})?)?$ ]] && date -u -d "$AT UTC" > /dev/null 2>&1; } || fail "--at is a moment in UTC like \"2026-12-29 10:13\", or latest"
[ -z "$BRING" ] || { [ "$TRIAL" = yes ] && [ -n "$AT" ] && [[ "$BRING" =~ ^[a-z][a-z0-9_]{0,40}$ ]]; } || fail "--bring-back names a database, and goes with --trial yes and --at"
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
  instance_apart "$I" "$(realpath "$0")" --instance "$I" --trial "$TRIAL" --rebuild "$REBUILD" --snapshot "$SNAP" --at "$AT" --bring-back "$BRING"
  [ -z "$VAULT" ] || { instance_vault_print "$I" > "$CONF/vault"; echo "delete $VAULT now, here and on your own computer; it stays in the vault only"; }
  exit 0
fi
setting() { (. "$CONF/erp.env"; printf '%s' "${!1:-}"); }
STATE="$(setting ERP_STATE)" SECRETS="$(setting ERP_SECRETS_FILE)" FILES="$(setting ERP_FILES_ROOT)" PORT="$(setting ERP_PG_PORT)"
WORK="/srv/erp-$I/restore-work"
BIN=/usr/lib/postgresql/16/bin REBUILD_TWICE=0; [ "$REBUILD" = no ] || REBUILD_TWICE=1 # the files are fetched, then copied to their place
PLACE=RESTIC_REPOSITORY; [ -z "$AT" ] || PLACE=RESTIC_REPOSITORY_CONTINUOUS
[ -n "$(. "$CONF/backup.env"; printf '%s' "${!PLACE:-}")" ] || fail "$PLACE is not filled in in $CONF/backup.env"
store() { instance_store "$I" "$PLACE" --no-lock "$@"; } # only reads: also when the lost machine left a lock there. The storage's login and password go nowhere else
cd /
# Every PostgreSQL program runs as the server's own system user, never as root: what stands in a database or a dump can make such a program start others.
pg() { instance_as "$DBUSER" "$@"; }
said="$(store cat config 2>&1 > /dev/null)" || fail "the backup cannot be opened with the place, login and password of $CONF/backup.env: $(tail -1 <<< "$said")"
[ ! -e "$WORK" ] || fail "$WORK exists: another restore is running, or one was stopped; when none runs, delete the folder"

if [ "$REBUILD" = yes ]; then
  export PGHOST="$LIVE" PGPORT="$PORT" PGUSER=postgres
  [ "$(pg psql -d postgres -qAtXc "select count(*) from pg_database where not datistemplate and datname <> 'postgres'")" = 0 ] || fail "the database server holds databases already: a rebuild is for an empty place only"
  [ ! -e "$SECRETS" ] || fail "$STATE holds an installation already"
fi
cleanup() { instance_guest_end; systemctl stop "erp-restore-$I" 2> /dev/null || true; rm -rf "$WORK"; }
GUEST=""; trap cleanup EXIT
install -d -m 711 "$WORK"; install -m 600 /dev/null "$WORK/server.log"
# The server beside the running one. What came back can hold rules that start programs, so it has the limits of the real one, and no network at all: only its socket.
server_start() { # further settings of the server
  systemd-run -q --collect --unit="erp-restore-$I" --slice="erp_$I.slice" -p Type=exec -p "User=$DBUSER" -p "Group=$DBUSER" -p KillSignal=SIGINT -p KillMode=mixed -p TimeoutStopSec=1h -p Nice=10 \
    -p NoNewPrivileges=true -p ProtectSystem=strict -p "ReadWritePaths=$WORK/server $WORK/socket" -p ProtectHome=true -p PrivateTmp=true -p PrivateDevices=true -p PrivateNetwork=true -p ProtectControlGroups=true \
    -p ProtectKernelModules=true -p ProtectKernelTunables=true -p RestrictSUIDSGID=true -p LimitCORE=0 -p UMask=0077 -p "InaccessiblePaths=/etc/erp /var/lib/erp-backup" \
    -p "StandardOutput=append:$WORK/server.log" -p "StandardError=append:$WORK/server.log" "$INSTANCE_ONLY_PORTS" -- "$BIN/postgres" -D "$WORK/server" "$@"
}
server_answers() { until pg psql -d postgres -qAtXc "select 1" > /dev/null 2>&1; do systemctl is-active -q "erp-restore-$I" || return 1; sleep 1; done; }
if [ -n "$AT" ]; then
  # Which copy holds that moment? The first one made after it: it holds the log until then, and names the base copies it knows; the last one that was ready by the moment is used. When that copy
  # lacks something (R-3877), the next complete one is better, if it still has the log since such a base copy.
  goal=latest exact="" from=latest
  if [ "$AT" != latest ]; then goal="$(date -u -d "$AT UTC" +%s)" exact="$(date -u -d "$AT UTC" '+%F %T.%6N')" from="$goal"; [[ "$exact" == *.000000 ]] || from=$((goal + 1)); fi
  store snapshots -q --host "erp-$I" --tag log --json > "$WORK/copies" || fail "the list of copies cannot be read"
  python3 -I -c 'import datetime, json, re, sys
goal, found = sys.argv[1], []
for s in json.load(sys.stdin) or []:
    at = int(datetime.datetime.fromisoformat(re.sub(r"\.\d+", "", s["time"]).replace("Z", "+00:00")).timestamp())
    found.append((at, s["id"], "incomplete" not in s["tags"], "no-base" not in s["tags"]))
found.sort()
if goal == "latest": take = [f for f in found if f[3]][-1:]
else:
    after = [f for f in found if f[0] >= int(goal)]
    take = after[:1]
    if take and not take[0][2]: take = [f for f in after if f[2] and f[3]][:1] + take
earlier = [f for f in found if take and f[0] < min(t[0] for t in take) and f[2] and f[3]][-1:]
print("end", found[-1][0] if found else 0, earlier[0][0] if earlier else 0)
for f in take: print(f[0], f[1])' "$from" < "$WORK/copies" > "$WORK/take"
  read -r _ reaches earlier < "$WORK/take"; [ "$reaches" != 0 ] || fail "there is no continuous copy of $I at the other place"
  [ "$(wc -l < "$WORK/take")" -gt 1 ] || fail "$([ "$goal" = latest ] && echo "no base copy is at the other place yet" || echo "the continuous copy reaches until $(date -u -d "@$reaches" '+%F %T') UTC, not further; --at latest takes the last moment it holds")"
  NOTED="/srv/erp-$I/copy-work" base=""
  while read -r at copy; do
    store dump -q "$copy" "$NOTED/bases" > "$WORK/bases"; store dump -q "$copy" "$NOTED/about" > "$WORK/about"
    base="$(awk -v goal="$([ "$goal" = latest ] && echo "$at" || echo "$goal")" '$3 <= goal' "$WORK/bases" | tail -1)"; [ -n "$base" ] || continue
    store ls -q "$copy" "/srv/erp-$I/log-out" > "$WORK/pieces"; ! grep -qF "/$(cut -d' ' -f4 <<< "$base").gz" "$WORK/pieces" || break
    base=""
  done < <(tail -n +2 "$WORK/take")
  # The list begins anew when the copy was switched on again, after a rebuild for example: between the last copy before that and the first base copy after it there is nothing.
  [ -n "$base" ] || fail "no base copy is as old as that moment$([ "$earlier" = 0 ] || date -u -d "@$earlier" '+; try --at "%F %T"')"
  read -r base_id began ready _ base_bytes <<< "$base"
  about() { sed -n "s/^$1=//p" "$WORK/about"; }
  size() { store stats -q --mode restore-size --json "$1" | sed -n 's/.*"total_size":\([0-9]*\).*/\1/p'; }
  need=$((base_bytes + $(size "$copy") * (REBUILD_TWICE + 1)))
  [ -z "$BRING" ] || need=$((need + base_bytes))
  instance_room "/srv/erp-$I" $((need + need / 10)) "the restore"
  echo "fetching the base copy of $(date -u -d "@$began" '+%F %H:%M') UTC and the log after it"
  store restore -q "$copy" --target "$WORK/out" > /dev/null
  FROM="$WORK/out$NOTED" LOG="$WORK/log"
  chmod 700 "$WORK/out"; mv "$WORK/out/srv/erp-$I/log-out" "$LOG"; chown -R "$DBUSER:" "$LOG" # the restore's own user reads the log; the rest stays root's
  install -d -m 700 -o "$DBUSER" -g "$DBUSER" "$WORK/server" "$WORK/socket"
  store dump -q "$base_id" /base.tar | pg tar -xf - -C "$WORK/server"
  pg "$BIN/pg_verifybackup" -n -q "$WORK/server" || fail "the base copy differs from its own list"
  echo "  ok    the base copy: $(pg find "$WORK/server" -type f | wc -l) files as on its own list"
  { echo "listen_addresses = ''"; echo "unix_socket_directories = '$WORK/socket'"; echo "port = 5432"; echo "shared_buffers = '128MB'"; echo "max_wal_size = '2GB'"; echo "archive_mode = off"; echo "hot_standby = off"; echo "autovacuum = off"
    echo "logging_collector = off"; echo "log_timezone = 'UTC'"; echo "timezone = 'UTC'"; echo "hba_file = '$WORK/server/restore_hba.conf'"; echo "ident_file = '$WORK/server/restore_ident.conf'"; echo "fsync = $([ "$REBUILD" = yes ] && echo on || echo off)"
    echo "restore_command = 'test -f \"$LOG/%f.gz\" && gzip -dc \"$LOG/%f.gz\" > \"%p\"'"; echo "recovery_target_action = 'promote'"
    [ "$goal" = latest ] || echo "recovery_target_time = '$exact UTC'"; } | pg tee "$WORK/server/postgresql.conf" > /dev/null
  echo "local all all trust" | pg tee "$WORK/server/restore_hba.conf" > /dev/null; pg touch "$WORK/server/restore_ident.conf" "$WORK/server/recovery.signal"
  pg mv "$WORK/server/postgresql.auto.conf" "$WORK/socket/auto.conf" 2> /dev/null || true # settings somebody made in the running server; they come back below
  export PGHOST="$WORK/socket" PGPORT=5432 PGUSER=postgres
  # What the server says about itself: the last work it found, to the fraction of the second, and whether it found the last piece of the log that is there. Whether that piece is the last one that
  # was written, only the copy itself knows.
  replayed() { local at; at="$(sed -n 's/.*last completed transaction was at log time \([0-9:. -]*\).*/\1/p' "$WORK/server.log" | tail -1)"; [ -z "$at" ] || date -u -d "$at UTC" '+%F %T.%6N'; }
  end() { local at; at="$(replayed)"; echo "${at:-$(date -u -d "@$began" '+%F %T')} UTC"; } # nothing after the base copy: what was confirmed when that one began is in it for certain
  whole() { [ "$(sed -n 's/.*restored log file "\([0-9A-F]\{24\}\)".*/\1/p' "$WORK/server.log" | sort | tail -1)" = "$(find "$LOG" -name '*.gz' -printf '%f\n' | grep -oE '^[0-9A-F]{24}' | sort | tail -1)" ]; }
  complete() { [ "$(about complete)" = yes ]; }
  missing() { fail "$(complete && echo "a piece of the log is missing" || echo "work before that moment is missing in the copy ($(about lacks))"): it reaches until $(end) only. Take that moment with --at"; }
  # It lets nobody in before it has replayed everything; when it cannot, it ends.
  server_start
  if ! server_answers && grep -q "recovery ended before configured recovery target was reached" "$WORK/server.log"; then
    # The log ends before that moment. Either nothing was written in between (the copy is complete), or work is missing; then only the moment it does reach is taken.
    { complete && whole; } || [ "$(replayed)" = "$exact" ] || missing
    pg sed -i '/^recovery_target_time/d' "$WORK/server/postgresql.conf"; server_start
  fi
  server_answers || { grep -E "FATAL|PANIC|ERROR" "$WORK/server.log" | tail -3 >&2; fail "the log could not be replayed"; }
  [ "$(pg psql -d postgres -qAtXc "select pg_is_in_recovery()")" = f ] || fail "the server is still replaying"
  MOMENT="$AT UTC"
  if [ "$goal" = latest ]; then # without a goal the server is content with whatever it finds
    if complete; then whole || missing; MOMENT="$(date -u -d "@$at" '+%F %T') UTC"
    else MOMENT="$(end)"; echo "  NOTE  the last copy lacks something ($(about lacks)): what was confirmed after $MOMENT is not in it"; fi
  fi
  echo "  ok    the log was replayed until $MOMENT; $([ -n "$(replayed)" ] && echo "the last work in it was confirmed at $(replayed) UTC" || echo "nothing was written after the base copy")"
  CONTROL="$(about control)"
  instance_guest_begin
  instance_databases "$CONTROL" "$BRING" > "$WORK/databases" || fail "a database that is needed cannot be opened as of $MOMENT; take a moment before or after it"
  while read -r db; do
    [[ "$db" =~ ^[a-z_][a-z0-9_]*$ ]] || fail "a database has an unusual name"
    instance_guest_for "$db" || fail "$db: nobody may read it"
    as_guest pg_dump -d "$db" -Fc -Z0 < /dev/null > /dev/null || fail "$db cannot be read in full"
    echo "  ok    $db: read in full"
  done < "$WORK/databases"
else
noted="$(store dump -q --host "erp-$I" --tag complete "$SNAP" "/srv/erp-$I/backup-work/about" | sed -n 's/^bytes=//p')"
fetched="$(store stats -q --host "erp-$I" --tag complete --mode restore-size --json "$SNAP" | sed -n 's/.*"total_size":\([0-9]*\).*/\1/p')"
[[ "$noted" =~ ^[0-9]+$ && "$fetched" =~ ^[0-9]+$ ]] || fail "this is no complete backup of $I"
instance_room "/srv/erp-$I" $((fetched * (REBUILD_TWICE + 1) + noted * 11 / 10)) "the restore"
echo "fetching $SNAP"
store restore -q "$SNAP" --host "erp-$I" --tag complete --target "$WORK/out"
FROM="$WORK/out/srv/erp-$I/backup-work"
[ -f "$FROM/about" ] || fail "this is no complete backup of $I"
about() { sed -n "s/^$1=//p" "$FROM/about"; }
echo "backup of $(about taken), release $(about release)"

if [ "$TRIAL" = yes ]; then
  install -d -m 700 -o "$DBUSER" -g "$DBUSER" "$WORK/server" "$WORK/socket"
  pg "$BIN/initdb" -D "$WORK/server" --username postgres --auth-local trust --auth-host reject --locale C.UTF-8 -E UTF8 > /dev/null
  export PGHOST="$WORK/socket" PGPORT=5432 PGUSER=postgres
  server_start -c listen_addresses= -c "unix_socket_directories=$WORK/socket" -c shared_buffers=128MB -c fsync=off -c autovacuum=off
  server_answers || { tail -3 "$WORK/server.log" >&2; fail "the temporary database server did not start"; }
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
  CONTROL="$(about control)"
fi

# The secret store must open with the key of the settings file, and hold something of every customer: without it the files and the encrypted fields cannot be read.
instance_guest_for "$CONTROL" || fail "the control database cannot be read"
as_guest psql -d "$CONTROL" -qAtXc "select t.code from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id where d.env_type = 'production' and d.status <> 'provisioning' order by 1" > "$WORK/customers"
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

if [ -n "$AT" ]; then
  # Every page of every table once more, with the server at rest.
  if [ -z "$BRING" ]; then
    instance_guest_end # not among the logins that come back
    systemctl stop "erp-restore-$I" && pg "$BIN/pg_checksums" --check -D "$WORK/server" > /dev/null || fail "a page of the restored server is damaged"
    echo "  ok    every page has the right checksum"
  fi
fi
if [ -n "$BRING" ]; then
  grep -qx "$BRING" "$WORK/databases" || fail "there was no database $BRING at that moment"
  live() { PGHOST="$LIVE" PGPORT="$PORT" PGUSER=postgres instance_as "$DBUSER" "$@"; }
  copy="erp_r_${BRING#erp_t_}"; copy="${copy:0:45}_$(date -u +%Y%m%d%H%M%S)"
  owner="$(pg psql -d postgres -qAtXc "select pg_get_userbyid(datdba) from pg_database where datname = '$BRING'")"
  live psql -d postgres -qX -v ON_ERROR_STOP=1 -v copy="$copy" -v owner="$owner" <<< 'create database :"copy" owner :"owner" template template0; revoke all on database :"copy" from public;'
  instance_guest_for "$BRING" || fail "$BRING: nobody may read it"
  # Two servers, two logins: the one of the restored server reads, one of the server in service writes.
  bring() { (
    export PGHOST="$LIVE" PGPORT="$PORT"; GUEST="" GUEST_OWNER=""; trap instance_guest_end EXIT
    instance_guest_begin && instance_guest_for "$copy" < /dev/null && as_guest pg_restore -d "$copy" --role="$GUEST_OWNER" --exit-on-error
  ); }
  as_guest pg_dump -d "$BRING" -Fc -Z1 | bring || { live psql -d postgres -qXc "drop database \"$copy\""; fail "$BRING could not be brought back; nothing was left behind"; }
  echo "$BRING as of $MOMENT stands beside the one in service as $copy. The customer still works on the present one; to change over: docs/runbooks/single-server-ubuntu.md, step 8b"
fi
if [ "$TRIAL" = yes ]; then
  install -d -m 755 /var/lib/erp-backup; date +%s > "/var/lib/erp-backup/$I.trial$([ -z "$AT" ] || echo -continuous)"
  echo "trial restore of $I passed${MOMENT:+, as of $MOMENT}; nothing in service was touched"
else
  if [ -n "$AT" ]; then # the whole server comes back, not database by database
    pg rm -f "$WORK/server/postgresql.conf" "$WORK/server/restore_hba.conf" "$WORK/server/restore_ident.conf"
    [ ! -e "$WORK/socket/auto.conf" ] || pg mv "$WORK/socket/auto.conf" "$WORK/server/postgresql.auto.conf"
    sync -f "$WORK"; systemctl stop "postgresql@16-$I"; rm -rf "/srv/erp-$I/db"; mv "$WORK/server" "/srv/erp-$I/db"; systemctl start "postgresql@16-$I"
    export PGHOST="$LIVE" PGPORT="$PORT"
    for _ in $(seq 1 60); do pg psql -d postgres -qAtXc "select 1" > /dev/null 2>&1 && break; sleep 1; done
    instance_guest_begin; { instance_guest_for "$CONTROL" && [ "$(as_guest psql -d "$CONTROL" -qAtXc "select 1")" = 1 ]; } || fail "the restored database server does not start: /srv/erp-$I/log/postgresql.log"
    pw="$(setting ERP_PG_ADMIN_PASSWORD)"; pg psql -d postgres -qX -v ON_ERROR_STOP=1 <<< "alter role postgres password '${pw//\'/\'\'}';" # the settings file is newer than the copy, perhaps
  fi
  id "erp-$I" > /dev/null 2>&1 || useradd --system --user-group --no-create-home --home-dir "$STATE" --shell /usr/sbin/nologin "erp-$I"
  install -d -m 700 "$STATE" "$(dirname "$SECRETS")" "$FILES"
  cp "$FROM/secret-store.json" "$SECRETS"; chmod 600 "$SECRETS"
  [ ! -d "$WORK/out$(about files)" ] || cp -a "$WORK/out$(about files)/." "$FILES/"
  chown -R "erp-$I:" "$STATE" "$(dirname "$SECRETS")" "$FILES"
  echo "$I" > "$CONF/installed"
  taken="$(about taken)"; [ -z "$AT" ] || taken="$MOMENT; switch the continuous copy on again afterwards (continuous.sh --start yes)"
  echo "$I is back as of $taken. Now, with release $(about release): deploy/install.sh --profile <as before> --env $CONF/erp.env --generate-keys yes --start yes"
fi
