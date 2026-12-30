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
# Another place later: fill it in and say --start yes again; a list of base copies belongs to one place.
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
pg() { instance_as "$DBUSER" "$@"; }
sql() { pg timeout 90 psql -d postgres -qAtX -v ON_ERROR_STOP=1 -c "$1"; }
store() { instance_store "$I" RESTIC_REPOSITORY_CONTINUOUS "$@"; } # the storage's login and password go nowhere else
place() { (. "$CONF/backup.env"; printf '%s' "$RESTIC_REPOSITORY_CONTINUOUS") | sha256sum | cut -d' ' -f1; }
unit() { # name, description, what to run
  # Through the unit of the API the job always uses the release in service, also after an upgrade.
  printf '%s\n' "[Unit]" "Description=ERP: $2" "[Service]" "Type=oneshot" "ExecStart=/bin/bash -c 'exec \"\$(dirname \"\$(sed -n s/^WorkingDirectory=//p $INSTANCE_UNITS/erp-api-$I.service)\")/deploy/server/$3'" \
    > "$INSTANCE_UNITS/$1.service"
}
timer() { printf '%s\n' "[Unit]" "Description=ERP: $2" "[Timer]" "OnCalendar=$3" "AccuracySec=5" "$4" "[Install]" "WantedBy=timers.target" > "$INSTANCE_UNITS/$1.timer"; }
nobody_runs() { local run; for run in copy base; do exec 9> "/run/erp-$run-$I.lock"; flock -w 120 9 || fail "a $run is still running; $1"; done; exec 9>&-; }
CLOCK='^([01][0-9]|2[0-3]):[0-5][0-9]$'

if [ "$STOP" = yes ]; then
  systemctl disable -q --now "erp-copy-$I.timer" "erp-base-$I.timer" 2> /dev/null || true
  systemctl stop "erp-copy-$I.service" "erp-base-$I.service" 2> /dev/null || true
  nobody_runs "the timers are off, run this again when it has ended"
  # The file stays: without it a place made by an older release would keep every piece on the database's own disk (R-3743).
  instance_pg_conf "$I" || fail "the timers are off, but the database server still keeps its log"
  printf '%s\n' "# Written by continuous.sh: switched off, nothing is kept (CR-240)." "archive_mode = on" "archive_command = '/bin/true'" > "$PGCONF"; chown "root:$DBUSER" "$PGCONF"; chmod 640 "$PGCONF"
  sql "select pg_reload_conf()" > /dev/null || fail "the timers are off, but the database server does not answer: it reads its settings at the next start"
  rm -rf "$LAST" "$NOTES"; rm -f "$OUT"/*.gz "$OUT/gap"
  echo "no continuous copy of $I any more; what lies at the other place stays"; exit 0
fi

if [ "$START" = yes ]; then
  [[ "$BASE_AT" =~ $CLOCK ]] || fail "--base-at is a time like 23:15 (UTC)"
  instance_own_store "$I" RESTIC_REPOSITORY_CONTINUOUS || fail "look at $CONF/backup.env first"
  [ -z "$MAIL" ] || { [ "$MAIL" != - ] && instance_exists "$MAIL"; } || fail "--mail names an installation"
  [ -d "$OUT" ] && [[ "$(systemctl cat "postgresql@16-$I")" == *" $OUT"* ]] || fail "this place was made by an older release: run instance.sh of this release for $I again (it keeps everything), restart postgresql@16-$I and its two hosts in the evening"
  if ! said="$(store cat config 2>&1 > /dev/null)"; then
    [ "$(cat "$NOTES/place" 2> /dev/null)" != "$(place)" ] && store init -q || fail "the other place cannot be opened: $(tail -1 <<< "$said")"
  fi
  if [ -d "$NOTES" ] && [ "$(cat "$NOTES/place" 2> /dev/null)" != "$(place)" ]; then nobody_runs "run this again when it has ended"; rm -rf "$NOTES" "$LAST"; fi # another place holds none of the base copies on the list
  instance_pg_conf "$I" || fail "the settings of the database server"
  hba="/etc/postgresql/16/$I/pg_hba.conf"
  grep -q "^local replication postgres " "$hba" || echo "local replication postgres peer map=erp" >> "$hba" # only through the socket, only root and the server's own user
  install -m 755 -o root -g root "$HERE/server/keep-log" "$INSTANCE_KEEP_LOG.new"; mv -f "$INSTANCE_KEEP_LOG.new" "$INSTANCE_KEEP_LOG"
  if ! grep -qs "$INSTANCE_KEEP_LOG" "$PGCONF"; then
    printf '%s\n' "# Written by continuous.sh (CR-240). 10000 = so many MB may wait here while the other place does not answer; to change it: edit, then systemctl reload postgresql@16-$I." \
      "archive_mode = on" "archive_command = '$INSTANCE_KEEP_LOG $OUT 10000 \"%p\" %f'" "archive_timeout = '10min'" > "$PGCONF"; chown "root:$DBUSER" "$PGCONF"; chmod 640 "$PGCONF"
  fi
  sql "select pg_reload_conf()" > /dev/null || fail "the database server does not answer"; sleep 1
  [ "$(sql "show archive_mode")" = on ] || fail "the database server needs one restart before it keeps its log: in the evening, systemctl restart postgresql@16-$I erp-api-$I erp-worker-$I; then run this again"
  [[ "$(sql "show archive_command")" == "$INSTANCE_KEEP_LOG $OUT "* ]] || fail "another setting of the database server wins over $PGCONF: look for archive_command in /etc/postgresql/16/$I and in ALTER SYSTEM"
  install -d -m 755 /var/lib/erp-backup; install -d -m 700 "$NOTES"; [ -s "$NOTES/bases" ] || echo "there is no base copy yet" > "$NOTES/broken" # until then there is nothing to go back to
  place > "$NOTES/place"; [ -e "$NOTES/started" ] || date +%s | tee "$NOTES/started" > "$NOTES/cleaned"
  # Before the first copy, which takes as long as the files need to travel: whatever happens to this window, the timers go on (R-3746).
  unit "erp-copy-$I" "continuous copy of $I" "continuous.sh\" --instance $I --run copy"; timer "erp-copy-$I" "continuous copy of $I" "*:0/5" "Persistent=true"
  unit "erp-base-$I" "daily base copy of $I" "continuous.sh\" --instance $I --run base"; timer "erp-base-$I" "daily base copy of $I" "*-*-* $BASE_AT:00 UTC" "Persistent=true"
  systemctl daemon-reload; systemctl enable -q --now "erp-copy-$I.timer" "erp-base-$I.timer"
  if [ -n "$MAIL" ]; then "$HERE/server/check.sh" --watch yes --schedule yes --mail "$MAIL"
  elif [ ! -e "$INSTANCE_UNITS/erp-watch.timer" ]; then echo "NOTE: nobody is told yet when it stops: check.sh --watch yes --schedule yes --mail <installation>"; fi
  [ "$(instance_value "$I" Files__Store)" != s3 ] || echo "NOTE: the files of $I lie in the bucket $(instance_value "$I" Files__S3__Bucket) and are not in this copy: let that provider keep versions of them"
  echo "the first base copy and the first copy begin; when this window is closed, the timers go on with them"
  "$SELF" --instance "$I" --run base; "$SELF" --instance "$I" --run copy
  echo "continuous copy of $I: every 5 minutes, with a base copy every day at $BASE_AT UTC. Now prove it: restore.sh --instance $I --trial yes --at latest"
  exit 0
fi

# The first copy, and one after a long silence, may take hours: all files travel, or the work of the silence.
now="$(date +%s)" limit=21600; [ "$RUN" != copy ] || [ $((now - $(cat "$LAST" 2> /dev/null || echo 0))) -gt 3600 ] || limit=1800
case "$RUN" in copy|base) ;; *) fail "say --start yes, --stop yes, --run copy or --run base" ;; esac
[ -d "$NOTES" ] || fail "it is not switched on (--start yes)"
if [ -z "${ERP_IN_SLICE:-}" ]; then
  instance_own_store "$I" RESTIC_REPOSITORY_CONTINUOUS || fail "nothing was copied"
  [ "$(cat "$NOTES/place" 2> /dev/null)" = "$(place)" ] || fail "$CONF/backup.env names another place than before: --start yes begins there"
  # Behind everything people do: the lowest share of processor and disk. A run that hangs is ended, and the alarm sees that the last copy is old. Waiting for the run before counts, too.
  instance_apart "$I" -p "RuntimeMaxSec=$((limit * 2))" -p MemoryMax=1500M -p CPUWeight=10 -p IOWeight=10 "$SELF" --instance "$I" --run "$RUN"; exit
fi
# A copy waits for the one before it: whoever asks for a copy now wants the work of now in it. A second base copy is not needed.
exec 9> "/run/erp-$RUN-$I.lock"
if [ "$RUN" = copy ]; then flock -w "$limit" 9 || fail "the copy before this one does not end"; else flock -n 9 || { echo "a base copy is being made already"; exit 0; }; fi
FILES="$(instance_value "$I" Files__Root)"
R=(store -q --retry-lock 15m)
WORK="/srv/erp-$I/copy-work" # on the installation's own disk (R-3745)
[ "$RUN" = copy ] || WORK="/srv/erp-$I/base-work"
rm -rf "$WORK"; install -d -m 700 "$WORK"; trap 'rm -rf "$WORK"' EXIT
# A run that was cut short, by a restart of the machine for example, leaves its lock there; from then on nothing could be cleaned (R-3742). Only locks go whose program is dead.
store -q unlock || fail "the other place does not answer"
noted() { flock 7; "$@"; } 7> "$NOTES/lock" # the list of base copies is changed by one run at a time

if [ "$RUN" = base ]; then
  read -r size free < <(df -B1 --output=size,avail "$OUT" | tail -1); [ $((free * 10)) -ge "$size" ] || fail "less than a tenth of the disk is free: the log would be thrown away again. Make room first (the runbook, step 12)"
  [ ! -e "$OUT/gap" ] || { echo "log was thrown away: the next copy carries off what waits, and then starts a new base copy by itself"; exit 0; }
  date +%s > "$NOTES/trying"
  # + 1: exactly between two pieces PostgreSQL names the one before, which nobody needs any more; the restore looks for this one (R-3877).
  began="$(date +%s)" first="$(sql "select pg_walfile_name(pg_current_wal_lsn() + 1)")"; [[ "$first" =~ ^[0-9A-F]{24}$ ]] || fail "the database server does not answer"
  # Read by the server's own program, which also checks every page's checksum, and stored without lying down on this disk. The log it needs goes out with the copies. A copy cut short is stored,
  # too, but nobody ever uses it: only what is noted in "bases" counts.
  pg /usr/lib/postgresql/16/bin/pg_basebackup -D - -Ft -X none --checkpoint=fast -l "ERP base copy" 2> "$WORK/base.log" \
    | store --retry-lock 15m backup --json --host "erp-$I" --tag base --stdin --stdin-filename base.tar > "$WORK/base.json" || { tail -3 "$WORK/base.log" >&2; fail "the base copy was cut short"; }
  id="$(tail -1 "$WORK/base.json" | sed -n 's/.*"snapshot_id":"\([0-9a-f]*\)".*/\1/p')"; [ -n "$id" ] || fail "the other place gave no name to the base copy"
  add_base() {
    [ ! -e "$OUT/gap" ] && [ "$(cat "$NOTES/gapped" 2> /dev/null || echo 0)" -lt "$began" ] || fail "log was thrown away meanwhile; the next copy asks for a new base copy"
    # id, begun, usable from, first piece of the log it needs, bytes
    { [ ! -e "$NOTES/bases" ] || awk -v old=$((began - 16 * 86400)) '$2 > old' "$NOTES/bases"; echo "$id $began $(date +%s) $first $(tail -1 "$WORK/base.json" | sed -n 's/.*"total_bytes_processed":\([0-9]*\).*/\1/p')"; } > "$NOTES/bases.new"
    mv "$NOTES/bases.new" "$NOTES/bases"; rm -f "$NOTES/broken" "$NOTES/trying"
  }
  noted add_base
  echo "base copy of $I done in $(($(date +%s) - began)) s"
  "${R[@]}" forget --host "erp-$I" --group-by host --tag base --keep-within 16d
  # After three days one copy an hour is enough: each holds the log since a base copy at least two hours older than the last one, so no moment is lost. A copy after which pieces were dropped
  # early ("kept") stays for the whole time.
  "${R[@]}" forget --host "erp-$I" --group-by host --tag log --keep-tag kept --keep-within 3d --keep-within-hourly 16d
  old="$(store -q snapshots --host "erp-$I" --tag kept --json | python3 -I -c 'import datetime, json, re, sys
for s in json.load(sys.stdin) or []:
    at = datetime.datetime.fromisoformat(re.sub(r"\.\d+", "", s["time"]).replace("Z", "+00:00")).timestamp()
    if at < int(sys.argv[1]): print(s["id"])' $((began - 16 * 86400)))"
  # shellcheck disable=SC2086
  [ -z "$old" ] || "${R[@]}" forget $old
  # Cleaning locks the place; in bites, so that the copies wait some minutes at most.
  if [ "$(date -u +%u)" = 7 ] || [ $((began - $(cat "$NOTES/cleaned" 2> /dev/null || echo 0))) -gt 604800 ]; then "${R[@]}" prune --max-unused 10% --max-repack-size 2G; date +%s > "$NOTES/cleaned"; store -q --no-lock check; fi
  exit 0
fi

# --run copy. The moment noted is the one before the open piece of the log is closed: everything confirmed until then is in this copy.
moment="$(date +%s)" complete=yes
if last="$(sql "select pg_walfile_name(pg_switch_wal() - 1)")" && [[ "$last" =~ ^[0-9A-F]{24}$ ]]; then
  for _ in $(seq 1 120); do [ ! -e "$OUT/$last.gz" ] && [ ! -e "$OUT/gap" ] || break; sleep 0.5; done
  # Nothing was written since the last copy: the piece named was carried, and perhaps dropped, long ago.
  [ -e "$OUT/$last.gz" ] || [ "$last" = "$(cat "$NOTES/last" 2> /dev/null)" ] || complete="its last piece of the log was not handed over within a minute"
else complete="the database server does not answer"; fi
find "$OUT" -maxdepth 1 -type f -name '*.gz' -printf '%f\n' > "$NOTES/sent"
waits="$(du -sm "$OUT" | cut -f1)" most="$(sed -n "s|^archive_command = '$INSTANCE_KEEP_LOG $OUT \([0-9]*\) .*|\1|p" "$PGCONF")" gap="" tags=(--tag log)
if [ -e "$OUT/gap" ]; then
  gap="$(pg head -c 200 "$OUT/gap" | tr -dc 'A-Za-z0-9 ' || true)"; gap="${gap:-the reason is not known}"; echo "$gap" > "$NOTES/broken"
fi
[ -z "$gap" ] && [ "$waits" -le $((${most:-10000} / 2)) ] || tags+=(--tag kept)
[ -d "$FILES" ] && [ ! -L "$FILES" ] || fail "$FILES is not an ordinary folder"
instance_secret_store "$I" "$WORK/secret-store.json" || fail "nothing was copied"
cp "$NOTES/bases" "$WORK/bases" 2> /dev/null || : > "$WORK/bases"
# Whether this copy holds everything until its moment stands in it: a restore cannot see from the log alone that its end is missing (R-3877). The marks let it choose without opening each copy.
lacks=""; [ "$complete" = yes ] || lacks="$complete"; [ -z "$gap" ] || lacks="log was thrown away: $gap"
[ -z "$lacks" ] || tags+=(--tag incomplete); [ -s "$WORK/bases" ] || tags+=(--tag no-base)
{ echo "instance=$I"; echo "moment=$moment"; echo "complete=$([ -z "$lacks" ] && echo yes || echo no)"; echo "lacks=$lacks"; echo "release=$(cat "$(instance_release "$I")/VERSION")"; echo "control=$(instance_cp_field "$I" Database)"; echo "files=$FILES"; } > "$WORK/about"
send() { "${R[@]}" backup --host "erp-$I" "${tags[@]}" --time "$(date -d "@$moment" '+%F %T')" --exclude '.*.tmp' "$WORK" "$OUT" "$FILES"; }
send || { [ $? = 3 ] && send; } || fail "the other place did not take the copy" # 3 = a file went away while it was read: once more
drop() { # the pieces of this copy that are older than a piece; the lists of the timelines (.history) stay, and so does what came meanwhile
  local name; while read -r name; do if [[ "$name" =~ ^[0-9A-F]{24}[.] ]] && [[ "${name:0:24}" < "$1" ]]; then rm -f "$OUT/$name"; fi; done < "$NOTES/sent"
}
if [ -n "$gap" ]; then
  # What waits is at the other place now. Here it would only keep the folder full, and a new base copy needs none of it (R-3741).
  # A base copy that is being made now is worth nothing any more: it sees "gapped" at its end.
  drop G
  begin_anew() { date +%s > "$NOTES/gapped"; : > "$NOTES/bases"; rm -f "$OUT/gap"; }
  noted begin_anew; sleep 1
elif [ "$waits" -gt $((${most:-10000} / 2)) ] && [ -s "$WORK/bases" ]; then
  # Very much was written: before the limit is reached, only what the last base copy needs stays, and there is a new one soon.
  read -r _ since _ keep _ <<< "$(tail -1 "$WORK/bases")"; drop "$keep"
  [ $((moment - since)) -lt 7200 ] || systemctl start --no-block "erp-base-$I.service" 2> /dev/null || true
else
  # What no moment needs any more goes: pieces before the last base copy that was ready two hours before the newest one began. (After three days one copy an hour is left: R-3748.)
  keep="$(awk '{first[NR] = $4; began[NR] = $2; ready[NR] = $3} END {for (n = NR - 1; n > 0; n--) if (ready[n] <= began[NR] - 7200) {print first[n]; exit}}' "$WORK/bases")"
  [ -z "$keep" ] || drop "$keep"
fi
if [ -e "$NOTES/broken" ] || [ ! -s "$NOTES/bases" ]; then
  echo "a new base copy is needed: $(cat "$NOTES/broken" 2> /dev/null || echo "there is none")"
  [ $(($(date +%s) - $(cat "$NOTES/trying" 2> /dev/null || echo 0))) -lt 3600 ] || systemctl start --no-block "erp-base-$I.service" 2> /dev/null || true # one an hour at most
  exit 0
fi
[ "$complete" = yes ] || fail "$complete; the files and the log until then were copied"
echo "$last" > "$NOTES/last"; echo "$moment" > "$LAST"
