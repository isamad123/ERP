#!/usr/bin/env bash
# Install a release from scratch (slice S1.53b, Build item 8; runbook docs/runbooks/release-and-install.md). Run from the unpacked release folder.
#
#   deploy/install.sh --profile onprem|saas --env /etc/erp/erp.env (--public-key vendor-release-public.pem | --unsigned yes)
#                     [--generate-keys yes] [--start yes]
#
# Steps: check the tools; verify the release (signature and every file's checksum) before anything runs; create the control-plane database and its
# owner login when missing; `migrate` (control plane, platform admin, module catalogue, token signing key); register the database server (cluster)
# and the entitlement (and pack) signing keys; create the API's least-privilege control-plane logins; write the hosts' settings files; optionally
# start the API and worker hosts and wait for /health. It never prints a secret. The first platform admin's activation link is the next step
# (printed at the end): it needs a person (password and authenticator), by design (R-037).
# Profile onprem: one customer, local folder file store, the customer's own mail server, console reachable on the internal network only.
# Profile saas: many customers created in the console, the console's second login (cp_console) for customer actions.
set -euo pipefail

HERE="$(cd "$(dirname "$0")/.." && pwd)"
PROFILE="" ENV_FILE="" PUBLIC_KEY="" UNSIGNED="no" GENERATE="no" START="no"
while [ $# -gt 0 ]; do
  case "$1" in
    --profile) PROFILE="$2"; shift 2 ;;
    --env) ENV_FILE="$2"; shift 2 ;;
    --public-key) PUBLIC_KEY="$2"; shift 2 ;;
    --unsigned) UNSIGNED="$2"; shift 2 ;;
    --generate-keys) GENERATE="$2"; shift 2 ;;
    --start) START="$2"; shift 2 ;;
    *) echo "unknown option $1" >&2; exit 1 ;;
  esac
done
case "$PROFILE" in onprem|saas) ;; *) echo "--profile is onprem or saas" >&2; exit 1 ;; esac
[ -f "$ENV_FILE" ] || { echo "--env names the settings file (start from deploy/profiles/$PROFILE.env.example)" >&2; exit 1; }
step() { echo "== $*"; }
fail() { echo "install stopped: $*" >&2; exit 2; }

# Keys the operator has not set yet are made here when asked, written to the settings file only (mode 600), never printed.
if [ "$GENERATE" = "yes" ]; then
  chmod 600 "$ENV_FILE"
  for key in ERP_SECRETS_KEY ERP_BACKUP_KEY; do
    if ! grep -q "^$key=." "$ENV_FILE"; then
      sed -i "/^$key=/d" "$ENV_FILE"; echo "$key=$(openssl rand -base64 32)" >> "$ENV_FILE"
      echo "   $key generated into $ENV_FILE: copy it to the operations vault, away from backups (docs/runbooks/tenant-backup-restore.md)"
    fi
  done
  for pw in ERP_CP_OWNER_PASSWORD ERP_CP_API_PASSWORD ERP_CP_CONSOLE_PASSWORD; do
    if ! grep -q "^$pw=." "$ENV_FILE"; then sed -i "/^$pw=/d" "$ENV_FILE"; echo "$pw=$(openssl rand -hex 24)" >> "$ENV_FILE"; fi
  done
fi
set -a; . "$ENV_FILE"; set +a
for v in ERP_PG_HOST ERP_PG_PORT ERP_PG_ADMIN_USER ERP_PG_ADMIN_PASSWORD ERP_REGION ERP_CLUSTER_NAME ERP_SECRETS_FILE ERP_SECRETS_KEY ERP_BACKUP_KEY \
         ERP_PLATFORM_ADMIN_EMAIL ERP_PLATFORM_ADMIN_NAME ERP_CONSOLE_HOST ERP_AUTH_ISSUER ERP_STATE ERP_CP_OWNER_PASSWORD ERP_CP_API_PASSWORD \
         ERP_ENTITLEMENT_KEY_ID ERP_ENTITLEMENT_PUBLIC_KEY; do
  [ -n "${!v:-}" ] || fail "$v is not set in $ENV_FILE"
done
ERP_CP_DATABASE="${ERP_CP_DATABASE:-erp_control_plane}"
M=(dotnet "$HERE/migrator/Erp.Host.Migrator.dll")

step "1. tools"
dotnet --list-runtimes | grep -q "^Microsoft.AspNetCore.App 10\." || fail "the ASP.NET Core 10 runtime is not installed (dotnet --list-runtimes)"
command -v psql >/dev/null || fail "psql is not installed (PostgreSQL 16 client)"
command -v openssl >/dev/null || fail "openssl is not installed"
for tool in pg_dump pg_restore; do command -v "$tool" >/dev/null || echo "   warning: $tool missing: backups and restore drills need the PostgreSQL 16 client tools"; done
command -v qpdf >/dev/null || echo "   warning: qpdf missing: password-protected payslip copies need it (docs/runbooks/payslips.md)"
{ command -v chromium || command -v chromium-browser || command -v google-chrome; } >/dev/null || echo "   warning: Chromium missing: PDFs (letters, payslips) need it (docs/runbooks/pdf-rendering.md)"

step "2. verify the release before anything runs"
if [ -n "$PUBLIC_KEY" ]; then "${M[@]}" release verify --folder "$HERE" --public-key "$PUBLIC_KEY" || fail "the release does not verify"
elif [ "$UNSIGNED" = "yes" ]; then "${M[@]}" release verify --folder "$HERE" --public-key /dev/null --unsigned yes || fail "the release does not verify"
else fail "give --public-key <the vendor's release public key> (or --unsigned yes for a test build)"; fi

export PGHOST="$ERP_PG_HOST" PGPORT="$ERP_PG_PORT" PGUSER="$ERP_PG_ADMIN_USER" PGPASSWORD="$ERP_PG_ADMIN_PASSWORD" PGDATABASE=postgres
psql_admin() { psql -v ON_ERROR_STOP=1 -qAt "$@"; }
psql_admin -c "select 1" >/dev/null || fail "cannot reach PostgreSQL at $ERP_PG_HOST:$ERP_PG_PORT as $ERP_PG_ADMIN_USER"
[ "$(psql_admin -c "show server_version_num")" -ge 160000 ] || fail "PostgreSQL 16 or newer is required"

step "3. control-plane database and its owner login"
if [ "$(psql_admin -c "select count(*) from pg_roles where rolname = 'erp_cp_owner'")" = 0 ]; then
  psql_admin -v pw="$ERP_CP_OWNER_PASSWORD" <<'SQL'
create role erp_cp_owner login createrole password :'pw';
SQL
fi
if [ "$(psql_admin -c "select count(*) from pg_database where datname = '$ERP_CP_DATABASE'")" = 0 ]; then
  psql_admin -c "create database $ERP_CP_DATABASE owner erp_cp_owner encoding 'UTF8' template template0"
fi
export ERP_CONTROL_PLANE="Host=$ERP_PG_HOST;Port=$ERP_PG_PORT;Database=$ERP_CP_DATABASE;Username=erp_cp_owner;Password=$ERP_CP_OWNER_PASSWORD"
mkdir -p "$(dirname "$ERP_SECRETS_FILE")" "$ERP_STATE"
chmod 700 "$ERP_STATE"

step "4. migrate the control plane"
"${M[@]}" migrate

step "5. database server, signing keys"
ERP_CLUSTER_ADMIN_PASSWORD="$ERP_PG_ADMIN_PASSWORD" "${M[@]}" cluster add --name "$ERP_CLUSTER_NAME" --region "$ERP_REGION" --host "$ERP_PG_HOST" \
  --port "$ERP_PG_PORT" --max-databases "${ERP_CLUSTER_MAX_DATABASES:-200}" --admin-user "$ERP_PG_ADMIN_USER"
if [ "$(psql_admin -d "$ERP_CP_DATABASE" -c "select count(*) from cp.signing_keys where key_id = '$ERP_ENTITLEMENT_KEY_ID'")" = 0 ]; then
  "${M[@]}" signing-key add --key-id "$ERP_ENTITLEMENT_KEY_ID" --public-key "$ERP_ENTITLEMENT_PUBLIC_KEY"
fi
if [ -n "${ERP_PACK_KEY_ID:-}" ] && [ "$(psql_admin -d "$ERP_CP_DATABASE" -c "select count(*) from cp.signing_keys where key_id = '$ERP_PACK_KEY_ID'")" = 0 ]; then
  "${M[@]}" signing-key add --key-id "$ERP_PACK_KEY_ID" --public-key "$ERP_PACK_PUBLIC_KEY" --purpose pack
fi

step "6. the API's control-plane logins (least privilege: roles cp_api and, for SaaS, cp_console)"
psql_admin -v pw="$ERP_CP_API_PASSWORD" <<'SQL'
select set_config('erp.pw', :'pw', false) \g /dev/null
do $$ begin
  if not exists (select 1 from pg_roles where rolname = 'erp_cp_api') then
    execute format('create role erp_cp_api login password %L in role cp_api', current_setting('erp.pw'));
  end if;
end $$;
SQL
CONSOLE_LINE=""
if [ "$PROFILE" = "saas" ]; then
  [ -n "${ERP_CP_CONSOLE_PASSWORD:-}" ] || fail "ERP_CP_CONSOLE_PASSWORD is not set"
  psql_admin -v pw="$ERP_CP_CONSOLE_PASSWORD" <<'SQL'
select set_config('erp.pw', :'pw', false) \g /dev/null
do $$ begin
  if not exists (select 1 from pg_roles where rolname = 'erp_cp_console') then
    execute format('create role erp_cp_console login password %L in role cp_console', current_setting('erp.pw'));
  end if;
end $$;
SQL
  CONSOLE_LINE="ConnectionStrings__ControlPlaneConsole=Host=$ERP_PG_HOST;Port=$ERP_PG_PORT;Database=$ERP_CP_DATABASE;Username=erp_cp_console;Password=$ERP_CP_CONSOLE_PASSWORD"
fi

step "7. host settings"
umask 077
FILES_ROOT="${ERP_FILES_ROOT:-$ERP_STATE/files}"
mkdir -p "$FILES_ROOT" "$ERP_STATE/backups" "$ERP_STATE/logs"
common() {
  cat <<EOF
ERP_SECRETS_FILE=$ERP_SECRETS_FILE
ERP_SECRETS_KEY=$ERP_SECRETS_KEY
Files__Store=${ERP_FILES_STORE:-local}
Files__Root=$FILES_ROOT
Files__Scan__Host=${ERP_SCAN_HOST:-127.0.0.1}
Files__Scan__Port=${ERP_SCAN_PORT:-3310}
Mail__Smtp__Host=${ERP_SMTP_HOST:-}
Mail__Smtp__Port=${ERP_SMTP_PORT:-587}
Mail__Smtp__Security=${ERP_SMTP_SECURITY:-starttls}
Mail__From=${ERP_MAIL_FROM:-}
Pdf__NoSandbox=${ERP_PDF_NO_SANDBOX:-false}
DOTNET_ENVIRONMENT=Production
ASPNETCORE_ENVIRONMENT=Production
EOF
}
{
  common
  echo "ConnectionStrings__ControlPlane=Host=$ERP_PG_HOST;Port=$ERP_PG_PORT;Database=$ERP_CP_DATABASE;Username=erp_cp_api;Password=$ERP_CP_API_PASSWORD"
  [ -n "$CONSOLE_LINE" ] && echo "$CONSOLE_LINE"
  echo "Auth__Issuer=$ERP_AUTH_ISSUER"
  echo "Auth__Audience=${ERP_AUTH_AUDIENCE:-erp-api}"
  echo "Platform__HostNames=$ERP_CONSOLE_HOST"
  echo "Web__Root=$HERE/web"
  echo "Texts__ShippedPath=$HERE/web/shipped-texts.json"
  echo "Migrations__Root=$HERE/migrator/migrations"
  echo "Backup__Folder=$ERP_STATE/backups"
  echo "ERP_BACKUP_KEY=$ERP_BACKUP_KEY"
  echo "Network__TrustedProxies=${ERP_TRUSTED_PROXIES:-}"
  echo "ASPNETCORE_URLS=${ERP_API_URLS:-http://127.0.0.1:5080}"
} > "$ERP_STATE/api.env"
{
  common
  echo "ERP_CONTROL_PLANE=Host=$ERP_PG_HOST;Port=$ERP_PG_PORT;Database=$ERP_CP_DATABASE;Username=erp_cp_owner;Password=$ERP_CP_OWNER_PASSWORD"
  echo "ERP_PLATFORM_ACTOR=$ERP_PLATFORM_ADMIN_EMAIL"
  echo "Alerts__OperatorEmail=${ERP_OPERATOR_EMAIL:-}"
} > "$ERP_STATE/worker.env"
{
  echo "ERP_CONTROL_PLANE=$ERP_CONTROL_PLANE"
  echo "ERP_SECRETS_FILE=$ERP_SECRETS_FILE"
  echo "ERP_SECRETS_KEY=$ERP_SECRETS_KEY"
  echo "ERP_BACKUP_KEY=$ERP_BACKUP_KEY"
  echo "ERP_PLATFORM_ACTOR=$ERP_PLATFORM_ADMIN_EMAIL"
} > "$ERP_STATE/migrator.env"
# Values are quoted: a connection string holds ';', which a shell or systemd would otherwise split (a value must not contain '"').
for f in api worker migrator; do sed -i -E 's/^([A-Za-z_][A-Za-z0-9_]*)=(.*)$/\1="\2"/' "$ERP_STATE/$f.env"; done
umask 022
echo "   written: $ERP_STATE/api.env, worker.env, migrator.env (mode 600; they hold secrets)"
for unit in erp-api erp-worker; do
  sed -e "s|@RELEASE@|$HERE|g" -e "s|@STATE@|$ERP_STATE|g" "$HERE/deploy/systemd/$unit.service" > "$ERP_STATE/$unit.service"
done
echo "   systemd units: $ERP_STATE/erp-api.service, erp-worker.service (copy to /etc/systemd/system and enable them)"

if [ "$START" = "yes" ]; then
  step "8. start the hosts"
  for host in api worker; do
    (set -a; . "$ERP_STATE/$host.env"; set +a; cd "$HERE/$host"
     nohup dotnet "Erp.Host.$( [ $host = api ] && echo Api || echo Worker ).dll" > "$ERP_STATE/logs/$host.log" 2>&1 & echo $! > "$ERP_STATE/$host.pid")
  done
  URL="$(grep '^ASPNETCORE_URLS=' "$ERP_STATE/api.env" | cut -d= -f2 | tr -d '"' | cut -d';' -f1)"
  for _ in $(seq 1 60); do
    if curl -fsS -o /dev/null "$URL/health"; then break; fi; sleep 1
  done
  curl -fsS -o /dev/null "$URL/health" || fail "the API did not answer /health within 60 s (see $ERP_STATE/logs/api.log)"
  kill -0 "$(cat "$ERP_STATE/worker.pid")" 2>/dev/null || fail "the worker stopped (see $ERP_STATE/logs/worker.log)"
  echo "   API healthy at $URL; worker running (pids in $ERP_STATE/*.pid)"
fi

step "next: activate the first platform admin (a person: password and authenticator app)"
echo "   (set -a; . $ERP_STATE/migrator.env; set +a; dotnet $HERE/migrator/Erp.Host.Migrator.dll platform admin-link --email $ERP_PLATFORM_ADMIN_EMAIL --host $ERP_CONSOLE_HOST)"
if [ "$PROFILE" = "onprem" ]; then
  echo "   then the admin invites a person with the provisioning role in the console (the admin role may not create customers; the link is e-mailed),"
  echo "   and that person provisions the customer: entitlement draft and sign (vendor), tenant provision ... --as <their e-mail> --otp <authenticator code>"
  echo "   (docs/runbooks/tenant-operations.md)"
else
  echo "   then create customers in the console wizard (docs/runbooks/platform-console.md)"
fi
echo "install of $(cat "$HERE/VERSION") ($PROFILE) done"
