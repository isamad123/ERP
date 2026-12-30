# Two or more installations on one machine (CR-229, R-3208 to R-3210). Sourced by install.sh when the settings file names ERP_INSTANCE, and by the scripts in deploy/server.
#
# An installation is known by the units install.sh wrote: erp-api.service (the one installation without a name) or erp-api-<name>.service. The unit names its settings file, and that file
# says which folders, keys, database server and ports it uses, so there is no second list that could go wrong.

INSTANCE_UNITS="${INSTANCE_UNITS:-/etc/systemd/system}"

instance_name_ok() { [[ "$1" =~ ^[a-z][a-z0-9]{0,11}$ ]]; }

# instance_list: the names of the installations on this machine, one a line; the one without a name is "-".
instance_list() {
  local unit name
  for unit in "$INSTANCE_UNITS"/erp-api.service "$INSTANCE_UNITS"/erp-api-*.service; do
    [ -f "$unit" ] || continue
    name="$(basename "$unit" .service)"; name="${name#erp-api}"; name="${name#-}"
    echo "${name:--}"
  done
}

instance_exists() { [ "$1" != "" ] && [ -f "$(instance_unit "$1")" ]; }
instance_unit() { if [ "$1" = - ]; then echo "$INSTANCE_UNITS/erp-api.service"; else echo "$INSTANCE_UNITS/erp-api-$1.service"; fi; }
instance_unit_value() { sed -n "s|^$2=||p" "$(instance_unit "$1")" | head -1; } # name, key
instance_settings() { dirname "$(instance_unit_value "$1" EnvironmentFile)"; }     # the folder of api.env, worker.env and migrator.env in use
instance_release() { dirname "$(instance_unit_value "$1" WorkingDirectory)"; }

# One value of an installation's api.env. The line is only read, never run: root must not run what a service user could have written (R-3219).
instance_value() { sed -n "s/^$2='\(.*\)'\$/\1/p" "$(instance_settings "$1")/api.env" 2>/dev/null | head -1; }
instance_operator_key() { sed -n "s/^ERP_OPERATOR_SECRETS_KEY='\(.*\)'\$/\1/p" "$(instance_settings "$1")/migrator.env" 2>/dev/null | head -1; } # the operator's file; empty where there is no such store
instance_cp_field() { instance_value "$1" ConnectionStrings__ControlPlane | tr ';' '\n' | sed -n "s/^$2=//p"; }
instance_bucket() { local at="${1%/}"; [ -z "$2" ] || echo "${at:-Amazon S3} $2"; } # address of the S3 store, bucket: what makes a bucket one
instance_state() { local s; s="$(instance_unit_value "$1" X-State)"; [ -n "$s" ] || { s="$(instance_settings "$1")"; case "$s" in */release-*) s="$(dirname "$s")" ;; esac; }; echo "$s"; }

# The names one machine can have for itself are one name; ports of http addresses.
instance_host() { case "$1" in localhost|127.*|::1|'[::1]') echo 127.0.0.1 ;; *) echo "$1" ;; esac; }
instance_ports() { tr ';' '\n' <<< "$1" | sed -nE 's|^https?://.*:([0-9]+)/?$|\1|p'; }
instance_inside() { case "$(realpath -m "$1")/" in "$(realpath -m "$2")"/*) return 0 ;; *) return 1 ;; esac; } # is $1 the folder $2 or below it

# instance_collisions <name>: compares the settings of this install (the variables of install.sh) with every other installation of the machine and prints each thing they would share.
# Never prints a secret. Exit code 1 = something is shared.
instance_collisions() {
  local other found=0 theirs mine key
  say() { echo "   $1 is also used by the installation '$other'" >&2; found=1; }
  while read -r other; do
    [ "$other" != "$1" ] || continue
    [ "$(instance_unit_value "$other" User)" != "$SERVICE_USER" ] || say "the service user $SERVICE_USER"
    for theirs in "$(instance_state "$other")" "$(dirname "$(instance_value "$other" ERP_SECRETS_FILE)")" "$(instance_value "$other" Files__Root)" "$(instance_value "$other" Backup__Folder)"; do
      [ -n "$theirs" ] && [ "$theirs" != . ] || continue
      for mine in "$ERP_STATE" "$(dirname "$ERP_SECRETS_FILE")" "${ERP_FILES_ROOT:-$ERP_STATE/files}"; do
        if instance_inside "$mine" "$theirs" || instance_inside "$theirs" "$mine"; then say "the folder $mine"; fi
      done
    done
    # One bucket would hold the files of both under the same names (tenants/<code>/).
    mine="$(instance_bucket "${ERP_FILES_S3_SERVICE_URL:-}" "${ERP_FILES_S3_BUCKET:-}")"
    theirs="$(instance_bucket "$(instance_value "$other" Files__S3__ServiceUrl)" "$(instance_value "$other" Files__S3__Bucket)")"
    [ -z "$mine" ] || [ "$mine" != "$theirs" ] || say "the S3 bucket $ERP_FILES_S3_BUCKET"
    [ "$(instance_host "$(instance_cp_field "$other" Host)"):$(instance_cp_field "$other" Port)" != "$(instance_host "$ERP_PG_HOST"):$ERP_PG_PORT" ] || say "the PostgreSQL server $ERP_PG_HOST:$ERP_PG_PORT"
    for mine in $(instance_ports "$API_URLS"); do
      for theirs in $(instance_ports "$(instance_value "$other" ASPNETCORE_URLS)"); do [ "$mine" != "$theirs" ] || say "the port $mine"; done
    done
    [ "$(instance_value "$other" Platform__HostNames)" != "$ERP_CONSOLE_HOST" ] || say "the console address $ERP_CONSOLE_HOST"
    [ "$(instance_value "$other" Auth__Issuer)" != "$ERP_AUTH_ISSUER" ] || say "ERP_AUTH_ISSUER"
    for key in ERP_SECRETS_KEY ERP_BACKUP_KEY; do [ "$(instance_value "$other" "$key")" != "${!key}" ] || say "the key $key"; done
    theirs="$(instance_operator_key "$other")"; [ -z "$theirs" ] || [ "$theirs" != "${ERP_OPERATOR_SECRETS_KEY:-}" ] || say "the key ERP_OPERATOR_SECRETS_KEY"
    [ "$(instance_cp_field "$other" Password)" != "$ERP_CP_API_PASSWORD" ] || say "the password ERP_CP_API_PASSWORD"
    [ "$(instance_unit_value "$other" X-EntitlementKey)" != "$(instance_key_print)" ] || say "the entitlement key: a licence signed for one installation would open the other"
  done < <(instance_list)
  return "$found"
}

# The fingerprint of the entitlement key; kept in the unit (systemd ignores names that start with X-), because the settings of a running installation do not hold the key.
instance_key_print() { openssl pkey -pubin -in "$ERP_ENTITLEMENT_PUBLIC_KEY" -outform DER 2>/dev/null | sha256sum | cut -d' ' -f1; }

# instance_sandbox <name> <folders it may write into, blanks between> <command> ...: runs an operator program of one installation as root, able to write into these folders only (and in its share of
# the machine). The program writes into the secret store's folder, which belongs to the service user: a link planted there would else lead root to any file of the machine (R-3219). So no folder of
# root's whose name somebody could know may be among them. Its settings (every ERP_ and Files__ variable of the caller) go through a pipe: what systemd knows about a unit everybody on the machine may read.
# Before the program starts, the list of mounts inside must name each of these folders (R-3395).
# The operator's store (R-3340) stands in such a folder: the program works on a copy in a new folder of an unknown name, and the copy takes the store's place when it was changed.
instance_sandbox() {
  local name="$1" writes="$2"; shift 2
  if [ -n "${ERP_OPERATOR_SECRETS_FILE:-}" ]; then
    local store="$ERP_OPERATOR_SECRETS_FILE" stage code=0
    stage="$(mktemp -d "$(dirname "$store")/.operator.XXXXXXXX")" || return 1
    [ ! -e "$store" ] || cp -p "$store" "$stage/store" || { rm -rf "$stage"; return 1; }
    ERP_OPERATOR_SECRETS_FILE="$stage/store" instance_sandboxed "$name" "$writes $stage" "$@" || code=$?
    if [ -e "$stage/store" ] && ! cmp -s "$stage/store" "$store"; then chmod 600 "$stage/store" && mv -fT "$stage/store" "$store" || code=1; fi
    rm -rf "$stage"; return "$code"
  fi
  instance_sandboxed "$name" "$writes" "$@"
}
instance_sandboxed() {
  local name="$1" folder writes="" props=() v; shift
  for folder in $1; do [ -d "$folder" ] || continue; writes="$writes $folder"; props+=(-p "ReadWritePaths=$folder"); done; shift
  { for v in "${!ERP_@}" "${!Files__@}" Deployment__Mode; do [ -z "${!v+x}" ] || printf 'export %s=%q\n' "$v" "${!v}"; done; } \
    | systemd-run -q --pipe --wait --collect --slice="erp_$name.slice" -p ProtectSystem=strict -p ProtectHome=read-only "${props[@]}" -p "WorkingDirectory=$PWD" \
      -p UMask=0077 -p NoNewPrivileges=true -p ProtectKernelTunables=true -p ProtectControlGroups=true -E DOTNET_CLI_TELEMETRY_OPTOUT=1 -E DOTNET_EnableDiagnostics=0 -E "PATH=$PATH" \
      /bin/bash -c 'for f in $1; do while read -r _ _ _ _ at _; do [ "$at" != "$f" ] || continue 2; done < /proc/self/mountinfo; echo "$f is not an ordinary folder; nothing was started" >&2; exit 5; done
        shift; . /dev/stdin; exec "$@" < /dev/null' sandbox "$writes" "$@"
}

# instance_apart <name> <systemd properties> <command> ...: runs a job of one installation as root in that installation's own share of the machine and without a sight of the others: what it
# stores is written by a service user, who could have laid links. Ended with the signal of Ctrl-C, the one restic tidies up after (R-3742).
instance_apart() {
  local name="$1" other hidden=(); shift
  for other in /srv/erp-* /etc/erp/*/; do case "${other%/}" in "/srv/erp-$name"|"/etc/erp/$name") ;; *) [ ! -d "$other" ] || hidden+=(-p "InaccessiblePaths=${other%/}") ;; esac; done
  systemd-run -q --pipe --wait --collect --slice="erp_$name.slice" "${hidden[@]}" -E ERP_IN_SLICE=1 -p KillSignal=SIGINT -p Nice=10 "$@"
}

# A program gets only the settings it needs (R-3740): the storage's login and password go to restic alone, and what runs as another user starts with an empty environment.
# instance_store <name> <variable of backup.env that names the place> <what restic shall do> ...
instance_store() {
  local name="$1" which="$2"; shift 2
  (set -a; . "/etc/erp/$name/backup.env"; RESTIC_REPOSITORY="${!which:-}" RESTIC_CACHE_DIR="/var/cache/erp-backup-$name" RESTIC_PROGRESS_FPS=0.01 GOGC=20 GOMAXPROCS=2; exec restic "$@")
}
# instance_as <system user> <program> ...: with nothing but the address of the database server and the login of the run (as_guest), when the caller has set them. The environment is emptied here and
# not named on a command line: everybody on the machine may read those.
instance_as() { (
  user="$1"; shift
  for v in $(compgen -e); do case "$v" in PGHOST|PGPORT|PGUSER|PGCONNECT_TIMEOUT|PGPASSWORD|PGOPTIONS|GUEST_PASSWORD) ;; *) unset "$v" 2> /dev/null || export -n "$v" ;; esac; done
  export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin; exec runuser -u "$user" -- env PATH=/usr/local/bin:/usr/bin:/bin HOME=/nonexistent LANG=C.UTF-8 TZ=UTC "$@"
); }
# instance_secret_store <name> <file>: a copy of the encrypted secret store, read as its owner (root would follow a link to anywhere) and only up to a size no secret store has (R-3745).
instance_secret_store() {
  local most=67108864
  instance_as "erp-$1" timeout 60 head -c $((most + 1)) "$(instance_value "$1" ERP_SECRETS_FILE)" > "$2" || { echo "the secret store cannot be read" >&2; return 1; }
  [ -s "$2" ] && [ "$(stat -c %s "$2")" -le "$most" ] || { rm -f "$2"; echo "the secret store is empty or larger than 64 MB: that is none" >&2; return 1; }
}

# instance_own_store <name> <variable of backup.env>: is it filled in, a place nobody else on this machine names, with a password and a login no other installation has? Never prints a value.
instance_own_store() {
  local file="/etc/erp/$1/backup.env" other v mine pass login theirs
  [ -f "$file" ] || { echo "$file is missing" >&2; return 1; }
  mine="$(. "$file"; printf '%s' "${!2:-}")" pass="$(. "$file"; printf '%s' "${RESTIC_PASSWORD:-}")" login="$(. "$file"; printf '%s' "${AWS_ACCESS_KEY_ID:-}")"
  [ -n "$mine" ] && [ -n "$pass" ] || { echo "$2 or RESTIC_PASSWORD is not set in $file" >&2; return 1; }
  for other in /etc/erp/*/backup.env; do
    for v in RESTIC_REPOSITORY RESTIC_REPOSITORY_CONTINUOUS RESTIC_PASSWORD AWS_ACCESS_KEY_ID; do
      theirs="$(. "$other"; printf '%s' "${!v:-}")"; [ -n "$theirs" ] || continue
      case "$v" in RESTIC_REPOSITORY*) [ "$other $v" != "$file $2" ] || continue ;; *) [ "$other" != "$file" ] || continue ;; esac
      [ "${theirs%/}" != "${mine%/}" ] && [ "$theirs" != "$pass" ] && [ "$theirs" != "$login" ] || { echo "$other names the same store, the same password or the same login" >&2; return 1; }
    done
  done
}

# instance_databases <control database> <a database that must be there, or nothing>: the databases of the server that PGHOST names, the control database first; the caller brings pg and a login of the run (instance_guest_begin). PostgreSQL marks a
# database before it drops it, and then lets nobody in: when the drop was cut short it stays like that. Such a one is named and left out, unless somebody needs it (R-3878).
instance_databases() {
  local dropped used db
  [ "$(pg psql -d postgres -qAtXc "select datconnlimit from pg_database where datname = '$1' and datconnlimit <> -2")" ] || { echo "the control database $1 is missing, or marked as deleted" >&2; return 1; }
  dropped="$(pg psql -d postgres -qAtXc "select datname from pg_database where datconnlimit = -2 order by 1")" || return 1
  if [ -n "$dropped" ]; then
    used="$(instance_guest_for "$1" && as_guest psql -d "$1" -qAtXc "select database_name from cp.tenant_databases where status <> 'retired'")" || return 1
    while read -r db; do
      ! grep -qxF -- "$db" <<< "$used"$'\n'"$2" || { echo "$(printf %q "$db") is needed, but PostgreSQL marked it as deleted: nobody can open it any more" >&2; return 1; }
      echo "  NOTE  $(printf %q "$db") is left out: PostgreSQL marked it as deleted, and nobody can open it; remove what is left of it with DROP DATABASE" >&2
    done <<< "$dropped"
  fi
  pg psql -d postgres -qAtXc "select datname from pg_database where not datistemplate and datconnlimit <> -2 and datname <> 'postgres' order by datname <> '$1', datname"
}

# instance_pg_conf <name>: the settings of the database server belong to root; its user reads them (R-3744). Refuses when something else than plain files and folders lies there.
instance_pg_conf() {
  local conf="/etc/postgresql/16/$1" group="erp-$1-db" odd log=""
  [ "$(readlink "$conf/log" 2> /dev/null)" != "/srv/erp-$1/log/postgresql.log" ] || log="$conf/log" # Ubuntu's own link to the log
  chown -h "root:$group" "$conf"; chmod 750 "$conf"
  odd="$(find "$conf" ! -type d ! -type f ! -path "$log")"; [ -z "$odd" ] || { echo "$odd is not an ordinary file: look who put it there; nothing was changed" >&2; return 1; }
  find "$conf" -mindepth 1 -type d -exec chown "root:$group" {} + -exec chmod 750 {} +
  odd="$(find "$conf" ! -type d ! -type f ! -path "$log")"; [ -z "$odd" ] || { echo "$odd is not an ordinary file: look who put it there; nothing was changed" >&2; return 1; }
  find "$conf" -type f -exec chown "root:$group" {} + -exec chmod 640 {} +
}

# What of /etc/erp/<name> belongs in the vault: with these files and a backup, an installation can be built again on another machine.
INSTANCE_VAULT_FILES="erp.env operator.store backup.env ent-public.pem hosts-extra.env proxy.env size"
# instance_vault_print <name>: a fingerprint of these files; kept when the vault's copy was proved, compared by the daily check. (The files hold long random keys: the fingerprint gives nothing away.)
instance_vault_print() { local f; for f in $INSTANCE_VAULT_FILES; do [ ! -e "/etc/erp/$1/$f" ] || sha256sum < "/etc/erp/$1/$f"; done | sha256sum | cut -d' ' -f1; }

# The program that limits where a unit may listen stands outside the releases: these come and go, a database server's unit stays.
INSTANCE_ONLY_PORTS=/usr/local/lib/erp/only-ports INSTANCE_KEEP_LOG=/usr/local/lib/erp/keep-log
instance_only_ports() { # folder of deploy: puts it in place, and asks the kernel whether it can do it
  install -d -m 755 -o root -g root "$(dirname "$INSTANCE_ONLY_PORTS")"; install -m 755 -o root -g root "$1/server/only-ports" "$INSTANCE_ONLY_PORTS.new"; mv -f "$INSTANCE_ONLY_PORTS.new" "$INSTANCE_ONLY_PORTS"
  "$INSTANCE_ONLY_PORTS" --check
}

# instance_room <folder> <bytes> <what for>: refuses work that would leave less than a tenth of the folder's disk free.
instance_room() {
  local size free; read -r size free < <(df -B1 --output=size,avail "$1" | tail -1)
  [ $((free - $2)) -ge $((size / 10)) ] && return 0
  echo "$3 needs about $(($2 / 1048576)) MB on the disk of $1, which has $((free / 1048576)) MB free; a tenth of it must stay free" >&2; return 1
}

# Work inside a database is done with the rights of the database's owner, never with those of the server's administrator (R-3771). For the scripts that read or restore whole databases:
#   instance_guest_begin          makes a login for this run; the caller's pg() and PG* variables say where. Put instance_guest_end into the caller's trap.
#   instance_guest_for <database> lets it work with the rights of that database's owner, and of nobody else
#   as_guest <program> ...        runs a PostgreSQL program as that login
instance_guest_begin() {
  GUEST="erp_guest_$(openssl rand -hex 6)" GUEST_PASSWORD="$(openssl rand -hex 32)" GUEST_OWNER=""
  GUEST_PASSWORD="$GUEST_PASSWORD" pg psql -d postgres -qAtX -v ON_ERROR_STOP=1 > /dev/null <<SQL
\\getenv password GUEST_PASSWORD
create role "$GUEST" login noinherit password :'password' valid until 'tomorrow';
SQL
}
instance_guest_for() {
  local owner
  owner="$(pg psql -d postgres -qAtX -v ON_ERROR_STOP=1 -c "select r.rolname from pg_database d join pg_roles r on r.oid = d.datdba where d.datname = '$1' and not r.rolsuper")"
  [[ "$owner" =~ ^[a-z_][a-z0-9_]*$ ]] || { echo "$1 has no owner of its own" >&2; return 1; }
  [ "$owner" != "$GUEST_OWNER" ] || return 0
  [ -z "$GUEST_OWNER" ] || pg psql -d postgres -qX -v ON_ERROR_STOP=1 -c "revoke \"$GUEST_OWNER\" from \"$GUEST\"" || return 1
  GUEST_OWNER=""
  pg psql -d postgres -qX -v ON_ERROR_STOP=1 -c "grant \"$owner\" to \"$GUEST\" with inherit true, set true, admin false" || return 1
  GUEST_OWNER="$owner"
}
as_guest() { PGUSER="$GUEST" PGPASSWORD="$GUEST_PASSWORD" PGOPTIONS="-c role=$GUEST_OWNER" pg "$@"; }
instance_guest_end() { [ -z "${GUEST:-}" ] || pg psql -d postgres -qX -v ON_ERROR_STOP=1 -c "drop role if exists \"$GUEST\"" > /dev/null || echo "the login $GUEST of this run could not be removed: drop role \"$GUEST\"" >&2; GUEST=""; }

# instances_firewall: between the installations of this machine (R-3210, R-3321). Written again at every install, loaded at every start of the machine.
#  1. No system user of one installation opens the database or the API port of another one. (At the database the passwords stop it already; the API believes callers from this machine about the
#     address of the caller, which only the proxy may tell it.)
#  2. An answer from one of these ports, or from the virus scanner's, leaves only when it comes from the program that belongs there: nobody can take a port's place while its owner restarts.
#     (The other half, that nobody can occupy the port, is in the units: deploy/server/only-ports.)
#  3. No system service opens the pages of the proxy from this machine itself: the console lets this machine in, for the tunnel of a person.
instances_firewall() {
  local a b users db api file=/etc/erp/instances.nft unit="$INSTANCE_UNITS/erp-instances-firewall.service"
  { echo "# Written by install.sh (CR-229, R-3210, R-3321). Between the installations of this machine; the firewall to the outside is another one (ufw)."
    echo "table inet erp_instances"; echo "delete table inet erp_instances"
    echo "table inet erp_instances {"; echo "  chain out {"; echo "    type filter hook output priority 0; policy accept;"
    for a in $(instance_list); do
      users="\"$(instance_unit_value "$a" User)\""; ! id "erp-$a-db" > /dev/null 2>&1 || users="$users, \"erp-$a-db\""
      for api in $(instance_ports "$(instance_value "$a" ASPNETCORE_URLS)"); do echo "    oifname \"lo\" tcp sport $api meta skuid != \"$(instance_unit_value "$a" User)\" drop"; done
      db="$(instance_cp_field "$a" Port)"
      ! id "erp-$a-db" > /dev/null 2>&1 || echo "    oifname \"lo\" tcp sport $db meta skuid != \"erp-$a-db\" drop"
      for b in $(instance_list); do
        [ "$a" != "$b" ] || continue
        for api in $(instance_ports "$(instance_value "$b" ASPNETCORE_URLS)"); do echo "    oifname \"lo\" meta skuid { $users } tcp dport $api reject with tcp reset"; done
        [ "$(instance_host "$(instance_cp_field "$b" Host)")" != 127.0.0.1 ] || echo "    oifname \"lo\" meta skuid { $users } tcp dport $(instance_cp_field "$b" Port) reject with tcp reset"
      done
    done
    ! id clamav > /dev/null 2>&1 || echo "    oifname \"lo\" tcp sport 3310 meta skuid != { root, clamav } drop"
    echo "    meta skuid 1-999 ip saddr 127.0.0.0/8 tcp dport { 80, 443 } reject with tcp reset"
    echo "    meta skuid 1-999 ip6 saddr ::1 tcp dport { 80, 443 } reject with tcp reset"
    echo "  }"; echo "}"; } > "$file.new"
  nft -c -f "$file.new" || { echo "the rules between the installations are not accepted: $file.new" >&2; return 1; }
  mv "$file.new" "$file"
  printf '%s\n' "[Unit]" "Description=ERP: no way between the installations of this machine" "Before=network-pre.target" "Wants=network-pre.target" "DefaultDependencies=no" "After=local-fs.target" \
    "[Service]" "Type=oneshot" "RemainAfterExit=yes" "ExecStart=/usr/sbin/nft -f $file" "ExecReload=/usr/sbin/nft -f $file" "[Install]" "WantedBy=multi-user.target" > "$unit"
  systemctl daemon-reload; systemctl enable -q erp-instances-firewall; systemctl restart erp-instances-firewall
}
