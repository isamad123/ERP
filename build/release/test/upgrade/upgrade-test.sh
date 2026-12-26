#!/usr/bin/env bash
# Upgrade rehearsal with data (slice S1.76d): a customer made by an OLDER release is upgraded to a NEWER one, and nothing the customer had is lost.
#
#   build/release/test/upgrade/upgrade-test.sh --old erp-1.0.0-onprem.tar.gz --new erp-<v>-onprem.tar.gz --profile onprem|saas --packs <repository>/packs \
#       --entitlement-key ent-private.pem --pg-host 127.0.0.1 --pg-port 5432 --pg-admin-user postgres --pg-admin-password <pw> [--workdir dir] [--api-port 5280] [--employees 12]
#
# For --profile onprem the new archive must carry the public half of --entitlement-key (package.sh --entitlement-trust), as in the install test.
#
#  1. installs the old release with its own install.sh, and makes a customer with the Pakistan pack through its own commands
#  2. fills the customer through the old release's API and worker (customer.py): people, attendance, leave, two locked payroll months, payslips
#  3. stops the old release; writes down every table and the business totals (snapshot.py); takes the old release's encrypted backup
#  4. SaaS: the old API keeps serving the customers; the new release runs beside it for the vendor's console only (docs/runbooks/fleet-releases.md)
#  5. upgrades: on premises with the new install.sh (every customer at once), SaaS with a fleet run (an empty customer as canary, a second person's approval),
#     after which the OLD API reads everything from the upgraded database: the order "databases first, hosts after" needs that
#  6. compares every table and total, checks the audit chain, starts the new hosts, runs the smoke suite, reads every payslip again (same PDF bytes)
#  7. the customer goes on working on the new release: the waiting approval, a raise, the next payroll month locked
#  8. restores the backup taken before the upgrade into a new database and compares it with step 3; backs up and restores the upgraded customer
#  9. the way back: puts the restored database in service under the OLD release and reads everything again
# A new PostgreSQL server is needed, as for the install test. Everything is fictional; keys and passwords are made for the run. Exit code 0 = all of it held.
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
TOOLS="$(cd "$HERE/.." && pwd)"
OLD="" NEW="" PROFILE="" PGH="" PGP="" PGU="" PGPW="" WORK="" API_PORT=5280 ENT_KEY="" PACKS="" EMPLOYEES=12
while [ $# -gt 0 ]; do
  case "$1" in
    --old) OLD="$2" ;; --new) NEW="$2" ;; --profile) PROFILE="$2" ;; --packs) PACKS="$2" ;; --entitlement-key) ENT_KEY="$2" ;; --pg-host) PGH="$2" ;; --pg-port) PGP="$2" ;;
    --pg-admin-user) PGU="$2" ;; --pg-admin-password) PGPW="$2" ;; --workdir) WORK="$2" ;; --api-port) API_PORT="$2" ;; --employees) EMPLOYEES="$2" ;;
    *) echo "unknown option $1" >&2; exit 1 ;;
  esac
  shift 2
done
case "$PROFILE" in onprem|saas) ;; *) echo "--profile is onprem or saas" >&2; exit 1 ;; esac
[ -f "$OLD" ] && [ -f "$NEW" ] && [ -f "$ENT_KEY" ] && [ -d "$PACKS/country-pk" ] && [ -n "$PGH" ] && [ -n "$PGP" ] && [ -n "$PGU" ] || { echo "see the usage in $0" >&2; exit 1; }
WORK="${WORK:-$(mktemp -d)}"; mkdir -p "$WORK"; chmod 755 "$WORK"
STATE="$WORK/state" ENV="$WORK/erp.env" KEYS="$WORK/keys" OUT="$WORK/report"
mkdir -p "$KEYS" "$OUT"; chmod 700 "$KEYS"
CONSOLE="console.install.test" HOST="acme.install.test" CANARY_HOST="beta.install.test" URL="http://127.0.0.1:$API_PORT"
SMTP_PORT=$((API_PORT + 1000)) SCAN_PORT=$((API_PORT + 2000))
started=$(date +%s)
log() { echo "[$(( $(date +%s) - started ))s] $*"; }
die() { echo "UPGRADE REHEARSAL FAILED: $*" >&2; exit 2; }

stop_hosts() {
  for p in api worker console; do
    if [ -f "$STATE/$p.pid" ]; then
      kill "$(cat "$STATE/$p.pid")" 2>/dev/null || true
      for _ in $(seq 1 40); do kill -0 "$(cat "$STATE/$p.pid")" 2>/dev/null || break; sleep 0.5; done
      rm -f "$STATE/$p.pid"
    fi
  done
}
HELPERS=()
finish() { stop_hosts; for p in "${HELPERS[@]}"; do kill "$p" 2>/dev/null || true; done; }
trap finish EXIT

start_host() { # api|worker, release folder, folder of the settings files [, name of the process, its address]: started as install.sh starts it
  local dll user label; dll="Erp.Host.$( [ "$1" = api ] && echo Api || echo Worker ).dll"; user="$(stat -c %U "$STATE")"; label="${4:-$1}"
  (set -a; . "$3/$1.env"; set +a; [ -z "${5:-}" ] || export ASPNETCORE_URLS="$5"; cd "$2/$1"
   if [ "$(id -u)" = 0 ]; then nohup runuser -p -u "$user" -- dotnet "$dll" >> "$STATE/logs/$label.log" 2>&1 & echo $! > "$STATE/$label.pid"
   else nohup dotnet "$dll" >> "$STATE/logs/$label.log" 2>&1 & echo $! > "$STATE/$label.pid"; fi)
}
wait_api() {
  for _ in $(seq 1 90); do curl -fsS -o /dev/null "$URL/health" 2>/dev/null && break; sleep 1; done
  for _ in $(seq 1 45); do [ "$(curl -s -o /dev/null -w '%{http_code}' -H "Host: $HOST" "$URL/api/kernel/branding")" = 200 ] && return 0; sleep 1; done
  die "the API does not serve $HOST (see $STATE/logs/api.log)"
}
otp() { python3 "$TOOLS/platform_admin.py" code --state "$WORK/$1.json"; }
unpack() { # archive -> prints the release folder
  (cd "$(dirname "$1")" && sha256sum -c --ignore-missing --quiet SHA256SUMS >&2) || die "checksum of $1"
  local into="$WORK/$2"; mkdir -p "$into"; tar -xzf "$1" -C "$into"; find "$into" -mindepth 1 -maxdepth 1 -type d -name 'erp-*' | head -1
}
migrator() { local release="$1"; shift; (set -a; . "$STATE/migrator.env"; set +a; export ERP_BACKUP_FOLDER="$STATE/backups"; dotnet "$release/migrator/Erp.Host.Migrator.dll" "$@"); }
customer() { local action="$1"; shift
  python3 "$HERE/customer.py" "$action" --url "$URL" --host "$HOST" --mails "$WORK/mails" --psql "$DB" --state "$WORK/customer.json" --employees "$EMPLOYEES" "$@"; }
snapshot() { python3 "$HERE/snapshot.py" "$@"; }

log "1. the old release: $(basename "$OLD") on the $PROFILE profile"
OLD_RELEASE="$(unpack "$OLD" old)"; NEW_RELEASE="$(unpack "$NEW" new)"
OLD_VERSION="$(cat "$OLD_RELEASE/VERSION")" NEW_VERSION="$(cat "$NEW_RELEASE/VERSION")"
cp "$ENT_KEY" "$KEYS/ent-private.pem"
openssl ecparam -name prime256v1 -genkey -noout 2>/dev/null | openssl pkcs8 -topk8 -nocrypt -out "$KEYS/pack-private.pem"
for k in ent pack; do openssl ec -in "$KEYS/$k-private.pem" -pubout -out "$KEYS/$k-public.pem" 2>/dev/null; done
for port in "$API_PORT" "$SMTP_PORT" "$SCAN_PORT"; do
  ! (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null || die "port $port is in use (a leftover of another run?)"
done
python3 "$TOOLS/smtp_sink.py" --port "$SMTP_PORT" --out "$WORK/mails" & HELPERS+=($!)
python3 "$HERE/scanner_stand_in.py" --port "$SCAN_PORT" & HELPERS+=($!)
sed -e "s|^ERP_PG_HOST=.*|ERP_PG_HOST=$PGH|" -e "s|^ERP_PG_PORT=.*|ERP_PG_PORT=$PGP|" -e "s|^ERP_PG_ADMIN_USER=.*|ERP_PG_ADMIN_USER=$PGU|" \
    -e "s|^ERP_PG_ADMIN_PASSWORD=.*|ERP_PG_ADMIN_PASSWORD=$PGPW|" -e "s|^ERP_STATE=.*|ERP_STATE=$STATE|" \
    -e "s|^ERP_SECRETS_FILE=.*|ERP_SECRETS_FILE=$STATE/secrets/secret-store.json|" -e "s|^ERP_FILES_ROOT=.*|ERP_FILES_ROOT=$STATE/files|" \
    -e "s|^ERP_CONSOLE_HOST=.*|ERP_CONSOLE_HOST=$CONSOLE|" -e "s|^ERP_PLATFORM_ADMIN_EMAIL=.*|ERP_PLATFORM_ADMIN_EMAIL=admin@install.test|" \
    -e "s|^ERP_ENTITLEMENT_KEY_ID=.*|ERP_ENTITLEMENT_KEY_ID=ent-test-1|" -e "s|^ERP_ENTITLEMENT_PUBLIC_KEY=.*|ERP_ENTITLEMENT_PUBLIC_KEY=$KEYS/ent-public.pem|" \
    -e "s|^ERP_PACK_KEY_ID=.*|ERP_PACK_KEY_ID=pack-test-1|" -e "s|^ERP_PACK_PUBLIC_KEY=.*|ERP_PACK_PUBLIC_KEY=$KEYS/pack-public.pem|" \
    -e "s|^ERP_API_URLS=.*|ERP_API_URLS=$URL|" -e "s|^ERP_REGION=.*|ERP_REGION=pk-1|" \
    -e "s|^ERP_SMTP_HOST=.*|ERP_SMTP_HOST=127.0.0.1|" -e "s|^ERP_SMTP_PORT=.*|ERP_SMTP_PORT=$SMTP_PORT|" -e "s|^ERP_SMTP_SECURITY=.*|ERP_SMTP_SECURITY=none|" \
    -e "s|^ERP_MAIL_FROM=.*|ERP_MAIL_FROM=no-reply@install.test|" -e "s|^ERP_SCAN_HOST=.*|ERP_SCAN_HOST=127.0.0.1|" -e "s|^ERP_SCAN_PORT=.*|ERP_SCAN_PORT=$SCAN_PORT|" \
    "$OLD_RELEASE/deploy/profiles/$PROFILE.env.example" > "$ENV"
echo "ERP_PDF_NO_SANDBOX=true" >> "$ENV" # test machines only: a container has no user namespaces for the browser's sandbox
chmod 600 "$ENV"
"$OLD_RELEASE/deploy/install.sh" --profile "$PROFILE" --env "$ENV" --generate-keys yes --start yes > "$OUT/01-install-old.log" 2>&1 || { tail -20 "$OUT/01-install-old.log" >&2; die "install of $OLD_VERSION"; }
wait_health() { for _ in $(seq 1 60); do curl -fsS -o /dev/null "$URL/health" 2>/dev/null && return 0; sleep 1; done; die "no health answer"; }
wait_health
LINK="$(migrator "$OLD_RELEASE" platform admin-link --email admin@install.test --host "$CONSOLE" | grep -o 'token=[^ ]*' | cut -d= -f2)"
TOKEN="$(python3 -c 'import sys, urllib.parse; print(urllib.parse.unquote(sys.argv[1]))' "$LINK")"
person() { python3 "$TOOLS/platform_admin.py" "$@"; }
# A token may begin with a hyphen: always --token=<value>.
person activate --url "$URL" --host "$CONSOLE" --token="$TOKEN" --password "Install-Test-2026!" --state "$WORK/admin.json" > /dev/null
for role in provisioning support; do
  person invite --url "$URL" --host "$CONSOLE" --state "$WORK/admin.json" --email "$role@install.test" --role "$role" > /dev/null
  person activate --url "$URL" --host "$CONSOLE" --token="$(person link --mails "$WORK/mails" --to "$role@install.test")" --password "Install-$role-2026!" --state "$WORK/$role.json" > /dev/null
done

log "   the Pakistan pack and the customer, by the old release's commands"
cp -r "$PACKS/country-pk" "$WORK/pack"
migrator "$OLD_RELEASE" pack build --folder "$WORK/pack" --out "$WORK/pack.zip" > /dev/null
migrator "$OLD_RELEASE" pack sign --pack "$WORK/pack.zip" --key-id pack-test-1 --private-key "$KEYS/pack-private.pem" --out "$WORK/pack-signed.zip" > /dev/null
migrator "$OLD_RELEASE" pack publish --file "$WORK/pack-signed.zip" --as provisioning@install.test --otp "$(otp provisioning)" > /dev/null
make_customer() { # code, host
  migrator "$OLD_RELEASE" entitlement draft --edition business --tenant "$1" --out "$WORK/$1-payload.json" > /dev/null
  if [ "$PROFILE" = onprem ]; then
    python3 -c 'import json, sys; p = json.load(open(sys.argv[1])); p["claims"]["deployment"] = "on_prem"; json.dump(p, open(sys.argv[1], "w"), indent=2)' "$WORK/$1-payload.json"
  fi
  migrator "$OLD_RELEASE" entitlement sign --payload "$WORK/$1-payload.json" --key-id ent-test-1 --private-key "$KEYS/ent-private.pem" --out "$WORK/$1-entitlement.json" > /dev/null
  migrator "$OLD_RELEASE" tenant provision --code "$1" --name "Rehearsal $1" --host "$2" --region pk-1 --country PK --currency PKR --size-profile sme --cluster main \
    --legal-name "Rehearsal $1 (Private) Limited" --admin-email "hr.admin@$2" --admin-name "Rehearsal Admin" --entitlement "$WORK/$1-entitlement.json" --packs country-pk \
    --as provisioning@install.test --otp "$(otp provisioning)" > "$WORK/provision-$1.log" 2>&1 || { grep -v 'token=' "$WORK/provision-$1.log" >&2; die "provisioning of $1"; }
}
make_customer acme "$HOST"
[ "$PROFILE" = saas ] && make_customer beta "$CANARY_HOST"
DB="host=$PGH port=$PGP user=$PGU password=$PGPW dbname=erp_t_acme"
wait_api
ADMIN_TOKEN="$(grep -o 'token=[^ ]*' "$WORK/provision-acme.log" | head -1 | cut -d= -f2)"
ADMIN_TOKEN="$(python3 -c 'import sys, urllib.parse; print(urllib.parse.unquote(sys.argv[1]))' "$ADMIN_TOKEN")"

log "2. the customer's own people fill it through $OLD_VERSION"
customer fill --admin-token="$ADMIN_TOKEN"
customer read --out "$OUT/people-saw-before.json"

log "3. $OLD_VERSION stops; every table is written down and the customer is backed up"
sleep 5 # the worker finishes what the last actions queued
stop_hosts
mkdir -p "$WORK/old-settings"; cp -p "$STATE"/{api,worker,migrator}.env "$WORK/old-settings/"
snapshot take --psql "$DB" --out "$OUT/before.json" | tee "$OUT/03-before.txt"
migrator "$OLD_RELEASE" tenant backup --code acme --out "$WORK/acme-before-upgrade.dump.enc" --as support@install.test --otp "$(otp support)" | tee "$OUT/03-backup.txt"

if [ "$PROFILE" = saas ]; then
  log "4. $NEW_VERSION is installed beside $OLD_VERSION: the customers stay on the old API, the new one serves the console only"
  "$NEW_RELEASE/deploy/install.sh" --profile saas --env "$ENV" --generate-keys yes --start no --control-plane-only yes > "$OUT/04-install-new.log" 2>&1 || { tail -20 "$OUT/04-install-new.log" >&2; die "install of $NEW_VERSION"; }
  CONSOLE_URL="http://127.0.0.1:$((API_PORT + 1))"
  start_host api "$OLD_RELEASE" "$WORK/old-settings"; start_host api "$NEW_RELEASE" "$STATE" console "$CONSOLE_URL"; wait_api
  for _ in $(seq 1 90); do curl -fsS -o /dev/null "$CONSOLE_URL/health" 2>/dev/null && break; sleep 1; done
  sleep 35 # the new API learns the host names within its host cache time
  early="$(curl -s -o /dev/null -w '%{http_code}' -H "Host: $HOST" "$CONSOLE_URL/api/kernel/branding")"
  echo "   the new API asked for a customer that is not upgraded yet answers $early (R-2392: it cannot serve one; the proxy must not send it customers before the run is over)"
  log "5. the release goes out as a fleet run: the canary first, a second person approves"
  upgrade_started=$(date +%s)
  migrator "$NEW_RELEASE" fleet plan --limit 10 --parallel 1 --canaries beta --as provisioning@install.test --otp "$(otp provisioning)"
  migrator "$NEW_RELEASE" fleet start --run 1 --reason rehearsal --as provisioning@install.test --otp "$(otp provisioning)"
  person approve --url "$CONSOLE_URL" --host "$CONSOLE" --state "$WORK/admin.json" --email admin@install.test --password "Install-Test-2026!" --kind fleet_run
  for _ in $(seq 1 300); do
    migrator "$NEW_RELEASE" fleet status --run 1 > "$OUT/05-fleet.txt" 2>&1 && break
    grep -q "in maintenance, [1-9]\|[1-9][0-9]* failed\|stopped" "$OUT/05-fleet.txt" && break; sleep 2
  done
  cat "$OUT/05-fleet.txt"
  migrator "$NEW_RELEASE" fleet status --run 1 > /dev/null || die "the fleet run did not finish"
  log "   both customers upgraded in $(( $(date +%s) - upgrade_started )) s, the old API running all the time"
else
  log "4. (a rolling upgrade is the SaaS way: on premises the hosts stand still)"
  log "5. $NEW_VERSION's install.sh upgrades the installation and its customer"
  upgrade_started=$(date +%s)
  "$NEW_RELEASE/deploy/install.sh" --profile onprem --env "$ENV" --generate-keys yes --start no > "$OUT/05-install-new.log" 2>&1 || { tail -20 "$OUT/05-install-new.log" >&2; die "upgrade to $NEW_VERSION"; }
  log "   upgraded in $(( $(date +%s) - upgrade_started )) s"
  grep -E "REVIEW|WARNING" "$OUT/05-install-new.log" || true
fi

log "6. nothing the customer had is different"
snapshot compare --psql "$DB" --before "$OUT/before.json" --report "$OUT/06-compare.txt" || die "the upgraded database differs"
if [ "$PROFILE" = saas ]; then
  log "   the old API on the upgraded database (the time between the run and the change of the hosts)"
  customer read --out "$OUT/people-saw-between.json"
  python3 "$HERE/people_compare.py" "$OUT/people-saw-before.json" "$OUT/people-saw-between.json" || die "the old release shows the upgraded customer something else"
  jobs() { psql "$DB" -v ON_ERROR_STOP=1 -qAt -F ' ' -c "select r.status, count(*) from job.runs r where r.created_at > '$1' group by 1 order by 1" | tr '\n' ';'; }
  since="$(psql "$DB" -qAtc 'select now()')"
  start_host worker "$OLD_RELEASE" "$WORK/old-settings"; sleep 90
  echo "   the old worker on the upgraded database for 90 s, its jobs: $(jobs "$since")" | tee "$OUT/06-old-worker.txt"
  psql "$DB" -qAt -F ' ' -c "select distinct d.code, left(r.error, 200) from job.runs r join job.definitions d on d.id = r.definition_id where r.created_at > '$since' and r.status = 'failed'" | tee -a "$OUT/06-old-worker.txt"
  stop_hosts
fi
audit_chain() { # release: the chain of the change log from the day before the run until now
  migrator "$1" audit verify --tenant acme --from "$(date -u -d yesterday +%F)" --to "$(date -u +%F)" --as support@install.test --otp "$(otp support)"
}
audit_chain "$NEW_RELEASE" | tee "$OUT/06-audit.txt"
start_host api "$NEW_RELEASE" "$STATE"; start_host worker "$NEW_RELEASE" "$STATE"; wait_api
"$NEW_RELEASE/deploy/smoke.sh" --url "$URL" --console "$CONSOLE" --customer "$HOST" | tee "$OUT/06-smoke.txt"
customer read --out "$OUT/people-saw-after.json"
python3 "$HERE/people_compare.py" "$OUT/people-saw-before.json" "$OUT/people-saw-after.json" | tee "$OUT/06-people.txt"
[ "${PIPESTATUS[0]}" = 0 ] || die "a person of the customer sees something else than before"

log "7. the customer goes on working on $NEW_VERSION"
customer work | tee "$OUT/07-work.txt"
[ "${PIPESTATUS[0]}" = 0 ] || die "the customer could not go on working"
sleep 5; stop_hosts

log "8. backups: the one taken before the upgrade, and one of the upgraded customer"
restore() { # file, target, label
  (set -a; . "$STATE/migrator.env"; set +a; "$NEW_RELEASE/deploy/tenant-restore.sh" acme "$1" "$2" --as support@install.test --otp "$(otp support)") | tee -a "$OUT/08-restore.txt"
  [ "${PIPESTATUS[0]}" = 0 ] || die "restore of $3"
}
restore "$WORK/acme-before-upgrade.dump.enc" erp_r_acme_before "the backup taken before the upgrade"
snapshot compare --psql "${DB%erp_t_acme}erp_r_acme_before" --before "$OUT/before.json" --exact yes | tee -a "$OUT/08-restore.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the restored database differs from the one written down"
snapshot take --psql "$DB" --out "$OUT/upgraded.json" > /dev/null
(set -a; . "$STATE/migrator.env"; set +a; "$NEW_RELEASE/deploy/tenant-backup.sh" acme "$WORK/acme-after-upgrade.dump.enc" --as support@install.test --otp "$(otp support)") | tee -a "$OUT/08-restore.txt"
restore "$WORK/acme-after-upgrade.dump.enc" erp_r_acme_after "the backup of the upgraded customer"
snapshot compare --psql "${DB%erp_t_acme}erp_r_acme_after" --before "$OUT/upgraded.json" --exact yes | tee -a "$OUT/08-restore.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the restored upgraded database differs"

log "9. the way back: the restored database under $OLD_VERSION"
ERP_PG_ADMIN_PASSWORD="$PGPW" "$NEW_RELEASE/deploy/put-in-service.sh" --code acme --restored erp_r_acme_before --pg-host "$PGH" --pg-port "$PGP" --pg-admin-user "$PGU" | tee "$OUT/09-way-back.txt"
start_host api "$OLD_RELEASE" "$WORK/old-settings"; start_host worker "$OLD_RELEASE" "$WORK/old-settings"; wait_api
customer read --out "$OUT/people-saw-way-back.json"
python3 "$HERE/people_compare.py" "$OUT/people-saw-before.json" "$OUT/people-saw-way-back.json" | tee -a "$OUT/09-way-back.txt"
[ "${PIPESTATUS[0]}" = 0 ] || die "the way back shows something else"
stop_hosts
audit_chain "$OLD_RELEASE" | tee -a "$OUT/09-way-back.txt" || true

log "upgrade rehearsal $OLD_VERSION -> $NEW_VERSION ($PROFILE) passed; reports in $OUT"
