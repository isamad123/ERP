#!/usr/bin/env bash
# The continuous copy of ONE installation at another provider, encrypted before it leaves the machine (CR-240, R-3390 to R-3393; docs/runbooks/single-server-ubuntu.md, step 8a). As root.
#
#   deploy/server/continuous.sh --instance prod --start yes [--base-at 23:15] [--mail prod]      switches it on: first base copy now, then a copy every 5 minutes and a base copy every day (UTC);
#                                                                                                --mail: the installation whose mail relay sends the alarm when the copy stops
#   deploy/server/continuous.sh --instance prod --stop yes                                       ends it; what lies at the other place stays
#   deploy/server/continuous.sh --instance prod --run copy|base                                  what the timers run
#
# Settings: /etc/erp/<name>/backup.env, RESTIC_REPOSITORY_CONTINUOUS: a place of its own; the login and the password are those of the daily backup.
# A copy: the database server closes the open piece of its log; the pieces since the base copy before the last one, the files and the secret store go out. Every moment of the last 14 days can be
# brought back (restore.sh --at). The keys that open the secret store are not in it, as with the daily backup.
# When the other place does not answer, the pieces wait on this machine, at most 10 GB of them (keep-log); after that they are thrown away, and a new base copy is made by itself.
set -euo pipefail; umask 022; export TZ=UTC
. "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
SELF="$(realpath "$0")" HERE="$(cd "$(dirname "$0")/.." && pwd)"
I="" START=no STOP=no RUN="" BASE_AT=23:15 MAIL=""
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || { echo "$1 needs a value" >&2; exit 1; }
  case "$1" in --instance) I="$2" ;; --start) START="$2" ;; --stop) STOP="$2" ;; --run) RUN="$2" ;; --base-at) BASE_AT="$2" ;; --mail) MAIL="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2
done
fail() { echo "continuous copy of $I failed: $*" >&2; exit 2; }
[ "$(id -u)" = 0 ] || fail "run it as root"
[ "$I" != - ] && instance_exists "$I" || fail "there is no installation '$I' on this machine"
CONF="/etc/erp/$I" OUT="/srv/erp-$I/log-out" NOTES="/var/lib/erp-backup/$I.continuous" LAST="/var/lib/erp-backup/$I.copy" SOCKET="/run/erp-$I-db" DBUSER="erp-$I-db"
# After erp.conf in the alphabet: the server takes the last word.
PGCONF="/etc/postgresql/16/$I/conf.d/z-erp-continuous.conf"
export PGHOST="$SOCKET" PGPORT="$(instance_cp_field "$I" Port)" PGUSER=postgres PGCONNECT_TIMEOUT=10
cd /
# As the server's own system user, never as root: what stands in a database can make such a program start others.
sql() { timeout 90 runuser -u "$DBUSER" -- psql -d postgres -qAtX -v ON_ERROR_STOP=1 -c "$1"; }
unit() { # name, description, what to run
  # Through the unit of the API the job always uses the release in service, also after an upgrade.
  printf '%s\n' "[Unit]" "Description=ERP: $2" "[Service]" "Type=oneshot" "ExecStart=/bin/bash -c 'exec \"\$(dirname \"\$(sed -n s/^WorkingDirectory=//p $INSTANCE_UNITS/erp-api-$I.service)\")/deploy/server/$3'" \
    > "$INSTANCE_UNITS/$1.service"
}
timer() { printf '%s\n' "[Unit]" "Description=ERP: $2" "[Timer]" "OnCalendar=$3" "AccuracySec=5" "$4" "[Install]" "WantedBy=timers.target" > "$INSTANCE_UNITS/$1.timer"; }
CLOCK='^([01][0-9]|2[0-3]):[0-5][0-9]$'

if [ "$STOP" = yes ]; then
  systemctl disable -q --now "erp-copy-$I.timer" "erp-base-$I.timer" 2> /dev/null || true
  systemctl stop "erp-copy-$I.service" "erp-base-$I.service" 2> /dev/null || true
  for run in copy base; do exec 9> "/run/erp-$run-$I.lock"; flock -w 120 9 || fail "a $run is still running; the timers are off, run this again when it has ended"; done
  rm -f "$PGCONF"; sql "select pg_reload_conf()" > /dev/null || fail "the timers are off, but the database server does not answer: it reads its settings at the next start"
  rm -rf "$LAST" "$NOTES"; rm -f "$OUT"/*.gz "$OUT/gap"
  echo "no continuous copy of $I any more; what lies at the other place stays"; exit 0
fi

if [ "$START" = yes ]; then
  [[ "$BASE_AT" =~ $CLOCK ]] || fail "--base-at is a time like 23:15 (UTC)"
  instance_own_store "$I" RESTIC_REPOSITORY_CONTINUOUS || fail "fill in $CONF/backup.env first"
  [ -z "$MAIL" ] || { [ "$MAIL" != - ] && instance_exists "$MAIL"; } || fail "--mail names an installation"
  [ -d "$OUT" ] && systemctl cat "postgresql@16-$I" | grep -q "^ReadWritePaths=.* $OUT" || fail "this place was made by an older release: run instance.sh of this release for $I again (it keeps everything), restart postgresql@16-$I and its two hosts in the evening"
  grep -q "^local replication postgres " "/etc/postgresql/16/$I/pg_hba.conf" || echo "local replication postgres peer map=erp" >> "/etc/postgresql/16/$I/pg_hba.conf" # only through the socket, only root and the server's own user
  install -m 755 -o root -g root "$HERE/server/keep-log" "$INSTANCE_KEEP_LOG.new"; mv -f "$INSTANCE_KEEP_LOG.new" "$INSTANCE_KEEP_LOG"
  { [ -e "$PGCONF" ] && cat "$PGCONF" || printf '%s\n' "# Written by continuous.sh (CR-240). 10000 = so many MB may wait here while the other place does not answer; to change it: edit, then systemctl reload postgresql@16-$I." \
      "archive_mode = on" "archive_command = '$INSTANCE_KEEP_LOG $OUT 10000 \"%p\" %f'" "archive_timeout = '10min'"; } > "$PGCONF.new"; mv "$PGCONF.new" "$PGCONF"; chown "$DBUSER:" "$PGCONF"
  sql "select pg_reload_conf()" > /dev/null || fail "the database server does not answer"; sleep 1
  [ "$(sql "show archive_mode")" = on ] || fail "the database server needs one restart before it keeps its log: in the evening, systemctl restart postgresql@16-$I erp-api-$I erp-worker-$I; then run this again"
  [[ "$(sql "show archive_command")" == "$INSTANCE_KEEP_LOG $OUT "* ]] || fail "another setting of the database server wins over $PGCONF: look for archive_command in /etc/postgresql/16/$I and in ALTER SYSTEM"
  install -d -m 700 "$NOTES"; [ -e "$NOTES/bases" ] || touch "$NOTES/broken" # until the first base copy there is nothing to go back to
  "$SELF" --instance "$I" --run base; "$SELF" --instance "$I" --run copy
  unit "erp-copy-$I" "continuous copy of $I" "continuous.sh\" --instance $I --run copy"; timer "erp-copy-$I" "continuous copy of $I" "*:0/5" "Persistent=true"
  unit "erp-base-$I" "daily base copy of $I" "continuous.sh\" --instance $I --run base"; timer "erp-base-$I" "daily base copy of $I" "*-*-* $BASE_AT:00 UTC" "Persistent=true"
  systemctl daemon-reload; systemctl enable -q --now "erp-copy-$I.timer" "erp-base-$I.timer"
  echo "continuous copy of $I: every 5 minutes, with a base copy every day at $BASE_AT UTC. Now prove it: restore.sh --instance $I --trial yes --at latest"
  if [ -n "$MAIL" ]; then "$HERE/server/check.sh" --watch yes --schedule yes --mail "$MAIL"
  elif [ ! -e "$INSTANCE_UNITS/erp-watch.timer" ]; then echo "NOTE: nobody is told yet when it stops: check.sh --watch yes --schedule yes --mail <installation>"; fi
  exit 0
fi

case "$RUN" in copy) limit=1800 ;; base) limit=21600 ;; *) fail "say --start yes, --stop yes, --run copy or --run base" ;; esac
[ -d "$NOTES" ] || fail "it is not switched on (--start yes)"
if [ -z "${ERP_IN_SLICE:-}" ]; then
  instance_own_store "$I" RESTIC_REPOSITORY_CONTINUOUS || fail "nothing was copied"
  # Behind everything people do: the lowest share of processor and disk. A run that hangs is ended, and the alarm sees that the last copy is old.
  instance_apart "$I" -p "RuntimeMaxSec=$limit" -p MemoryMax=1500M -p CPUWeight=10 -p IOWeight=10 "$SELF" --instance "$I" --run "$RUN"; exit
fi
# A copy waits for the one before it: whoever asks for a copy now wants the work of now in it. A second base copy is not needed.
exec 9> "/run/erp-$RUN-$I.lock"
if [ "$RUN" = copy ]; then flock -w 900 9 || fail "the copy before this one has not ended for 15 minutes"; else flock -n 9 || { echo "a base copy is being made already"; exit 0; }; fi
set -a; . "$CONF/backup.env"; set +a
export RESTIC_REPOSITORY="$RESTIC_REPOSITORY_CONTINUOUS" RESTIC_CACHE_DIR="/var/cache/erp-backup-$I" RESTIC_PROGRESS_FPS=0.01 GOGC=20 GOMAXPROCS=2
FILES="$(instance_value "$I" Files__Root)"; SECRETS="$(instance_value "$I" ERP_SECRETS_FILE)"
R=(restic -q --retry-lock 15m)

if [ "$RUN" = base ]; then
  if ! restic -q cat config > /dev/null 2>&1; then
    [ ! -s "$NOTES/bases" ] || fail "the other place does not answer"
    restic init -q || fail "the other place does not answer"
  fi
  touch "$NOTES/trying"; if [ -e "$OUT/gap" ]; then touch "$NOTES/broken"; rm -f "$OUT/gap"; fi
  began="$(date +%s)" first="$(sql "select pg_walfile_name(pg_current_wal_lsn())")"; [[ "$first" =~ ^[0-9A-F]{24}$ ]] || fail "the database server does not answer"
  # Read by the server's own program, which also checks every page's checksum, and stored without lying down on this disk. The log it needs goes out with the copies. A copy cut short is stored,
  # too, but nobody ever uses it: only what is noted in "bases" counts.
  runuser -u "$DBUSER" -- /usr/lib/postgresql/16/bin/pg_basebackup -D - -Ft -X none --checkpoint=fast -l "ERP base copy" 2> "$NOTES/base.log" \
    | restic --retry-lock 15m backup --json --host "erp-$I" --tag base --stdin --stdin-filename base.tar > "$NOTES/base.json" || { tail -3 "$NOTES/base.log" >&2; fail "the base copy was cut short"; }
  id="$(tail -1 "$NOTES/base.json" | sed -n 's/.*"snapshot_id":"\([0-9a-f]*\)".*/\1/p')"; [ -n "$id" ] || fail "the other place gave no name to the base copy"
  [ ! -e "$OUT/gap" ] || fail "log was thrown away meanwhile; the next copy asks for a new base copy"
  # id, begun, usable from, first piece of the log it needs, bytes
  { [ ! -e "$NOTES/bases" ] || awk -v old=$((began - 16 * 86400)) '$2 > old' "$NOTES/bases"; echo "$id $began $(date +%s) $first $(tail -1 "$NOTES/base.json" | sed -n 's/.*"total_bytes_processed":\([0-9]*\).*/\1/p')"; } > "$NOTES/bases.new"
  mv "$NOTES/bases.new" "$NOTES/bases"; rm -f "$NOTES/broken" "$NOTES/trying"
  echo "base copy of $I done in $(($(date +%s) - began)) s"
  "${R[@]}" forget --host "erp-$I" --group-by host,tags --tag base --keep-within 16d
  # After three days one copy an hour is enough: each holds all the log since the base copy before the last one, so no moment is lost.
  "${R[@]}" forget --host "erp-$I" --group-by host,tags --tag log --keep-within 3d --keep-within-hourly 16d
  # Cleaning locks the place; in bites, so that the copies wait some minutes at most.
  if [ "$(date -u +%u)" = 7 ]; then "${R[@]}" prune --max-unused 10% --max-repack-size 2G; restic -q --no-lock check; fi
  exit 0
fi

# --run copy. The moment noted is the one before the open piece of the log is closed: everything confirmed until then is in this copy.
moment="$(date +%s)" complete=yes
if last="$(sql "select pg_walfile_name(pg_switch_wal() - 1)")" && [[ "$last" =~ ^[0-9A-F]{24}$ ]]; then
  for _ in $(seq 1 120); do [ ! -e "$OUT/$last.gz" ] && [ ! -e "$OUT/gap" ] || break; sleep 0.5; done
  # Nothing was written since the last copy: the piece named was carried, and perhaps dropped, long ago.
  [ -e "$OUT/$last.gz" ] || [ "$last" = "$(cat "$NOTES/last" 2> /dev/null)" ] || complete="its last piece of the log was not handed over within a minute"
else complete="the database server does not answer"; fi
[ ! -e "$OUT/gap" ] || touch "$NOTES/broken"
WORK="$NOTES/work"; rm -rf "$WORK"; install -d -m 700 "$WORK"; trap 'rm -rf "$WORK"' EXIT
for folder in "$FILES" "$(dirname "$SECRETS")"; do [ -d "$folder" ] && [ ! -L "$folder" ] || fail "$folder is not an ordinary folder"; done
runuser -u "erp-$I" -- cat "$SECRETS" > "$WORK/secret-store.json" # as its owner: root would follow a link to anywhere
cp "$NOTES/bases" "$WORK/bases" 2> /dev/null || : > "$WORK/bases"
{ echo "instance=$I"; echo "moment=$moment"; echo "release=$(cat "$(instance_release "$I")/VERSION")"; echo "control=$(instance_cp_field "$I" Database)"; echo "files=$FILES"; } > "$WORK/about"
find "$OUT" -maxdepth 1 -type f -name '*.gz' -printf '%f\n' > "$NOTES/sent"
send() { "${R[@]}" backup --host "erp-$I" --tag log --time "$(date -d "@$moment" '+%F %T')" --exclude '.*.tmp' "$WORK" "$OUT" "$FILES"; }
send || { [ $? = 3 ] && send; } || fail "the other place did not take the copy" # 3 = a file went away while it was read: once more
# What no moment needs any more goes: pieces before the last base copy but one. What came meanwhile stays; the lists of the timelines (.history) stay.
if [ "$(wc -l < "$WORK/bases")" -ge 2 ]; then
  keep="$(tail -2 "$WORK/bases" | awk 'NR == 1 {print $4}')"
  while read -r name; do if [[ "$name" =~ ^[0-9A-F]{24}[.] ]] && [[ "${name:0:24}" < "$keep" ]]; then rm -f "$OUT/$name"; fi; done < "$NOTES/sent"
fi
if [ -e "$NOTES/broken" ]; then
  echo "the log has a gap, or there is no base copy yet: a new base copy is needed"
  [ -n "$(find "$NOTES/trying" -mmin -60 2> /dev/null)" ] || systemctl start --no-block "erp-base-$I.service" 2> /dev/null || true # one an hour at most
  exit 0
fi
[ "$complete" = yes ] || fail "$complete; the files and the log until then were copied"
echo "$last" > "$NOTES/last"; echo "$moment" > "$LAST"
