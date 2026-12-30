#!/usr/bin/env bash
# Install a release from scratch (slice S1.53b, Build item 8; runbook docs/runbooks/release-and-install.md). Run from the unpacked release folder.
#
#   BEFORE unpacking (no code of the release runs for it; review S1.53b finding 1):
#     openssl dgst -sha256 -verify release-public.pem -signature SHA256SUMS.sig SHA256SUMS && sha256sum -c SHA256SUMS
#   then:
#     deploy/install.sh --profile onprem|saas --env /etc/erp/erp.env [--generate-keys yes] [--start yes] [--control-plane-only yes]
#
# --control-plane-only yes (S1.76d): an upgrade that leaves every customer's database as it is, for a release that goes to the customers in a fleet run
# with canaries (docs/runbooks/fleet-releases.md). Without it, step 5 migrates every customer at once. The old hosts keep running meanwhile, so the new
# settings files and units go into a folder of their own, <ERP_STATE>/release-<version>/: an old host that restarts must read its own files, not the new ones.
# Steps: check the tools; check every unpacked file against the release manifest (accidental damage; the signature was checked above); create the
# control-plane database and its owner login when missing; `migrate` (control plane, platform admin, module catalogue, token signing key); register
# the database server (cluster) and the entitlement (and pack) signing keys; create the API's and the worker's least-privilege control-plane logins; write the hosts'
# settings files and systemd units; run as root, create the service user (ERP_SERVICE_USER, default erp) and give it the state folder; optionally start
# the API and worker hosts and wait for /health. It never prints a secret and never puts one on a command line. The activation of the two platform
# admins is the next step (printed at the end): it needs two people (password and authenticator), by design (R-037, R-3471).
# Several installations on one machine (CR-229, R-3208; docs/runbooks/single-server-ubuntu.md): ERP_INSTANCE=<name> in the settings file gives this one a name. It then has a service user
# (erp-<name>) and units (erp-api-<name>, erp-worker-<name>) of its own, is started by systemd inside its limits, and is refused when it would share a folder, a key, a database server, a port
# or a console address with another installation of the machine. Without ERP_INSTANCE nothing of this applies.
# Profile onprem: one customer, local folder file store, the customer's own mail server, console reachable on the internal network only.
# Profile saas: many customers created in the console, the console's second login (cp_console) for customer actions (on premises it applies an uploaded licence).
set -euo pipefail

HERE="$(cd "$(dirname "$0")/.." && pwd)"
PROFILE="" ENV_FILE="" GENERATE="no" START="no" CONTROL_PLANE_ONLY="no"
while [ $# -gt 0 ]; do
  case "$1" in
    --profile) PROFILE="$2"; shift 2 ;;
    --env) ENV_FILE="$2"; shift 2 ;;
    --generate-keys) GENERATE="$2"; shift 2 ;;
    --start) START="$2"; shift 2 ;;
    --control-plane-only) CONTROL_PLANE_ONLY="$2"; shift 2 ;;
    *) echo "unknown option $1" >&2; exit 1 ;;
  esac
done
case "$CONTROL_PLANE_ONLY" in yes|no) ;; *) echo "--control-plane-only is yes or no" >&2; exit 1 ;; esac
[ "$CONTROL_PLANE_ONLY$START" != yesyes ] || { echo "--control-plane-only yes and --start yes exclude each other: the customers are not upgraded yet, the new hosts cannot serve them (R-2392)" >&2; exit 1; }
case "$PROFILE" in onprem|saas) ;; *) echo "--profile is onprem or saas" >&2; exit 1 ;; esac
[ -f "$ENV_FILE" ] || { echo "--env names the settings file (start from deploy/profiles/$PROFILE.env.example)" >&2; exit 1; }
step() { echo "== $*"; }
fail() { echo "install stopped: $*" >&2; exit 2; }

# Keys the operator has not set yet are made here when asked, written to the settings file only (mode 600), never printed.
if [ "$GENERATE" = "yes" ]; then
  chmod 600 "$ENV_FILE"
  # An installation that already keeps secrets has its keys: a new one could open neither the key store nor the backups made so far.
  store="$(set -a; . "$ENV_FILE"; printf '%s' "${ERP_SECRETS_FILE:-}")"
  for key in ERP_SECRETS_KEY ERP_BACKUP_KEY; do
    if ! grep -q "^$key=." "$ENV_FILE"; then
      [ -z "$store" ] || [ ! -e "$store" ] || fail "$key is missing in $ENV_FILE, but this installation already has a key store ($store): put the key back from the operations vault; a new one is never made here"
      sed -i "/^$key=/d" "$ENV_FILE"; echo "$key=$(openssl rand -base64 32)" >> "$ENV_FILE"
      echo "   $key generated into $ENV_FILE: copy it to the operations vault, away from backups (docs/runbooks/tenant-backup-restore.md)"
    fi
  done
  for pw in ERP_CP_OWNER_PASSWORD ERP_CP_API_PASSWORD ERP_CP_CONSOLE_PASSWORD ERP_CP_WORKER_PASSWORD; do
    if ! grep -q "^$pw=." "$ENV_FILE"; then sed -i "/^$pw=/d" "$ENV_FILE"; echo "$pw=$(openssl rand -hex 24)" >> "$ENV_FILE"; fi
  done
fi
unset ERP_INSTANCE # only the settings file names it
set -a; . "$ENV_FILE"; set +a
if [ -z "${ERP_INSTANCE:-}" ] && compgen -G "/etc/systemd/system/erp-api-*.service" > /dev/null; then
  fail "this machine carries installations with names (docs/runbooks/single-server-ubuntu.md), and $ENV_FILE names none: ERP_INSTANCE is missing (nothing was changed)"
fi
for v in ERP_PG_HOST ERP_PG_PORT ERP_PG_ADMIN_USER ERP_PG_ADMIN_PASSWORD ERP_REGION ERP_CLUSTER_NAME ERP_SECRETS_FILE ERP_SECRETS_KEY ERP_BACKUP_KEY \
         ERP_PLATFORM_ADMIN_EMAIL ERP_PLATFORM_ADMIN_NAME ERP_CONSOLE_HOST ERP_AUTH_ISSUER ERP_STATE ERP_CP_OWNER_PASSWORD ERP_CP_API_PASSWORD ERP_CP_WORKER_PASSWORD \
         ERP_ENTITLEMENT_KEY_ID ERP_ENTITLEMENT_PUBLIC_KEY; do
  [ -n "${!v:-}" ] || fail "$v is not set in $ENV_FILE"
done
# Two platform admins (R-3471): one asks, the other approves; with one alone no licence, no customer's status and no release can ever be changed.
ERP_PLATFORM_ADMIN2_EMAIL="${ERP_PLATFORM_ADMIN2_EMAIL:-}" ERP_PLATFORM_ADMIN2_NAME="${ERP_PLATFORM_ADMIN2_NAME:-}"
if [ -z "$ERP_PLATFORM_ADMIN2_EMAIL$ERP_PLATFORM_ADMIN2_NAME" ] && [ -e "$ERP_SECRETS_FILE" ]; then
  echo "   ERP_PLATFORM_ADMIN2_EMAIL is not set: this upgrade makes no second platform administrator (step 5 says how many are active)"
else
  [ -n "$ERP_PLATFORM_ADMIN2_EMAIL" ] && [ -n "$ERP_PLATFORM_ADMIN2_NAME" ] || fail "ERP_PLATFORM_ADMIN2_EMAIL and ERP_PLATFORM_ADMIN2_NAME name the second platform administrator, another person than the first (nothing was changed)"
  [ "${ERP_PLATFORM_ADMIN2_EMAIL,,}" != "${ERP_PLATFORM_ADMIN_EMAIL,,}" ] || fail "the two platform administrators must be two people: ERP_PLATFORM_ADMIN2_EMAIL is the first one's address (nothing was changed)"
fi
ERP_CP_DATABASE="${ERP_CP_DATABASE:-erp_control_plane}"
# Names that go into SQL or file names are checked, never pasted as they come (review S1.53b finding 11).
[[ "$ERP_CP_DATABASE" =~ ^[a-z_][a-z0-9_]{0,62}$ ]] || fail "ERP_CP_DATABASE must be lower-case letters, digits and underscores"
[[ "$ERP_ENTITLEMENT_KEY_ID" =~ ^[A-Za-z0-9._-]{1,64}$ ]] || fail "ERP_ENTITLEMENT_KEY_ID: letters, digits, dot, underscore, hyphen"
[[ -z "${ERP_PACK_KEY_ID:-}" || "$ERP_PACK_KEY_ID" =~ ^[A-Za-z0-9._-]{1,64}$ ]] || fail "ERP_PACK_KEY_ID: letters, digits, dot, underscore, hyphen"
# A value the hosts' settings files take over must not hold a single quote: systemd and a shell read it differently. Said here, before anything is changed
# (R-2501). The administrators' names and the owner's password are only in migrator.env, which only a shell reads: they may hold one.
for v in ERP_PG_HOST ERP_PG_PORT ERP_CP_API_PASSWORD ERP_CP_CONSOLE_PASSWORD ERP_CP_WORKER_PASSWORD ERP_SECRETS_FILE ERP_SECRETS_KEY ERP_BACKUP_KEY ERP_STATE ERP_FILES_STORE ERP_FILES_ROOT \
         ERP_SCAN_HOST ERP_SCAN_PORT ERP_SMTP_HOST ERP_SMTP_PORT ERP_SMTP_SECURITY ERP_MAIL_FROM ERP_PDF_NO_SANDBOX ERP_AUTH_ISSUER ERP_AUTH_AUDIENCE ERP_CONSOLE_HOST ERP_TRUSTED_PROXIES \
         ERP_API_URLS ERP_PLATFORM_ADMIN_EMAIL ERP_PLATFORM_ADMIN2_EMAIL ERP_OPERATOR_EMAIL ERP_SMTP_USERNAME \
         ERP_FILES_S3_BUCKET ERP_FILES_S3_SERVICE_URL ERP_FILES_S3_REGION ERP_FILES_S3_ACCESS_KEY_ID ERP_FILES_S3_SECRET_KEY_REF; do
  [[ "${!v:-}" != *"'"* ]] || fail "$v in $ENV_FILE holds a single quote; choose another value (nothing was changed)"
done
[[ "${ERP_LEGAL_KEEP_DAYS:-}" =~ ^[0-9]{0,5}$ ]] || fail "ERP_LEGAL_KEEP_DAYS in $ENV_FILE is a whole number of days, or empty (nothing was changed)"
INSTANCE="${ERP_INSTANCE:-}" OWN=""
[ "${ERP_FILES_STORE:-local}" != s3 ] || [ -n "${ERP_FILES_S3_BUCKET:-}" ] || fail "ERP_FILES_STORE=s3 needs ERP_FILES_S3_BUCKET in $ENV_FILE (docs/runbooks/file-store.md; nothing was changed)"
SUFFIX="${INSTANCE:+-$INSTANCE}"
SERVICE_USER="${ERP_SERVICE_USER:-erp$SUFFIX}"
[[ "$SERVICE_USER" =~ ^[a-z_][a-z0-9_-]{0,31}$ ]] || fail "ERP_SERVICE_USER is not a user name"
API_URLS="${ERP_API_URLS:-http://127.0.0.1:5080}"
# S1.76b (R-2311, review M2): which proxies the API believes about the caller's address.
. "$HERE/deploy/trusted-proxies.sh"
TRUSTED_PROXIES="$(trusted_proxies "$API_URLS" "${ERP_TRUSTED_PROXIES:-}")"
if [ -n "$TRUSTED_PROXIES" ]; then echo "   trusted proxies (each must set X-Forwarded-For itself, docs/runbooks/release-and-install.md): $TRUSTED_PROXIES"
else echo "   warning: ERP_TRUSTED_PROXIES is empty and the API listens beyond this machine: name every proxy in front of it (docs/runbooks/release-and-install.md)"; fi
if [ -n "$INSTANCE" ]; then
  umask 022
  for tool in systemd-run nft; do command -v $tool > /dev/null || fail "$tool is missing (deploy/server/machine.sh installs what several installations need)"; done
  . "$HERE/deploy/instances.sh"
  # Whoever can write into the programs owns every installation that runs them.
  loose="$(find "$HERE" ! -type l \( ! -user root -o -perm /022 \) -print -quit)"; d="$HERE"
  while [ -z "$loose" ] && [ "$d" != / ]; do d="$(dirname "$d")"; loose="$(find "$d" -maxdepth 0 \( ! -user root -o -perm /022 \))"; done
  [ -z "$loose" ] || fail "$loose can be changed by somebody else than root: chown -R root: and chmod -R go-w the release folder, and see to the folders above it (nothing was changed)"
  instance_name_ok "$INSTANCE" || fail "ERP_INSTANCE is a short name: lower-case letters and digits, at most 12, a letter first"
  [ "$(id -u)" = 0 ] || fail "an installation with a name (ERP_INSTANCE) is installed as root: its service user must not be able to read another installation"
  [ "$SERVICE_USER" = "erp-$INSTANCE" ] || fail "with ERP_INSTANCE=$INSTANCE the service user is erp-$INSTANCE; leave ERP_SERVICE_USER out"
  [ -n "${ERP_API_URLS:-}" ] || fail "with ERP_INSTANCE, ERP_API_URLS names this installation's own port"
  [ -d /run/systemd/system ] || fail "an installation with a name is run by systemd, which does not run on this machine"
  instance_key_print > /dev/null && [ -f "$ERP_ENTITLEMENT_PUBLIC_KEY" ] || fail "cannot read the entitlement key $ERP_ENTITLEMENT_PUBLIC_KEY"
  instance_collisions "$INSTANCE" || fail "two installations on one machine share nothing of the above; choose other values (nothing was changed)"
  [ ! -e "$ERP_STATE/api.env" ] || fail "$ERP_STATE holds an installation without a name; a name is given at the first installation only (nothing was changed)"
  # Everything it writes stands below /srv/erp-<name>, which may be a disk of its own: so its share of the disk is a share (R-3322).
  for folder in "$ERP_STATE" "$(dirname "$ERP_SECRETS_FILE")" "${ERP_FILES_ROOT:-$ERP_STATE/files}"; do
    instance_inside "$folder" "/srv/erp-$INSTANCE" || fail "the folder $folder is not below /srv/erp-$INSTANCE, where everything of this installation stands (nothing was changed)"
  done
  [ -d "/srv/erp-$INSTANCE/tmp" ] || fail "/srv/erp-$INSTANCE is not prepared: deploy/server/instance.sh comes first (nothing was changed)"
  # The settings folder, beside the settings file: root's alone. The hosts get their settings from systemd and need no access; what root reads later was written by root (R-3219).
  OWN="$(cd "$(dirname "$ENV_FILE")" && pwd)"
  [ "$(stat -c '%U %a' "$OWN")" = "root 700" ] || fail "the folder $OWN must belong to root with the rights 700 (deploy/server/instance.sh makes it so)"
fi
# X2 (R-3340): the credential of the database server's administrator stands in a store of its own under a key of its own. Both are the operator's: neither the hosts nor their settings files ever get
# them, and the store stands outside every folder a host can write into.
ERP_OPERATOR_SECRETS_FILE="${ERP_OPERATOR_SECRETS_FILE:-$(cd "$(dirname "$ENV_FILE")" && pwd)/operator.store}"
for folder in "$ERP_STATE" "$(dirname "$ERP_SECRETS_FILE")" "${ERP_FILES_ROOT:-$ERP_STATE/files}"; do
  case "$(realpath -m "$ERP_OPERATOR_SECRETS_FILE")" in "$(realpath -m "$folder")"/*) fail "the operator's store $ERP_OPERATOR_SECRETS_FILE stands below $folder, which the hosts can read: name another place with ERP_OPERATOR_SECRETS_FILE (nothing was changed)" ;; esac
done
if [ -z "${ERP_OPERATOR_SECRETS_KEY:-}" ]; then
  [ ! -e "$ERP_OPERATOR_SECRETS_FILE" ] || fail "ERP_OPERATOR_SECRETS_KEY is missing in $ENV_FILE, but the operator's store $ERP_OPERATOR_SECRETS_FILE exists: put the key back from the operations vault; a new one is never made here"
  ERP_OPERATOR_SECRETS_KEY="$(openssl rand -base64 32)"
  chmod 600 "$ENV_FILE"; sed -i "/^ERP_OPERATOR_SECRETS_KEY=/d" "$ENV_FILE"; [ -z "$(tail -c1 "$ENV_FILE")" ] || echo >> "$ENV_FILE"
  echo "ERP_OPERATOR_SECRETS_KEY=$ERP_OPERATOR_SECRETS_KEY" >> "$ENV_FILE"
  echo "   ERP_OPERATOR_SECRETS_KEY generated into $ENV_FILE: copy it to the operations vault with the other keys"
fi
[ "$ERP_OPERATOR_SECRETS_KEY" != "$ERP_SECRETS_KEY" ] || fail "ERP_OPERATOR_SECRETS_KEY and ERP_SECRETS_KEY are the same key; the operator's store has one of its own"
export ERP_OPERATOR_SECRETS_FILE ERP_OPERATOR_SECRETS_KEY
[ "$(id -u)" = 0 ] || echo "   warning: not installed as root, so the hosts run as the user who may read the operator's store too; install as root to keep them apart"
M=(dotnet "$HERE/migrator/Erp.Host.Migrator.dll")
if [ -n "$INSTANCE" ]; then
  # The service user and its folders come first here: the migrator may write nowhere else.
  FILES_ROOT="${ERP_FILES_ROOT:-$ERP_STATE/files}"; SECRETS_DIR="$(dirname "$ERP_SECRETS_FILE")"
  M=(instance_sandbox "$INSTANCE" "$SECRETS_DIR" "${M[@]}")
fi
# S1.74a-r1 (FR-KRN-TEN-07, R-1253): the hosts' Deployment:Mode; on premises one customer, licences verified only against the vendor keys built into the release.
DEPLOYMENT_MODE=saas
[ "$PROFILE" = "onprem" ] && DEPLOYMENT_MODE=on_prem
export Deployment__Mode="$DEPLOYMENT_MODE"

step "1. tools"
dotnet --list-runtimes | grep -q "^Microsoft.AspNetCore.App 10\." || fail "the ASP.NET Core 10 runtime is not installed (dotnet --list-runtimes)"
command -v psql >/dev/null || fail "psql is not installed (PostgreSQL 16 client)"
command -v openssl >/dev/null || fail "openssl is not installed"
for tool in pg_dump pg_restore; do command -v "$tool" >/dev/null || echo "   warning: $tool missing: backups and restore drills need the PostgreSQL 16 client tools"; done
command -v qpdf >/dev/null || echo "   warning: qpdf missing: password-protected payslip copies need it (docs/runbooks/payslips.md)"
{ command -v chromium || command -v chromium-browser || command -v google-chrome; } >/dev/null || echo "   warning: Chromium missing: PDFs (letters, payslips) need it (docs/runbooks/pdf-rendering.md)"

step "2. every unpacked file against the release manifest (the vendor's signature was checked on SHA256SUMS before unpacking)"
"${M[@]}" release verify --folder "$HERE" --unsigned yes || fail "the release folder differs from its manifest"
if [ "$PROFILE" = "onprem" ]; then
  "${M[@]}" licence trust || fail "this release carries no vendor licence key (package.sh --entitlement-trust): an on-premises installation would refuse every licence (R-1255)"
fi

export PGHOST="$ERP_PG_HOST" PGPORT="$ERP_PG_PORT" PGUSER="$ERP_PG_ADMIN_USER" PGPASSWORD="$ERP_PG_ADMIN_PASSWORD" PGDATABASE=postgres
psql_admin() { psql -v ON_ERROR_STOP=1 -qAt "$@"; }
psql_admin -c "select 1" >/dev/null || fail "cannot reach PostgreSQL at $ERP_PG_HOST:$ERP_PG_PORT as $ERP_PG_ADMIN_USER"
[ "$(psql_admin -c "show server_version_num")" -ge 160000 ] || fail "PostgreSQL 16 or newer is required"

# The control-plane logins have fixed names, so a second installation on the same server would take over the first one's (R-3208).
if [ -n "$INSTANCE" ] && [ ! -e "$OWN/installed" ]; then
  [ "$(psql_admin -c "select count(*) from pg_roles where rolname = 'erp_cp_owner'")" = 0 ] \
    || fail "the PostgreSQL server $ERP_PG_HOST:$ERP_PG_PORT already serves another installation; each has a server (cluster) of its own (nothing was changed)"
fi

# A login with its password: the password travels in the environment and is read by psql's \getenv, never on a command line (finding 11).
login() { # role, password, extra clause
  ERP_PW="$2" psql_admin -v role="$1" -v extra="$3" <<'SQL'
\getenv pw ERP_PW
select set_config('erp.pw', :'pw', false), set_config('erp.role', :'role', false), set_config('erp.extra', :'extra', false) \g /dev/null
do $$ begin
  if not exists (select 1 from pg_roles where rolname = current_setting('erp.role')) then
    execute format('create role %I login password %L %s', current_setting('erp.role'), current_setting('erp.pw'), current_setting('erp.extra'));
  end if;
end $$;
SQL
}

# A host's control-plane login in its least-privilege group role (review R-578 L1): created when missing; when it already exists (an earlier run,
# or a login made by hand as docs/runbooks/tenant-operations.md shows) its password is set from the settings file and the group role is added, so the
# host's settings file and the server always agree. Same password handling as login().
host_login() { # login, password, group role
  ERP_PW="$2" psql_admin -v role="$1" -v grp="$3" <<'SQL'
\getenv pw ERP_PW
select set_config('erp.pw', :'pw', false), set_config('erp.role', :'role', false), set_config('erp.grp', :'grp', false) \g /dev/null
do $$ begin
  if not exists (select 1 from pg_roles where rolname = current_setting('erp.role')) then
    execute format('create role %I login password %L in role %I', current_setting('erp.role'), current_setting('erp.pw'), current_setting('erp.grp'));
  else
    execute format('alter role %I with login password %L', current_setting('erp.role'), current_setting('erp.pw'));
    if not exists (select 1 from pg_auth_members m join pg_roles g on g.oid = m.roleid join pg_roles r on r.oid = m.member
                   where g.rolname = current_setting('erp.grp') and r.rolname = current_setting('erp.role')) then
      execute format('grant %I to %I', current_setting('erp.grp'), current_setting('erp.role'));
    end if;
  end if;
end $$;
SQL
}

step "3. control-plane database and its owner login"
if [ -n "$INSTANCE" ]; then
  echo "$INSTANCE" > "$OWN/installed" # before the first login: a stopped install goes on
  for folder in "$ERP_STATE" "$SECRETS_DIR"; do [ -d "$folder" ] || install -d -m 700 -o "$SERVICE_USER" -g "$SERVICE_USER" "$folder"; done
fi
login erp_cp_owner "$ERP_CP_OWNER_PASSWORD" "createrole"
if [ "$(psql_admin -v db="$ERP_CP_DATABASE" <<< "select count(*) from pg_database where datname = :'db'")" = 0 ]; then # variables only work on standard input
  psql_admin -c "create database \"$ERP_CP_DATABASE\" owner erp_cp_owner encoding 'UTF8' template template0"
fi
export ERP_CONTROL_PLANE="Host=$ERP_PG_HOST;Port=$ERP_PG_PORT;Database=$ERP_CP_DATABASE;Username=erp_cp_owner;Password=$ERP_CP_OWNER_PASSWORD"
mkdir -p "$(dirname "$ERP_SECRETS_FILE")" "$ERP_STATE"
if [ -z "$INSTANCE" ] && [ "$(id -u)" = 0 ]; then
  # The settings files stand in here, and root reads them again later: so the folder is root's. The service user's group may add files to it; the sticky bit keeps everybody from replacing
  # what is not theirs (R-3328).
  id "$SERVICE_USER" >/dev/null 2>&1 || useradd --system --no-create-home --home-dir "$ERP_STATE" --shell /usr/sbin/nologin "$SERVICE_USER"
  chown "root:$(id -g "$SERVICE_USER")" "$ERP_STATE"; chmod 1770 "$ERP_STATE"
else chmod 700 "$ERP_STATE"; fi

step "4. maintenance of each customer's licence against this release (FR-KRN-ENT-09; nothing replaced yet)"
"${M[@]}" release maintenance-check \
  || fail "the check above did not pass, its own words say why. If it names a customer whose maintenance ended before this release: keep the installed release, or apply a renewed licence first"

case "$CONTROL_PLANE_ONLY" in
  yes) step "5. migrate the control plane (the customers wait for a fleet run)"
       "${M[@]}" migrate --control-plane-only yes ;;
  no) step "5. migrate the control plane and every customer"
      "${M[@]}" migrate ;;
esac

step "6. database server, signing keys"
ERP_CLUSTER_ADMIN_PASSWORD="$ERP_PG_ADMIN_PASSWORD" "${M[@]}" cluster add --name "$ERP_CLUSTER_NAME" --region "$ERP_REGION" --host "$ERP_PG_HOST" \
  --port "$ERP_PG_PORT" --max-databases "${ERP_CLUSTER_MAX_DATABASES:-200}" --admin-user "$ERP_PG_ADMIN_USER"
key_known() { [ "$(psql_admin -d "$ERP_CP_DATABASE" -v id="$1" <<< "select count(*) from cp.signing_keys where key_id = :'id'")" != 0 ]; }
key_known "$ERP_ENTITLEMENT_KEY_ID" || "${M[@]}" signing-key add --key-id "$ERP_ENTITLEMENT_KEY_ID" --public-key "$ERP_ENTITLEMENT_PUBLIC_KEY"
if [ -n "${ERP_PACK_KEY_ID:-}" ]; then
  key_known "$ERP_PACK_KEY_ID" || "${M[@]}" signing-key add --key-id "$ERP_PACK_KEY_ID" --public-key "$ERP_PACK_PUBLIC_KEY" --purpose pack
fi

step "7. the hosts' control-plane logins (least privilege: roles cp_api, cp_worker (R-578) and cp_console)"
host_login erp_cp_api "$ERP_CP_API_PASSWORD" cp_api
host_login erp_cp_worker "$ERP_CP_WORKER_PASSWORD" cp_worker
# Both profiles (R-1379): SaaS for the console's customer actions (R-099); on premises for the tenant administrator's licence upload
# (FR-KRN-ENT-08), which writes cp.entitlements and cannot use the read-only cp_api login.
[ -n "${ERP_CP_CONSOLE_PASSWORD:-}" ] || fail "ERP_CP_CONSOLE_PASSWORD is not set"
host_login erp_cp_console "$ERP_CP_CONSOLE_PASSWORD" cp_console
CONSOLE_LINE="ConnectionStrings__ControlPlaneConsole=Host=$ERP_PG_HOST;Port=$ERP_PG_PORT;Database=$ERP_CP_DATABASE;Username=erp_cp_console;Password=$ERP_CP_CONSOLE_PASSWORD"

# The relay's login (R-3216): the name goes into the hosts' settings, the password only into the secret store.
if [ -n "${ERP_SMTP_USERNAME:-}" ] && [ -n "${ERP_SMTP_PASSWORD:-}" ]; then ERP_MAIL_PASSWORD="$ERP_SMTP_PASSWORD" ERP_PLATFORM_ACTOR="$ERP_PLATFORM_ADMIN_EMAIL" "${M[@]}" mail relay-password; fi

step "8. host settings"
umask 077
SETTINGS="$ERP_STATE"
[ -z "$INSTANCE" ] || SETTINGS="$OWN/settings"
[ "$CONTROL_PLANE_ONLY" = no ] || SETTINGS="${OWN:-$ERP_STATE}/release-$(cat "$HERE/VERSION")"
mkdir -p "$SETTINGS"
if [ "$(id -u)" = 0 ] && [ "$SETTINGS" != "$ERP_STATE" ]; then
  [ ! -L "$SETTINGS" ] && [ -d "$SETTINGS" ] || fail "$SETTINGS is not an ordinary folder"
  chown root: "$SETTINGS"; chmod 700 "$SETTINGS"
fi
# put <file>: standard input becomes that file, in one step and as a new file, whatever stood there before under this name.
put() { local new; new="$(mktemp "$(dirname "$1")/.new.XXXXXXXX")"; cat > "$new"; chmod "${2:-600}" "$new"; mv -fT "$new" "$1"; }
quoted() { sed -E "s/^([A-Za-z_][A-Za-z0-9_]*)=(.*)$/\\1='\\2'/"; }
FILES_ROOT="${ERP_FILES_ROOT:-$ERP_STATE/files}" SECRETS_DIR="$(dirname "$ERP_SECRETS_FILE")"
mkdir -p "$FILES_ROOT" "$ERP_STATE/backups" "$ERP_STATE/logs"
# Values are single-quoted: a connection string holds ';', and a shell that sources the file must read '$' or '`' in a password literally, as systemd
# does (finding 11). A value holding a single quote was refused at the start; migrator.env, which only a shell reads, may hold one ('\'').
hosts_file() { # api|worker
  local text; text="$(cat)"; case "$text" in *"'"*) fail "a setting of $1.env holds a single quote; choose another value" ;; esac
  quoted <<< "$text" | put "$SETTINGS/$1.env"
}
# The file store: for both hosts, and for the operator program, which makes and removes the files of test copies and reads archived months.
file_store() {
  echo "Files__Store=${ERP_FILES_STORE:-local}"
  echo "Files__Root=$FILES_ROOT"
  [ -z "${ERP_FILES_S3_BUCKET:-}" ] || echo "Files__S3__Bucket=$ERP_FILES_S3_BUCKET"
  [ -z "${ERP_FILES_S3_SERVICE_URL:-}" ] || echo "Files__S3__ServiceUrl=$ERP_FILES_S3_SERVICE_URL"
  [ -z "${ERP_FILES_S3_REGION:-}" ] || echo "Files__S3__Region=$ERP_FILES_S3_REGION"
  [ -z "${ERP_FILES_S3_ACCESS_KEY_ID:-}" ] || echo "Files__S3__AccessKeyId=$ERP_FILES_S3_ACCESS_KEY_ID"
  [ -z "${ERP_FILES_S3_SECRET_KEY_REF:-}" ] || echo "Files__S3__SecretKeyRef=$ERP_FILES_S3_SECRET_KEY_REF"
}
common() {
  file_store
  cat <<EOF
ERP_SECRETS_FILE=$ERP_SECRETS_FILE
ERP_SECRETS_KEY=$ERP_SECRETS_KEY
Files__Scan__Host=${ERP_SCAN_HOST:-127.0.0.1}
Files__Scan__Port=${ERP_SCAN_PORT:-3310}
Mail__Smtp__Host=${ERP_SMTP_HOST:-}
Mail__Smtp__Port=${ERP_SMTP_PORT:-587}
Mail__Smtp__Security=${ERP_SMTP_SECURITY:-starttls}
Mail__From=${ERP_MAIL_FROM:-}${ERP_SMTP_USERNAME:+
Mail__Smtp__Username=$ERP_SMTP_USERNAME
Mail__Smtp__PasswordRef=platform/mail-smtp-password}
Pdf__NoSandbox=${ERP_PDF_NO_SANDBOX:-false}
Deployment__Mode=$DEPLOYMENT_MODE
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
  [ -z "${ERP_LEGAL_KEEP_DAYS:-}" ] || echo "Platform__Offboarding__LegalKeepDays=$ERP_LEGAL_KEEP_DAYS" # G19 (R-3373): without it no customer can ever be deleted
  echo "ERP_BACKUP_KEY=$ERP_BACKUP_KEY"
  echo "Network__TrustedProxies=$TRUSTED_PROXIES"
  echo "ASPNETCORE_URLS=$API_URLS"
} | hosts_file api
{
  common
  # R-578: the worker's own login (role cp_worker: reads customers and licences, writes licence states, licence events, usage readings,
  # audit anchors and platform audit rows, nothing else on the control plane); never the owner login, which stays with the migrator.
  # The database server's administrator credential is not in the store of common(): it stands in the operator's own (X2, R-3340).
  echo "ERP_CONTROL_PLANE=Host=$ERP_PG_HOST;Port=$ERP_PG_PORT;Database=$ERP_CP_DATABASE;Username=erp_cp_worker;Password=$ERP_CP_WORKER_PASSWORD"
  echo "ERP_PLATFORM_ACTOR=$ERP_PLATFORM_ADMIN_EMAIL"
  echo "Alerts__OperatorEmail=${ERP_OPERATOR_EMAIL:-}"
} | hosts_file worker
{
  echo "ERP_CONTROL_PLANE=$ERP_CONTROL_PLANE"
  echo "ERP_SECRETS_FILE=$ERP_SECRETS_FILE"
  echo "ERP_SECRETS_KEY=$ERP_SECRETS_KEY"
  echo "ERP_OPERATOR_SECRETS_FILE=$ERP_OPERATOR_SECRETS_FILE" # the operator's only, never in api.env or worker.env
  echo "ERP_OPERATOR_SECRETS_KEY=$ERP_OPERATOR_SECRETS_KEY"
  echo "ERP_BACKUP_KEY=$ERP_BACKUP_KEY"
  echo "ERP_PLATFORM_ACTOR=$ERP_PLATFORM_ADMIN_EMAIL"
  echo "ERP_PLATFORM_ADMIN_EMAIL=$ERP_PLATFORM_ADMIN_EMAIL" # `migrate` by hand asks for both
  echo "ERP_PLATFORM_ADMIN_NAME=$ERP_PLATFORM_ADMIN_NAME"
  [ -z "$ERP_PLATFORM_ADMIN2_EMAIL" ] || printf '%s\n' "ERP_PLATFORM_ADMIN2_EMAIL=$ERP_PLATFORM_ADMIN2_EMAIL" "ERP_PLATFORM_ADMIN2_NAME=$ERP_PLATFORM_ADMIN2_NAME"
  echo "Deployment__Mode=$DEPLOYMENT_MODE"
  echo "ERP_BACKUP_FOLDER=$ERP_STATE/backups"
  file_store
} | sed "s/'/'\\\\''/g" | quoted | put "$SETTINGS/migrator.env"
umask 022

# The mark of this installation in the file store and the backup folder (G19, R-3721): without it no customer can be deleted, so a store that cannot be marked now is said, and stops nothing else.
MARK=("${M[@]}"); [ -z "$INSTANCE" ] || MARK=(instance_sandbox "$INSTANCE" "$FILES_ROOT $ERP_STATE/backups" dotnet "$HERE/migrator/Erp.Host.Migrator.dll")
(set -a; . "$SETTINGS/migrator.env"; set +a; "${MARK[@]}" installation mark) || echo "   the stores are not all marked (above); see docs/runbooks/customer-leaves.md before a customer is deleted"

# The hosts' own folders belong to the service user (finding 6), the settings files and units to root (R-3328).
if [ "$(id -u)" = 0 ]; then
  if [ -n "$INSTANCE" ]; then chown -R "$SERVICE_USER:" "$ERP_STATE" "$SECRETS_DIR" "$FILES_ROOT"
  else
    find "$ERP_STATE" -mindepth 1 -maxdepth 1 ! -name '*.env' ! -name 'erp-*.service' ! -name '*.pid' ! -name 'release-*' -exec chown -hR "$SERVICE_USER:" {} +
    find "$ERP_STATE" -mindepth 1 -maxdepth 1 -type d -name 'release-*' -exec chown -hR root: {} + -exec chmod 700 {} + # of releases before this rule
    for folder in "$SECRETS_DIR" "$FILES_ROOT"; do [ "$(realpath "$folder")" = "$(realpath "$ERP_STATE")" ] || chown -hR "$SERVICE_USER:" "$folder"; done
  fi
else
  SERVICE_USER="$(id -un)" # not root: the hosts run as the user who installs
fi
echo "   written: $SETTINGS/api.env, worker.env, migrator.env (mode 600, owner $(id -un); they hold secrets)"
if [ -n "$INSTANCE" ]; then
  # The units are also how the other installations know this one (instances.sh), so they are always put in place, except while customers wait for a fleet run.
  UNITS="$INSTANCE_UNITS"; [ "$CONTROL_PLANE_ONLY" = no ] || UNITS="$SETTINGS"
  instance_only_ports "$HERE/deploy" || fail "the hosts were not started"
  for unit in erp-api erp-worker; do
    ports=""; [ $unit = erp-worker ] || ports="$(instance_ports "$API_URLS" | tr '\n' ' ')"
    sed -e "s|@RELEASE@|$HERE|g" -e "s|@STATE@|$SETTINGS|g" -e "s|@USER@|$SERVICE_USER|g" -e "s|^ExecStart=|&$INSTANCE_ONLY_PORTS $ports-- |" -e "s|^\(Description=.*\)|\1 ($INSTANCE)\nX-State=$ERP_STATE\nX-EntitlementKey=$(instance_key_print)|" \
      "$HERE/deploy/systemd/$unit.service" > "$UNITS/$unit-$INSTANCE.service"
    mkdir -p "$UNITS/$unit-$INSTANCE.service.d"
    sed -e "s|@INSTANCE@|$INSTANCE|g" -e "s|@EXTRA@|$OWN/hosts-extra.env|g" -e "s|@WRITES@|$ERP_STATE $(dirname "$ERP_SECRETS_FILE") $FILES_ROOT|g" -e "s|@TMP@|/srv/erp-$INSTANCE/tmp/${unit#erp-}|g" \
      "$HERE/deploy/systemd/instance.conf" > "$UNITS/$unit-$INSTANCE.service.d/10-instance.conf"
  done
  systemctl daemon-reload
  echo "   systemd units: $UNITS/erp-api-$INSTANCE.service, erp-worker-$INSTANCE.service (run as $SERVICE_USER)"
  [ "$CONTROL_PLANE_ONLY" = yes ] || instances_firewall || fail "the installations are not shut off from each other; the hosts were not started"
else
for unit in erp-api erp-worker; do
  sed -e "s|@RELEASE@|$HERE|g" -e "s|@STATE@|$SETTINGS|g" -e "s|@USER@|$SERVICE_USER|g" "$HERE/deploy/systemd/$unit.service" | put "$SETTINGS/$unit.service" 644
done
echo "   systemd units: $SETTINGS/erp-api.service, erp-worker.service (run as $SERVICE_USER; copy to /etc/systemd/system and enable them)"
fi

if [ "$START" = "yes" ] && [ -n "$INSTANCE" ]; then
  step "9. start the hosts (systemd, as $SERVICE_USER)"
  systemctl enable -q "erp-api-$INSTANCE" "erp-worker-$INSTANCE"
  systemctl restart "erp-api-$INSTANCE" "erp-worker-$INSTANCE"
  URL="${API_URLS%%;*}"
  for _ in $(seq 1 180); do if curl -fsS -o /dev/null "$URL/health" 2>/dev/null; then break; fi; sleep 1; done
  curl -fsS -o /dev/null "$URL/health" || fail "the API did not answer /health within 3 minutes (journalctl -u erp-api-$INSTANCE)"
  sleep 3
  systemctl is-active -q "erp-worker-$INSTANCE" || fail "the worker stopped (journalctl -u erp-worker-$INSTANCE)"
  echo "   API healthy at $URL; worker running"
elif [ "$START" = "yes" ]; then
  step "9. start the hosts (as $SERVICE_USER)"
  # As the systemd units start them: each host gets the settings of its own file and nothing else. This script's environment holds the database
  # administrator's and the control-plane owner's passwords; a host must never inherit them.
  # Whoever installs reads that file, the service user need not; the log is opened by the service user, in whose folder it stands.
  run_host='set -a; . "$1"; set +a; cd "$2" && exec "${@:5}" bash -c '"'"'exec dotnet "$0" > "$1" 2>&1'"'"' "$3" "$4"'
  clean=(env -i "PATH=$PATH" "HOME=$ERP_STATE" "LANG=${LANG:-C.UTF-8}")
  [ -z "${DOTNET_ROOT:-}" ] || clean+=("DOTNET_ROOT=$DOTNET_ROOT")
  as_user=()
  [ "$(id -u)" != 0 ] || as_user=(runuser -u "$SERVICE_USER" --)
  for host in api worker; do
    dll="Erp.Host.$( [ $host = api ] && echo Api || echo Worker ).dll"
    (nohup "${clean[@]}" bash -c "$run_host" host "$SETTINGS/$host.env" "$HERE/$host" "$dll" "$ERP_STATE/logs/$host.log" "${as_user[@]}" > /dev/null 2>&1 & echo $! | put "$ERP_STATE/$host.pid")
  done
  URL="$(set -a; . "$SETTINGS/api.env"; echo "${ASPNETCORE_URLS%%;*}")"
  for _ in $(seq 1 60); do
    if curl -fsS -o /dev/null "$URL/health" 2>/dev/null; then break; fi; sleep 1
  done
  curl -fsS -o /dev/null "$URL/health" || fail "the API did not answer /health within 60 s (see $ERP_STATE/logs/api.log)"
  sleep 3
  kill -0 "$(cat "$ERP_STATE/worker.pid")" 2>/dev/null || fail "the worker stopped (see $ERP_STATE/logs/worker.log)"
  echo "   API healthy at $URL; worker running (pids in $ERP_STATE/*.pid)"
fi

step "next: activate the platform administrators, each their own link (two people: password and authenticator app of their own)"
for admin in "$ERP_PLATFORM_ADMIN_EMAIL" ${ERP_PLATFORM_ADMIN2_EMAIL:+"$ERP_PLATFORM_ADMIN2_EMAIL"}; do
  if [ -n "$INSTANCE" ]; then echo "   $HERE/deploy/server/migrator.sh $INSTANCE platform admin-link --email $admin --host $ERP_CONSOLE_HOST"; else
  echo "   (set -a; . $SETTINGS/migrator.env; set +a; dotnet $HERE/migrator/Erp.Host.Migrator.dll platform admin-link --email $admin --host $ERP_CONSOLE_HOST)"
  fi
done
if [ "$PROFILE" = "onprem" ]; then
  echo "   then an admin invites a person with the provisioning role in the console (the admin role may not create customers; the link is e-mailed),"
  echo "   and that person provisions the customer: entitlement draft and sign (vendor), tenant provision ... --as <their e-mail> --otp <authenticator code>"
  echo "   (docs/runbooks/tenant-operations.md)"
else
  echo "   then an admin invites people with the provisioning role, who create customers in the console wizard (docs/runbooks/platform-console.md)"
fi
echo "install of $(cat "$HERE/VERSION") ($PROFILE) done"
