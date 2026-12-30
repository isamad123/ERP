#!/usr/bin/env bash
# Install test of a release archive on a clean PostgreSQL server (slice S1.53b, Build item 8 acceptance: "a clean machine installs the release and passes
# the smoke suite; checksums verify"). Run by the release workflow on a fresh runner, and by hand (docs/runbooks/release-and-install.md):
#
#   build/release/test/install-test.sh --archive out/release/erp-1.0.0-onprem.tar.gz --profile onprem|saas \
#       --pg-host 127.0.0.1 --pg-port 5432 --pg-admin-user postgres --pg-admin-password <pw> [--release-public-key release-public.pem] [--workdir dir] [--api-port 5180]
# With --release-public-key the vendor's signature of SHA256SUMS (SHA256SUMS.sig beside the archive) is checked with openssl before anything is unpacked.
#
# The PostgreSQL server must be new (the install creates its logins and the control-plane database). The test plays the vendor (an entitlement key and
# a signed entitlement made for the test) and the two platform admins (activation with a test authenticator), provisions one customer through the
# command line, runs the smoke suite against it, works with it on the console (console_steps.py), waits for the worker to run the customer's first scheduled jobs, checks the worker reported a narrow
# control-plane login, runs the install a second time after a hand change to the worker's login (review R-578 L1 and L2), and stops the hosts.
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
ARCHIVE="" PROFILE="" PGH="" PGP="" PGU="" PGPW="" PUBLIC_KEY="" WORK="" API_PORT=5180 ENT_KEY=""
while [ $# -gt 0 ]; do
  case "$1" in
    --archive) ARCHIVE="$2"; shift 2 ;;
    --profile) PROFILE="$2"; shift 2 ;;
    --pg-host) PGH="$2"; shift 2 ;;
    --pg-port) PGP="$2"; shift 2 ;;
    --pg-admin-user) PGU="$2"; shift 2 ;;
    --pg-admin-password) PGPW="$2"; shift 2 ;;
    --release-public-key) PUBLIC_KEY="$2"; shift 2 ;;
    --workdir) WORK="$2"; shift 2 ;;
    --api-port) API_PORT="$2"; shift 2 ;;
    --entitlement-key) ENT_KEY="$2"; shift 2 ;; # S1.74a-r1: the test vendor key whose public key the test package carries (onprem, R-1255)
    *) echo "unknown option $1" >&2; exit 1 ;;
  esac
done
[ -f "$ARCHIVE" ] && [ -n "$PROFILE" ] && [ -n "$PGH" ] && [ -n "$PGP" ] && [ -n "$PGU" ] || { echo "see the usage in $0" >&2; exit 1; }
WORK="${WORK:-$(mktemp -d)}"
mkdir -p "$WORK"
chmod 755 "$WORK" # the service user (when installed as root) reads the release folder
started=$(date +%s)
log() { echo "[$(( $(date +%s) - started ))s] $*"; }

log "1. the vendor's signature and the checksums, before unpacking (no code of the release runs for this)"
SUMS="$(dirname "$ARCHIVE")/SHA256SUMS"
[ -f "$SUMS" ] || { echo "no SHA256SUMS next to the archive" >&2; exit 2; }
if [ -n "$PUBLIC_KEY" ]; then openssl dgst -sha256 -verify "$PUBLIC_KEY" -signature "$SUMS.sig" "$SUMS"; else echo "  (an unsigned test build: no signature checked)"; fi
(cd "$(dirname "$ARCHIVE")" && sha256sum -c --ignore-missing SHA256SUMS)
tar -xzf "$ARCHIVE" -C "$WORK"
RELEASE="$(find "$WORK" -mindepth 1 -maxdepth 1 -type d -name 'erp-*' | head -1)"
VERSION="$(cat "$RELEASE/VERSION")"
M=(dotnet "$RELEASE/migrator/Erp.Host.Migrator.dll")

log "2. the vendor's side for the test: an entitlement key pair"
KEYS="$WORK/keys"; mkdir -p "$KEYS"
if [ -n "$ENT_KEY" ]; then cp "$ENT_KEY" "$KEYS/ent-private.pem"; else
openssl ecparam -name prime256v1 -genkey -noout 2>/dev/null | openssl pkcs8 -topk8 -nocrypt -out "$KEYS/ent-private.pem"; fi
openssl ec -in "$KEYS/ent-private.pem" -pubout -out "$KEYS/ent-public.pem" 2>/dev/null

log "3. settings of the $PROFILE profile (the operator relay is a local mail catcher: the console e-mails activation links)"
SMTP_PORT=$((API_PORT + 1000))
# Clean-up is armed before anything is started, so a run that stops early (a failed install included) leaves no mail catcher or host running to
# disturb the next run on the same machine (found in the review of R-578: a leftover catcher on the port took the next run's e-mails).
STATE="$WORK/state"
SINK=""
stop() { for p in api worker; do [ -f "$STATE/$p.pid" ] && kill "$(cat "$STATE/$p.pid")" 2>/dev/null || true; done; [ -n "$SINK" ] && kill "$SINK" 2>/dev/null || true; }
trap stop EXIT
python3 "$HERE/smtp_sink.py" --port "$SMTP_PORT" --out "$WORK/mails" & SINK=$!
CONSOLE="console.install.test"
CUSTOMER_HOST="acme.install.test"
ENV="$WORK/erp.env"
sed -e "s|^ERP_PG_HOST=.*|ERP_PG_HOST=$PGH|" -e "s|^ERP_PG_PORT=.*|ERP_PG_PORT=$PGP|" -e "s|^ERP_PG_ADMIN_USER=.*|ERP_PG_ADMIN_USER=$PGU|" \
    -e "s|^ERP_PG_ADMIN_PASSWORD=.*|ERP_PG_ADMIN_PASSWORD=$PGPW|" -e "s|^ERP_STATE=.*|ERP_STATE=$WORK/state|" \
    -e "s|^ERP_SECRETS_FILE=.*|ERP_SECRETS_FILE=$WORK/state/secrets/secret-store.json|" -e "s|^ERP_FILES_ROOT=.*|ERP_FILES_ROOT=$WORK/state/files|" \
    -e "s|^ERP_CONSOLE_HOST=.*|ERP_CONSOLE_HOST=$CONSOLE|" -e "s|^ERP_PLATFORM_ADMIN_EMAIL=.*|ERP_PLATFORM_ADMIN_EMAIL=admin@install.test|" \
    -e "s|^ERP_ENTITLEMENT_KEY_ID=.*|ERP_ENTITLEMENT_KEY_ID=ent-test-1|" -e "s|^ERP_ENTITLEMENT_PUBLIC_KEY=.*|ERP_ENTITLEMENT_PUBLIC_KEY=$KEYS/ent-public.pem|" \
    -e "s|^ERP_API_URLS=.*|ERP_API_URLS=http://127.0.0.1:$API_PORT|" -e "s|^ERP_REGION=.*|ERP_REGION=pk-1|" \
    -e "s|^ERP_SMTP_HOST=.*|ERP_SMTP_HOST=127.0.0.1|" -e "s|^ERP_SMTP_PORT=.*|ERP_SMTP_PORT=$SMTP_PORT|" -e "s|^ERP_SMTP_SECURITY=.*|ERP_SMTP_SECURITY=none|" \
    -e "s|^ERP_MAIL_FROM=.*|ERP_MAIL_FROM=no-reply@install.test|" \
    -e "s|^ERP_PLATFORM_ADMIN_NAME=.*|ERP_PLATFORM_ADMIN_NAME=\"Test O'Neil\"|" \
    -e "s|^ERP_PLATFORM_ADMIN2_EMAIL=.*|ERP_PLATFORM_ADMIN2_EMAIL=admin2@install.test|" -e "s|^ERP_PLATFORM_ADMIN2_NAME=.*|ERP_PLATFORM_ADMIN2_NAME=\"Test Second\"|" \
    "$RELEASE/deploy/profiles/$PROFILE.env.example" > "$ENV"
chmod 600 "$ENV"

log "4. install"
"$HERE/trusted-proxies-test.sh"
"$HERE/instances-test.sh"
# Two platform administrators or none of it (G31, R-3471): with one alone nothing could ever be approved. Refused before the first step.
for second in "" "Admin@install.test"; do
  sed "s|^ERP_PLATFORM_ADMIN2_EMAIL=.*|ERP_PLATFORM_ADMIN2_EMAIL=$second|" "$ENV" > "$WORK/one-admin.env"; chmod 600 "$WORK/one-admin.env"
  if "$RELEASE/deploy/install.sh" --profile "$PROFILE" --env "$WORK/one-admin.env" --generate-keys yes --start no > "$WORK/one-admin.log" 2>&1; then echo "install.sh took one administrator only" >&2; exit 9; fi
  grep -q "platform administrator.*nothing was changed" "$WORK/one-admin.log" && ! grep -q "^== " "$WORK/one-admin.log" || { cat "$WORK/one-admin.log" >&2; exit 9; }
done
echo "  ok    refused before the first step: no second administrator, and the same person twice"
"$RELEASE/deploy/install.sh" --profile "$PROFILE" --env "$ENV" --generate-keys yes --start yes
[ "$(. "$STATE/api.env"; printf '%s' "$Network__TrustedProxies")" = "127.0.0.1,::1" ] || { echo "api.env does not trust the proxy on this machine" >&2; exit 3; }
echo "  ok    api.env trusts the proxy on this machine"
# Without the mark of the installation no customer can be deleted (R-3721).
for store in "$(. "$STATE/api.env"; printf '%s' "$Files__Root")" "$STATE/backups"; do [ -s "$store/erp-installation.json" ] || { echo "$store does not carry the installation's mark" >&2; exit 3; }; done
echo "  ok    the file store and the backup folder carry the mark of this installation"
# The hosts hold what their own settings file gives them, never what install.sh worked with (S1.76d review, M4).
for host in api worker; do
  first="$(cat "$STATE/$host.pid")"; family="$first $(pgrep -P "$first" || true)"
  for process in $family; do
    for name in ERP_PG_ADMIN_PASSWORD ERP_CP_OWNER_PASSWORD PGPASSWORD ERP_OPERATOR_SECRETS_KEY ERP_OPERATOR_SECRETS_FILE; do
      ! tr '\0' '\n' < "/proc/$process/environ" | grep -q "^$name=" || { echo "the running $host holds $name" >&2; exit 7; }
    done
    ! tr '\0' '\n' < "/proc/$process/environ" | grep -q "erp_cp_owner" || { echo "the running $host holds the control-plane owner's login" >&2; exit 7; }
  done
done
echo "  ok    the running hosts hold no password of the database administrator or the control-plane owner"
# X2 (R-3340): the administrator's credential stands in the operator's store only, under the operator's key; the hosts' store holds the console's narrower login.
OPERATORS="$WORK/operator.store" HOSTS="$STATE/secrets/secret-store.json" ADMINISTRATOR=cluster/main/admin
of_env() { (. "$ENV"; printf '%s' "${!1:-}"); }
in_store() { ERP_SECRETS_KEY="$(of_env "$2")" python3 "$HERE/secret_store.py" names --file "$1" | grep -xF "$3" > /dev/null; } # store, name of its key in the settings file, reference
credentials_apart() {
  ! grep -q OPERATOR "$STATE/api.env" "$STATE/worker.env" || { echo "a host's settings file names the operator's store" >&2; exit 7; }
  [ "$(stat -c %a "$OPERATORS")" = 600 ] && in_store "$OPERATORS" ERP_OPERATOR_SECRETS_KEY "$ADMINISTRATOR" || { echo "the operator's store does not hold the administrator's credential" >&2; exit 7; }
  ! in_store "$HOSTS" ERP_SECRETS_KEY "$ADMINISTRATOR" || { echo "the store of the hosts holds the administrator's credential" >&2; exit 7; }
  in_store "$HOSTS" ERP_SECRETS_KEY cluster/main/console || { echo "the store of the hosts holds no login of the console" >&2; exit 7; }
}
credentials_apart
echo "  ok    the administrator's credential stands in the operator's store only"
set -a; . "$STATE/migrator.env"; set +a

log "5. the two platform admins activate, each with their own link (password and authenticator)"
activate_admin() { # name, password
  local link token
  link="$("${M[@]}" platform admin-link --email "$1@install.test" --host "$CONSOLE" | grep -o 'token=[^ ]*' | cut -d= -f2)"
  token="$(python3 -c 'import sys, urllib.parse; print(urllib.parse.unquote(sys.argv[1]))' "$link")"
  # --token=<value>: a token may begin with a hyphen, which would read as an option (S1.76d, R-2402).
  python3 "$HERE/platform_admin.py" activate --url "http://127.0.0.1:$API_PORT" --host "$CONSOLE" --token="$token" --password "$2" --state "$WORK/$1.json"
}
activate_admin admin "Install-Test-2026!"
activate_admin admin2 "Install-Test2-2026!"

log "6. the admin invites a provisioning person (the admin's role may not create customers); the link arrives by e-mail"
python3 "$HERE/platform_admin.py" invite --url "http://127.0.0.1:$API_PORT" --host "$CONSOLE" --state "$WORK/admin.json" --email prov@install.test --role provisioning
PROV_TOKEN="$(python3 "$HERE/platform_admin.py" link --mails "$WORK/mails" --to prov@install.test)"
python3 "$HERE/platform_admin.py" activate --url "http://127.0.0.1:$API_PORT" --host "$CONSOLE" --token="$PROV_TOKEN" --password "Install-Prov-2026!" --state "$WORK/prov.json"

python3 "$HERE/platform_admin.py" invite --url "http://127.0.0.1:$API_PORT" --host "$CONSOLE" --state "$WORK/admin.json" --email support@install.test --role support
SUPPORT_TOKEN="$(python3 "$HERE/platform_admin.py" link --mails "$WORK/mails" --to support@install.test)"
python3 "$HERE/platform_admin.py" activate --url "http://127.0.0.1:$API_PORT" --host "$CONSOLE" --token="$SUPPORT_TOKEN" --password "Install-Help-2026!" --state "$WORK/support.json"

log "7. the customer: a signed entitlement and provisioning through the command line"
"${M[@]}" entitlement draft --edition business --tenant acme --out "$WORK/acme-payload.json"
if [ "$PROFILE" = "onprem" ]; then # S1.74a-r1 (R-1253): an on-premises installation takes only a licence issued for on premises
  python3 -c 'import json, sys; p = json.load(open(sys.argv[1])); p["claims"]["deployment"] = "on_prem"; json.dump(p, open(sys.argv[1], "w"), indent=2)' "$WORK/acme-payload.json"
fi
"${M[@]}" entitlement sign --payload "$WORK/acme-payload.json" --key-id ent-test-1 --private-key "$KEYS/ent-private.pem" --out "$WORK/acme-entitlement.json"
"${M[@]}" tenant provision --code acme --name "Acme Install Test" --host "$CUSTOMER_HOST" --region pk-1 --country PK --currency PKR --size-profile sme \
  --cluster main --legal-name "Acme Install Test (Private) Limited" --admin-email hr.admin@acme.install.test --admin-name "Acme HR Admin" \
  --entitlement "$WORK/acme-entitlement.json" --as prov@install.test --otp "$(python3 "$HERE/platform_admin.py" code --state "$WORK/prov.json")" > "$WORK/provision.log" 2>&1 \
  || { grep -v 'token=' "$WORK/provision.log" >&2; echo "provisioning failed" >&2; exit 3; }
grep -v 'token=' "$WORK/provision.log" # the first administrator's activation link is a secret: never printed
"${M[@]}" tenant list | awk -F'\t' '$1 == "acme" && $2 == "active" { found = 1 } END { exit !found }' || { echo "the customer is not active" >&2; exit 3; }

log "8. smoke suite (the API learns new host names within its host cache time, 30 s)"
for _ in $(seq 1 45); do
  [ "$(curl -s -o /dev/null -w '%{http_code}' -H "Host: $CUSTOMER_HOST" "http://127.0.0.1:$API_PORT/api/kernel/branding")" = 200 ] && break; sleep 1
done
"$RELEASE/deploy/smoke.sh" --url "http://127.0.0.1:$API_PORT" --console "$CONSOLE" --customer "$CUSTOMER_HOST"

python3 "$HERE/platform_admin.py" backup --url "http://127.0.0.1:$API_PORT" --host "$CONSOLE" --state "$WORK/support.json" --email support@install.test --password "Install-Help-2026!" --to acme \
  || { echo "the console could not back the customer up (see $STATE/logs/api.log)" >&2; exit 4; }
echo "  ok    a customer action of the console works with the console's login"

log "   the console's work on the installed system (G31): a second person approves, a licence changes, the customer is suspended and resumed, a test copy is made twice"
python3 "$HERE/console_steps.py" --url "http://127.0.0.1:$API_PORT" --console "$CONSOLE" --customer-host "$CUSTOMER_HOST" --code acme --mails "$WORK/mails" --work "$WORK" \
  --migrator "$RELEASE/migrator/Erp.Host.Migrator.dll" --key-id ent-test-1 --private-key "$KEYS/ent-private.pem"
# The second copy is retired with the operator command: its database, its files and its secrets go, the customer's stay.
FILES="$STATE/files/tenants"; mkdir -p "$FILES/acme-uat/files" "$FILES/acme/files"; touch "$FILES/acme-uat/files/of-the-copy" "$FILES/acme/files/of-the-customer"
otp() { python3 "$HERE/platform_admin.py" code --state "$WORK/prov.json"; }
if env -u Files__Store -u Files__Root "${M[@]}" tenant environment retire --code acme-uat --reason "install test" --as prov@install.test --otp "$(otp)" > "$WORK/retire.log" 2>&1; then echo "a copy was retired without its file store" >&2; exit 9; fi
grep -q "Files__Store and Files__Root .*nothing was done" "$WORK/retire.log" || { cat "$WORK/retire.log" >&2; exit 9; }
"${M[@]}" tenant environment retire --code acme-uat --reason "install test" --as prov@install.test --otp "$(otp)"
[ ! -e "$FILES/acme-uat" ] && [ -e "$FILES/acme/files/of-the-customer" ] || { echo "after the retirement: $(ls "$FILES")" >&2; exit 9; }
echo "  ok    the operator command retires a copy with its files, and does nothing when it does not know the file store"

log "9. the worker runs the customer's scheduled jobs"
export PGPASSWORD="$PGPW"
ran=0
for _ in $(seq 1 120); do
  ran="$(psql -h "$PGH" -p "$PGP" -U "$PGU" -d erp_t_acme -qAt -c "select count(*) from job.runs where status = 'succeeded'" 2>/dev/null || echo 0)"
  [ "${ran:-0}" -gt 0 ] && break; sleep 2
done
[ "${ran:-0}" -gt 0 ] || { echo "the worker ran no job of the customer within 4 minutes (see $STATE/logs/worker.log)" >&2; exit 4; }
echo "  ok    the worker ran $ran job(s) of the customer"

log "10. the worker said at start that its control-plane login is narrow (review R-578 L2)"
grep -q "control-plane login erp_cp_worker is narrow" "$STATE/logs/worker.log" || { echo "the worker did not report a narrow control-plane login (see $STATE/logs/worker.log)" >&2; exit 5; }
echo "  ok    the worker reported a narrow control-plane login"

log "11. a second install run repairs the worker's login after a change by hand (review R-578 L1)"
for p in api worker; do [ -f "$STATE/$p.pid" ] && kill "$(cat "$STATE/$p.pid")" 2>/dev/null || true; done
psql -h "$PGH" -p "$PGP" -U "$PGU" -d postgres -v ON_ERROR_STOP=1 -qc "revoke cp_worker from erp_cp_worker" -c "alter role erp_cp_worker password 'changed-by-hand'"
"$RELEASE/deploy/install.sh" --profile "$PROFILE" --env "$ENV" --start no
WCS="$(. "$STATE/worker.env"; printf '%s' "$ERP_CONTROL_PLANE")" # read as the hosts read it (install.sh single-quotes every value)
field() { echo "$WCS" | tr ';' '\n' | awk -F= -v k="$1" '$1 == k { print substr($0, length(k) + 2) }'; }
member="$(PGPASSWORD="$(field Password)" psql -h "$PGH" -p "$PGP" -U "$(field Username)" -d "$(field Database)" -qAt -c "select pg_has_role('cp_worker', 'MEMBER')")"
[ "$member" = "t" ] || { echo "after the second run the worker's login is not in cp_worker or its password does not match worker.env" >&2; exit 6; }
echo "  ok    the worker's login connects with the password of worker.env and is in cp_worker again"

log "12. a lost key is never replaced by a new one on an installation that has a key store (S1.76d review, L7)"
grep -v "^ERP_BACKUP_KEY=" "$ENV" > "$WORK/without-key.env"; chmod 600 "$WORK/without-key.env"
if "$RELEASE/deploy/install.sh" --profile "$PROFILE" --env "$WORK/without-key.env" --generate-keys yes --start no > "$WORK/without-key.log" 2>&1; then echo "install.sh made a new backup key" >&2; exit 8; fi
grep -q "ERP_BACKUP_KEY is missing" "$WORK/without-key.log" || { cat "$WORK/without-key.log" >&2; exit 8; }
echo "  ok    refused: ERP_BACKUP_KEY is missing and the installation has a key store"

log "13. an apostrophe: allowed in the administrator's name, refused at the start where a host's settings file would hold it (R-2501)"
[ "$(. "$STATE/migrator.env"; printf '%s' "$ERP_PLATFORM_ADMIN_NAME")" = "Test O'Neil" ] || { echo "migrator.env does not give back the administrator's name" >&2; exit 9; }
sed "s|^ERP_MAIL_FROM=.*|ERP_MAIL_FROM=\"o'neil@install.test\"|" "$ENV" > "$WORK/apostrophe.env"; chmod 600 "$WORK/apostrophe.env"
if "$RELEASE/deploy/install.sh" --profile "$PROFILE" --env "$WORK/apostrophe.env" --generate-keys yes --start no > "$WORK/apostrophe.log" 2>&1; then echo "install.sh took a sender with an apostrophe" >&2; exit 9; fi
grep -q "ERP_MAIL_FROM .*holds a single quote" "$WORK/apostrophe.log" && ! grep -q "^== " "$WORK/apostrophe.log" || { cat "$WORK/apostrophe.log" >&2; exit 9; }
echo "  ok    the administrator Test O'Neil is installed; a sender with an apostrophe is refused before the first step"

log "14. an installation of an older release: its administrator's credential stood in the store of the hosts and there was no operator's store; the upgrade moves it (X2, R-3340)"
FROM_KEY="$(of_env ERP_OPERATOR_SECRETS_KEY)" ERP_SECRETS_KEY="$(of_env ERP_SECRETS_KEY)" python3 "$HERE/secret_store.py" copy --file "$HOSTS" --source "$OPERATORS" --name "$ADMINISTRATOR"
rm "$OPERATORS"; sed -i '/^ERP_OPERATOR_SECRETS_KEY=/d' "$ENV"
in_store "$HOSTS" ERP_SECRETS_KEY "$ADMINISTRATOR" || { echo "the older installation was not set up" >&2; exit 10; }
unset ERP_OPERATOR_SECRETS_FILE ERP_OPERATOR_SECRETS_KEY
"$RELEASE/deploy/install.sh" --profile "$PROFILE" --env "$ENV" --start no > "$WORK/older.log" 2>&1 || { tail -20 "$WORK/older.log" >&2; exit 10; }
grep "^cluster main:.*taken out of the hosts' store" "$WORK/older.log" || { echo "the upgrade does not say that it moved the credential" >&2; exit 10; }
credentials_apart
echo "  ok    moved into the operator's store, under a new key in the settings file"
sed '/^ERP_OPERATOR_SECRETS_KEY=/d' "$ENV" > "$WORK/no-operator-key.env"; chmod 600 "$WORK/no-operator-key.env"
if "$RELEASE/deploy/install.sh" --profile "$PROFILE" --env "$WORK/no-operator-key.env" --start no > "$WORK/no-operator-key.log" 2>&1; then echo "install.sh made a second operator's key" >&2; exit 10; fi
grep -q "ERP_OPERATOR_SECRETS_KEY is missing" "$WORK/no-operator-key.log" || { cat "$WORK/no-operator-key.log" >&2; exit 10; }
echo "  ok    refused: the operator's key is missing and its store exists"

log "install test of $VERSION ($PROFILE) passed"
