#!/usr/bin/env bash
# Upgrade rehearsal with data (slice S1.76d): a customer made by an OLDER release is upgraded to a NEWER one, and nothing the customer had is lost.
#
#   build/release/test/upgrade/upgrade-test.sh --old erp-1.0.0-onprem.tar.gz --new erp-<v>-onprem.tar.gz --profile onprem|saas --packs <repository>/packs \
#       --entitlement-key ent-private.pem --pg-host 127.0.0.1 --pg-port 5432 --pg-admin-user postgres --pg-admin-password <pw> [--workdir dir] [--api-port 5280] [--employees 12]
#
# For --profile onprem the new archive must carry the public half of --entitlement-key (package.sh --entitlement-trust), as in the install test.
#
#  1. installs the old release with its own install.sh, and makes a customer with the Pakistan pack through its own commands
#  2. fills the customer through the old release's API and worker (customer.py): people, own roles, lists and texts, attendance, leave, two locked payroll
#     months, payslips
#  3. SaaS: installs the new release beside the old one (its settings in a folder of their own); the old API keeps serving the customers, the new one serves
#     the vendor's console only (docs/runbooks/fleet-releases.md)
#  4. an upgrade that FAILS half way, and the way back from it by the runbook: the customer is closed, the backup is restored and put in service, the old
#     release serves the customer again
#  5. stops the old release; writes down every table, row and total (snapshot.py); takes the old release's encrypted backup
#  6. the upgrade: on premises with the new install.sh (every customer at once), SaaS with a fleet run (a second person's approval) that must take the customer
#     who went back, while one of their people goes on reading through the OLD API
#  7. compares everything, damages a copy to prove the comparison, lets the OLD API and worker work on the upgraded database (SaaS), checks the audit chain,
#     starts the new hosts, runs the smoke suite, reads every payslip again (same PDF bytes)
#  8. the customer goes on working on the new release: the waiting approval, a raise, the next payroll month locked
#  9. restores the backup taken before the upgrade and compares it with step 5; backs up and restores the upgraded customer, and opens that copy with COPIES of
#     the key store and the file store, the originals out of reach
# 10. the way back after an upgrade that succeeded: the restored database under the OLD release; the next fleet plan must take the customer again
# 11. the way back while the NEW hosts stay: the customer is closed until `migrate` has upgraded the copy, then opens on the new release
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
SERVICE="${ERP_SERVICE_USER:-erp}" # the system user of the hosts, when this runs as root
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

start_host() { # api|worker, release folder, folder of the settings files [, name of the process, its address]: started as the systemd unit starts it, with its own file only
  local dll label as=(); dll="Erp.Host.$( [ "$1" = api ] && echo Api || echo Worker ).dll"; label="${4:-$1}"
  [ "$(id -u)" != 0 ] || as=(runuser -u "$SERVICE" --) # root reads the settings, the service user does not
  (nohup env -i "PATH=$PATH" "HOME=$STATE" "LANG=${LANG:-C.UTF-8}" ${DOTNET_ROOT:+"DOTNET_ROOT=$DOTNET_ROOT"} \
     bash -c 'set -a; . "$1"; [ -z "$4" ] || ASPNETCORE_URLS="$4"; set +a; cd "$2" && exec "${@:5}" dotnet "$3"' host "$3/$1.env" "$2/$1" "$dll" "${5:-}" "${as[@]}" >> "$STATE/logs/$label.log" 2>&1 & echo $! > "$STATE/$label.pid")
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
# The old release's commands read the old settings file, the new release's the one its install.sh wrote (SaaS: a folder of its own; before that one exists, the old one).
migrator() { local release="$1" from="$STATE"; shift; [ "$release" != "$NEW_RELEASE" ] || [ ! -f "$NEW_SETTINGS/migrator.env" ] || from="$NEW_SETTINGS"
  (set -a; . "$from/migrator.env"; set +a; export ERP_BACKUP_FOLDER="$STATE/backups"; dotnet "$release/migrator/Erp.Host.Migrator.dll" "$@"); }
customer() { local action="$1"; shift
  python3 "$HERE/customer.py" "$action" --url "$URL" --host "$HOST" --mails "$WORK/mails" --psql "$DB" --state "$WORK/customer.json" --employees "$EMPLOYEES" "$@"; }
snapshot() { python3 "$HERE/snapshot.py" "$@"; }
cp_sql() { psql "host=$PGH port=$PGP user=$PGU password=$PGPW dbname=erp_control_plane" -v ON_ERROR_STOP=1 -qAt -F ' ' -c "$1"; }
server_sql() { psql "host=$PGH port=$PGP user=$PGU password=$PGPW dbname=postgres" -v ON_ERROR_STOP=1 -qAt -c "$1"; }
row_of() { cp_sql "select d.$2 from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = '$1' and d.env_type = 'production'"; }
database() { echo "host=$PGH port=$PGP user=$PGU password=$PGPW dbname=$1"; }
answer() { curl -s -o /dev/null -w '%{http_code}' -H "Host: $1" "${2:-$URL}/api/kernel/branding"; }
put_in_service() { # restored database, report file [, more options]: by the runbook's command, and only believed when the control database says the same
  local restored="$1" report="$2"; shift 2
  ERP_PG_ADMIN_PASSWORD="$PGPW" "$NEW_RELEASE/deploy/put-in-service.sh" --code acme --restored "$restored" --pg-host "$PGH" --pg-port "$PGP" --pg-admin-user "$PGU" "$@" | tee -a "$report"
  [ "${PIPESTATUS[0]}" = 0 ] || die "the restored database could not be put in service"
  DB="$(database "$(row_of acme database_name)")"
}
refused() { # what, expected exit code, options of put-in-service.sh: it must refuse and change nothing
  local what="$1" expected="$2" before code=0; shift 2; before="$(cp_sql "select database_name, status, row_version from cp.tenant_databases order by id")"
  ERP_PG_ADMIN_PASSWORD="$PGPW" "$NEW_RELEASE/deploy/put-in-service.sh" --pg-port "$PGP" --pg-admin-user "$PGU" "$@" > "$WORK/refused.txt" 2>&1 || code=$?
  [ "$code" = "$expected" ] && [ "$before" = "$(cp_sql "select database_name, status, row_version from cp.tenant_databases order by id")" ] || { cat "$WORK/refused.txt" >&2; die "put-in-service.sh did not refuse $what (exit $code)"; }
  echo "   refused, as it must be: $what"
}
restore() { # release whose settings file is in use, backup file, new database, report file, what it is
  local release="$1"; shift
  migrator "$release" tenant restore --code acme --file "$1" --target-database "$2" --as support@install.test --otp "$(otp support)" | tee -a "$3"
  [ "${PIPESTATUS[0]}" = 0 ] || die "restore of $4"
}
same_people() { # reading before, reading after, what is wrong if they differ [, report file]
  python3 "$HERE/people_compare.py" "$1" "$2" | tee -a "${4:-/dev/null}"; [ "${PIPESTATUS[0]}" = 0 ] || die "$3"
}

log "1. the old release: $(basename "$OLD") on the $PROFILE profile"
OLD_RELEASE="$(unpack "$OLD" old)"; NEW_RELEASE="$(unpack "$NEW" new)"
OLD_VERSION="$(cat "$OLD_RELEASE/VERSION")" NEW_VERSION="$(cat "$NEW_RELEASE/VERSION")"
NEW_SETTINGS="$STATE"; [ "$PROFILE" = onprem ] || NEW_SETTINGS="$STATE/release-$NEW_VERSION"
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
DB="$(database "$(row_of acme database_name)")"
wait_api
ADMIN_TOKEN="$(grep -o 'token=[^ ]*' "$WORK/provision-acme.log" | head -1 | cut -d= -f2)"
ADMIN_TOKEN="$(python3 -c 'import sys, urllib.parse; print(urllib.parse.unquote(sys.argv[1]))' "$ADMIN_TOKEN")"

log "2. the customer's own people fill it through $OLD_VERSION"
customer fill --admin-token="$ADMIN_TOKEN"
customer read --out "$OUT/people-saw-before.json"

sleep 5 # the worker finishes what the last actions queued
stop_hosts
mkdir -p "$WORK/old-settings"; cp -p "$STATE"/{api,worker,migrator}.env "$WORK/old-settings/"

CONSOLE_URL="http://127.0.0.1:$((API_PORT + 1))"
beside() { # SaaS: the old API for the customers, the new one for the vendor's console
  start_host api "$OLD_RELEASE" "$STATE"; start_host api "$NEW_RELEASE" "$NEW_SETTINGS" console "$CONSOLE_URL"
  for _ in $(seq 1 90); do curl -fsS -o /dev/null "$CONSOLE_URL/health" 2>/dev/null && break; sleep 1; done
}
fleet_run() { # number, reason: started, approved by a second person, watched to its end; the last status is in 06-fleet.txt
  migrator "$NEW_RELEASE" fleet start --run "$1" --reason "$2" --as provisioning@install.test --otp "$(otp provisioning)"
  person approve --url "$CONSOLE_URL" --host "$CONSOLE" --state "$WORK/admin.json" --email admin@install.test --password "Install-Test-2026!" --kind fleet_run
  for _ in $(seq 1 300); do
    migrator "$NEW_RELEASE" fleet status --run "$1" > "$OUT/06-fleet.txt" 2>&1 && break
    grep -qE "^fleet run $1: (paused|stopped|completed|aborted)" "$OUT/06-fleet.txt" && break; sleep 2
  done
  cat "$OUT/06-fleet.txt"
}
audit_chain() { # release: the chain of the change log from the day before the run until now
  migrator "$1" audit verify --tenant acme --from "$(date -u -d yesterday +%F)" --to "$(date -u +%F)" --as support@install.test --otp "$(otp support)"
}

if [ "$PROFILE" = saas ]; then
  log "3. $NEW_VERSION is installed beside $OLD_VERSION: the customers stay on the old API, the new one serves the console only"
  "$NEW_RELEASE/deploy/install.sh" --profile saas --env "$ENV" --generate-keys yes --start no --control-plane-only yes > "$OUT/03-install-new.log" 2>&1 || { tail -20 "$OUT/03-install-new.log" >&2; die "install of $NEW_VERSION"; }
  for file in api worker migrator; do cmp "$STATE/$file.env" "$WORK/old-settings/$file.env" || die "the new release changed the settings file $file.env the old hosts read when they restart"; done
else
  log "3. (installing beside the old release is the SaaS way: on premises the hosts stand still)"
fi

log "4. an upgrade that fails half way, and the way back from it"
snapshot take --psql "$DB" --out "$OUT/before-failure.json"
migrator "$OLD_RELEASE" tenant backup --code acme --out "$WORK/acme-before-failure.dump.enc" --as support@install.test --otp "$(otp support)"
# Something in the customer's database is in the way of the last new script, whatever it does: what records it as applied is refused. (A view with the name of a new table did this before; it
# needs a new table in a late script, and not every release has one.)
scripts() { find "$1/migrator/migrations" -name '*__hrm__*.sql' -printf '%f\n' | sort; }
IN_THE_WAY="$(comm -13 <(scripts "$OLD_RELEASE") <(scripts "$NEW_RELEASE") | tail -1)"
[ -n "$IN_THE_WAY" ] || die "the new release has no new HR script: choose another cause for the failure"
psql "$DB" -v ON_ERROR_STOP=1 -qc "set role erp_t_acme_owner" -c "create function meta.in_the_way() returns trigger language plpgsql as \$f\$ begin raise exception 'in the way'; end \$f\$" \
  -c "create trigger in_the_way before insert on meta.schema_history for each row when (new.script_name = '$IN_THE_WAY') execute function meta.in_the_way()"
if [ "$PROFILE" = saas ]; then
  beside; wait_api
  sleep 35 # the new API learns the host names within its host cache time
  echo "   the new API asked for a customer that is not upgraded yet answers $(answer "$HOST" "$CONSOLE_URL") (R-2392: it cannot serve one; the proxy must not send it customers before the run is over)"
  migrator "$NEW_RELEASE" fleet plan --limit 10 --parallel 1 --canaries beta --as provisioning@install.test --otp "$(otp provisioning)"
  fleet_run 1 "rehearsal of a failure"
  cp "$OUT/06-fleet.txt" "$OUT/04-fleet-failed.txt"
  [ "$(row_of beta status)" = ready ] || die "the canary was not upgraded"
  migrator "$NEW_RELEASE" fleet abort --run 1 --as provisioning@install.test --otp "$(otp provisioning)" || true # refused when the run already ended by itself
  stop_hosts
else
  ! "$NEW_RELEASE/deploy/install.sh" --profile onprem --env "$ENV" --generate-keys yes --start no > "$OUT/04-install-failed.log" 2>&1 || die "the upgrade did not notice $IN_THE_WAY"
  tail -3 "$OUT/04-install-failed.log"
fi
[ "$(row_of acme status)" = maintenance ] || die "after the failure the customer is '$(row_of acme status)', not closed for maintenance"
ran=$(( $(psql "$DB" -qAtc "select count(*) from meta.schema_history") - $(python3 -c 'import json, sys; print(json.load(open(sys.argv[1]))["rows"]["meta.schema_history"][0])' "$OUT/before-failure.json") ))
[ "$ran" -gt 0 ] || die "the upgrade failed before its first script: that is not half way"
echo "   the upgrade stopped at $IN_THE_WAY after $ran new script(s); the customer is closed: $(row_of acme maintenance_reason)"
restore "$OLD_RELEASE" "$WORK/acme-before-failure.dump.enc" erp_r_acme_failed "$OUT/04-way-back.txt" "the backup taken before the upgrade that failed"
snapshot compare --psql "$(database erp_r_acme_failed)" --before "$OUT/before-failure.json" --exact yes > "$OUT/04-restored.txt" || { cat "$OUT/04-restored.txt" >&2; die "the restored database differs from the one written down"; }
refused "a customer nobody knows" 2 --code nobody --restored erp_r_acme_failed --pg-host "$PGH"
refused "a server that is not the customer's" 2 --code acme --restored erp_r_acme_failed --pg-host "$( [ "$PGH" = localhost ] && echo 127.0.0.1 || echo localhost )"
refused "a database that does not exist" 2 --code acme --restored erp_r_acme_nowhere --pg-host "$PGH"
[ "$PROFILE" != saas ] || refused "another customer's database" 2 --code acme --restored "$(row_of beta database_name)" --pg-host "$PGH"
psql "$(database erp_r_acme_failed)" -qc "select pg_sleep(6)" > /dev/null & sleep 2
refused "a database somebody is still connected to" 3 --code acme --restored erp_r_acme_failed --pg-host "$PGH"
wait $! || true
put_in_service erp_r_acme_failed "$OUT/04-way-back.txt"
start_host api "$OLD_RELEASE" "$WORK/old-settings"; start_host worker "$OLD_RELEASE" "$WORK/old-settings"; wait_api
"$OLD_RELEASE/deploy/smoke.sh" --url "$URL" --console "$CONSOLE" --customer "$HOST" | tail -1 | tee -a "$OUT/04-way-back.txt"
[ "${PIPESTATUS[0]}" = 0 ] || die "the smoke suite of $OLD_VERSION after the way back"
customer read --out "$OUT/people-saw-after-failure.json"
same_people "$OUT/people-saw-before.json" "$OUT/people-saw-after-failure.json" "the way back from the failed upgrade shows something else" "$OUT/04-way-back.txt"
sleep 5; stop_hosts
audit_chain "$OLD_RELEASE" | tee -a "$OUT/04-way-back.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the change log after the way back"

log "5. $OLD_VERSION stands still; every table is written down and the customer is backed up"
snapshot take --psql "$DB" --out "$OUT/before.json" | tee "$OUT/05-before.txt"
migrator "$OLD_RELEASE" tenant backup --code acme --out "$WORK/acme-before-upgrade.dump.enc" --as support@install.test --otp "$(otp support)" | tee "$OUT/05-backup.txt"

if [ "$PROFILE" = saas ]; then
  log "6. the release goes out as a fleet run that must take the customer who went back; a second person approves"
  beside; wait_api
  customer calls --until "$WORK/upgraded" --out "$OUT/06-calls.txt" & CALLS=$!
  upgrade_started=$(date +%s)
  migrator "$NEW_RELEASE" fleet plan --limit 10 --parallel 1 --as provisioning@install.test --otp "$(otp provisioning)" | tee "$OUT/06-plan.txt"
  grep -q "^fleet run 2 planned: 1 database(s)" "$OUT/06-plan.txt" || die "the plan does not take exactly the customer who went back"
  fleet_run 2 rehearsal
  migrator "$NEW_RELEASE" fleet status --run 2 > /dev/null || die "the fleet run did not finish"
  touch "$WORK/upgraded"; wait $CALLS || { cat "$OUT/06-calls.txt" >&2; die "the old API did not serve the customer all through the run"; }
  log "   upgraded in $(( $(date +%s) - upgrade_started )) s from plan to end, the old API serving the customer all the time"
else
  log "6. $NEW_VERSION's install.sh upgrades the installation and its customer"
  upgrade_started=$(date +%s)
  "$NEW_RELEASE/deploy/install.sh" --profile onprem --env "$ENV" --generate-keys yes --start no > "$OUT/06-install-new.log" 2>&1 || { tail -20 "$OUT/06-install-new.log" >&2; die "upgrade to $NEW_VERSION"; }
  log "   upgraded in $(( $(date +%s) - upgrade_started )) s"
  grep -E "REVIEW|WARNING" "$OUT/06-install-new.log" || true
fi

if [ "$(id -u)" = 0 ]; then
  log "   the settings files and units belong to root, also in an installation that was made before that rule (R-3328)"
  for f in api.env worker.env migrator.env erp-api.service erp-worker.service; do
    [ "$(stat -c %U "$NEW_SETTINGS/$f")" = root ] || die "$f does not belong to root"
    ! runuser -u "$SERVICE" -- mv "$NEW_SETTINGS/$f" "$NEW_SETTINGS/$f.moved" 2>/dev/null && ! runuser -u "$SERVICE" -- sh -c 'echo x >> "$1"' sh "$NEW_SETTINGS/$f" 2>/dev/null || die "the service user can change $f"
  done
  runuser -u "$SERVICE" -- sh -c 'echo x > "$1/files/own" && rm "$1/files/own" && echo x > "$1/secrets/own" && rm "$1/secrets/own"' sh "$STATE" || die "the service user cannot write into its own folders"
fi
log "7. nothing the customer had is different"
snapshot compare --psql "$DB" --before "$OUT/before.json" --report "$OUT/07-compare.txt" || die "the upgraded database differs"
[ "$PROFILE" != saas ] || stop_hosts
server_sql "create database erp_x_damaged template \"$(row_of acme database_name)\""
snapshot prove --psql "$(database erp_x_damaged)" --before "$OUT/before.json" | tee "$OUT/07-proof.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the comparison overlooks damage"
server_sql "drop database erp_x_damaged"
if [ "$PROFILE" = saas ]; then
  log "   the old API and worker on the upgraded database (the time between the run and the change of the hosts)"
  start_host api "$OLD_RELEASE" "$STATE"; wait_api
  customer read --out "$OUT/people-saw-between.json"
  same_people "$OUT/people-saw-before.json" "$OUT/people-saw-between.json" "the old release shows the upgraded customer something else"
  since="$(psql "$DB" -qAtc 'select now()')"
  start_host worker "$OLD_RELEASE" "$STATE"; sleep 90
  jobs="$(psql "$DB" -v ON_ERROR_STOP=1 -qAt -F ' ' -c "select r.status, count(*) from job.runs r where r.created_at > '$since' group by 1 order by 1" | tr '\n' ';')"
  echo "   the old worker on the upgraded database for 90 s, its jobs: $jobs" | tee "$OUT/07-old-worker.txt"
  psql "$DB" -qAt -F ' ' -c "select distinct d.code, left(r.error, 200) from job.runs r join job.definitions d on d.id = r.definition_id where r.created_at > '$since' and r.status = 'failed'" | tee -a "$OUT/07-old-worker.txt"
  [[ "$jobs" == *succeeded* && "$jobs" != *failed* ]] || die "the old worker does not work on the upgraded database"
  stop_hosts
fi
audit_chain "$NEW_RELEASE" | tee "$OUT/07-audit.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the change log after the upgrade"
# X2 (R-3340): after the upgrade the administrator's credential stands in the operator's store only. On premises `migrate` moved it; after a fleet run, with the old hosts out of service, the command does.
[ "$PROFILE" != saas ] || migrator "$NEW_RELEASE" cluster credentials | tee "$OUT/07-credentials.txt"
[ "${PIPESTATUS[0]}" = 0 ] || die "the credentials of the database server"
names() { (. "$ENV"; ERP_SECRETS_KEY="${!1}" python3 "$HERE/../secret_store.py" names --file "$2"); }
names ERP_OPERATOR_SECRETS_KEY "$(dirname "$ENV")/operator.store" | grep -xF cluster/main/admin > /dev/null || die "the operator's store does not hold the administrator's credential"
! names ERP_SECRETS_KEY "$STATE/secrets/secret-store.json" | grep -xF cluster/main/admin > /dev/null || die "the store of the hosts still holds the administrator's credential"
start_host api "$NEW_RELEASE" "$NEW_SETTINGS"; start_host worker "$NEW_RELEASE" "$NEW_SETTINGS"; wait_api
"$NEW_RELEASE/deploy/smoke.sh" --url "$URL" --console "$CONSOLE" --customer "$HOST" | tee "$OUT/07-smoke.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the smoke suite"
customer read --out "$OUT/people-saw-after.json"
same_people "$OUT/people-saw-before.json" "$OUT/people-saw-after.json" "a person of the customer sees something else than before" "$OUT/07-people.txt"

log "8. the customer goes on working on $NEW_VERSION"
customer work | tee "$OUT/08-work.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the customer could not go on working"
customer read --out "$OUT/people-saw-worked.json"
sleep 5; stop_hosts

log "9. backups: the one taken before the upgrade, and one of the upgraded customer"
by_script() { (set -a; . "$NEW_SETTINGS/migrator.env"; set +a; "$NEW_RELEASE/deploy/$1" "${@:2}" --as support@install.test --otp "$(otp support)") | tee -a "$OUT/09-restore.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "$1 $3"; }
by_script tenant-restore.sh acme "$WORK/acme-before-upgrade.dump.enc" erp_r_acme_before
snapshot compare --psql "$(database erp_r_acme_before)" --before "$OUT/before.json" --exact yes | tee -a "$OUT/09-restore.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the restored database differs from the one written down"
snapshot take --psql "$DB" --out "$OUT/upgraded.json" > /dev/null
by_script tenant-backup.sh acme "$WORK/acme-after-upgrade.dump.enc"
by_script tenant-restore.sh acme "$WORK/acme-after-upgrade.dump.enc" erp_r_acme_after
snapshot compare --psql "$(database erp_r_acme_after)" --before "$OUT/upgraded.json" --exact yes | tee -a "$OUT/09-restore.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the restored upgraded database differs"
log "   the restored copy is opened with copies of the key store and the file store; the originals are out of reach"
put_in_service erp_r_acme_after "$OUT/09-restore.txt"
ELSEWHERE="$WORK/elsewhere"; mkdir -p "$ELSEWHERE"; cp -a "$STATE/secrets" "$STATE/files" "$ELSEWHERE/"
cp -p "$NEW_SETTINGS/api.env" "$ELSEWHERE/api.env"; sed -i -e "s|$STATE/secrets/|$ELSEWHERE/secrets/|g" -e "s|$STATE/files|$ELSEWHERE/files|g" "$ELSEWHERE/api.env"
[ "$(id -u)" != 0 ] || chown "$SERVICE" "$ELSEWHERE"
mv "$STATE/secrets" "$STATE/secrets.away"; mv "$STATE/files" "$STATE/files.away"
start_host api "$NEW_RELEASE" "$ELSEWHERE"; wait_api
customer read --out "$OUT/people-saw-copy.json"
stop_hosts
mv "$STATE/secrets.away" "$STATE/secrets"; mv "$STATE/files.away" "$STATE/files"
same_people "$OUT/people-saw-worked.json" "$OUT/people-saw-copy.json" "the restored copy shows something else" "$OUT/09-restore.txt"

log "10. the way back after an upgrade that succeeded: the restored database under $OLD_VERSION"
put_in_service erp_r_acme_before "$OUT/10-way-back.txt"
start_host api "$OLD_RELEASE" "$WORK/old-settings"; start_host worker "$OLD_RELEASE" "$WORK/old-settings"; wait_api
customer read --out "$OUT/people-saw-way-back.json"
same_people "$OUT/people-saw-before.json" "$OUT/people-saw-way-back.json" "the way back shows something else" "$OUT/10-way-back.txt"
sleep 5; stop_hosts
audit_chain "$OLD_RELEASE" | tee -a "$OUT/10-way-back.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "the change log after the way back"
migrator "$NEW_RELEASE" fleet plan --limit 10 --parallel 1 --as provisioning@install.test --otp "$(otp provisioning)" | tee "$OUT/10-plan.txt"
grep -q "planned: 1 database(s)" "$OUT/10-plan.txt" || die "the next upgrade does not take the customer who went back"

log "11. the way back while the hosts of $NEW_VERSION stay: closed until the copy is upgraded"
restore "$NEW_RELEASE" "$WORK/acme-before-upgrade.dump.enc" erp_r_acme_again "$OUT/11-way-back.txt" "the same backup, once more"
put_in_service erp_r_acme_again "$OUT/11-way-back.txt" --maintenance yes
start_host api "$NEW_RELEASE" "$NEW_SETTINGS"; wait_health
closed="$(answer "$HOST")"; [ "$closed" = 503 ] || die "the customer should be closed (503) until the copy is upgraded, the new API answers $closed"
echo "   before its upgrade the new API answers 503 (closed), not an error"
migrator "$NEW_RELEASE" migrate --tenant acme | tail -2 | tee -a "$OUT/11-way-back.txt"; [ "${PIPESTATUS[0]}" = 0 ] || die "migrate of the customer who went back"
start_host worker "$NEW_RELEASE" "$NEW_SETTINGS"; wait_api
customer read --out "$OUT/people-saw-upgraded-again.json"
same_people "$OUT/people-saw-before.json" "$OUT/people-saw-upgraded-again.json" "the customer upgraded once more sees something else" "$OUT/11-way-back.txt"
stop_hosts

log "upgrade rehearsal $OLD_VERSION -> $NEW_VERSION ($PROFILE) passed; reports in $OUT"
