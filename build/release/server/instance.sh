#!/usr/bin/env bash
# Prepares the place of ONE installation with a name on a machine that carries several (CR-229, R-3208 to R-3212; docs/runbooks/single-server-ubuntu.md, step 4). Run as root, before install.sh.
#
#   deploy/server/instance.sh --instance prod --size production --pg-port 5432 --api-port 5080
#   deploy/server/instance.sh --instance test --size test       --pg-port 5433 --api-port 5180 --volume-gb 40
#
# Makes: a PostgreSQL 16 server (cluster) of its own under a system user of its own (erp-<name>-db), reachable on this machine only; its share of the machine (erp_<name>.slice); with
# --volume-gb a disk of its own of exactly that size, so that it can never fill the machine's disk; the settings file /etc/erp/<name>/erp.env with new keys and passwords. Shows none of them.
# Running it again is safe: what exists stays as it is, a limit or a database setting changed by hand too.
#
# Why a system user per server: the administrator of a PostgreSQL server can read and write every file of the system user it runs as and start programs as that user. Two servers under Ubuntu's one
# user "postgres" would therefore not be separate: whoever takes over the test installation could read the production database's files (R-3209).
set -euo pipefail; umask 022
HERE="$(cd "$(dirname "$0")/.." && pwd)"
. "$HERE/instances.sh"
I="" SIZE="" PGP="" API="" VOLUME=0 PROFILE=saas
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || { echo "$1 needs a value" >&2; exit 1; }
  case "$1" in --instance) I="$2" ;; --size) SIZE="$2" ;; --pg-port) PGP="$2" ;; --api-port) API="$2" ;; --volume-gb) VOLUME="$2" ;; --profile) PROFILE="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac
  shift 2
done
fail() { echo "stopped: $*" >&2; exit 2; }
step() { echo "== $*"; }
[ "$(id -u)" = 0 ] || fail "run it as root"
instance_name_ok "$I" || fail "--instance is a short name: lower-case letters and digits, at most 12, a letter first"
case "$SIZE" in production|test) ;; *) fail "--size is production or test" ;; esac
case "$PROFILE" in onprem|saas) ;; *) fail "--profile is onprem or saas" ;; esac
[[ "$PGP" =~ ^[0-9]{4,5}$ && "$API" =~ ^[0-9]{4,5}$ && "$VOLUME" =~ ^[0-9]+$ ]] || fail "--pg-port, --api-port and --volume-gb are numbers"
[ "$PGP" -ge 1024 ] && [ "$PGP" -lt 32768 ] && [ "$API" -ge 1024 ] && [ "$API" -lt 32768 ] && [ "$PGP" != "$API" ] || fail "the two ports are different ones between 1024 and 32767"
command -v pg_createcluster > /dev/null || fail "PostgreSQL 16 is not installed: run machine.sh first"
instance_only_ports "$HERE" || fail "without that, one installation could take the place of another one's server (R-3321)"
HOME_DIR="/srv/erp-$I" DBUSER="erp-$I-db" HOSTS="erp-$I" CONF="/etc/erp/$I" UNIT="postgresql@16-$I.service" SOCKET="/run/erp-$I-db"

# The ports of the other installations: said here, not after the database server was made.
cluster() { [ -e "/etc/postgresql/16/$I/postgresql.conf" ]; }
if ! cluster; then
  [ -z "$(pg_lsclusters -h | awk -v p="$PGP" '$3 == p')" ] || fail "port $PGP is the port of another PostgreSQL server on this machine"
fi

step "folders and system users"
cd /
id "$DBUSER" > /dev/null 2>&1 || useradd --system --user-group --no-create-home --home-dir "$HOME_DIR/db" --shell /usr/sbin/nologin "$DBUSER"
id "$HOSTS" > /dev/null 2>&1 || useradd --system --user-group --no-create-home --home-dir "$HOME_DIR/state" --shell /usr/sbin/nologin "$HOSTS"
install -d -m 755 /etc/erp; install -d -m 700 "$CONF"; install -d -m 755 "$HOME_DIR"
if [ "$VOLUME" != 0 ] && ! mountpoint -q "$HOME_DIR"; then
  image="/var/lib/erp-volumes/$I.img"
  if [ ! -e "$image" ]; then
    [ -z "$(ls -A "$HOME_DIR")" ] || fail "$HOME_DIR is not empty; a disk of its own is made before anything else"
    install -d -m 700 /var/lib/erp-volumes
    [ "$(( $(df --output=avail -B1G /var/lib | tail -1) - VOLUME ))" -ge 20 ] || fail "$VOLUME GB would leave less than 20 GB free on the machine's disk"
    # Written out at once (fallocate): the machine's disk is asked for the space now, not on the day it is needed.
    fallocate -l "${VOLUME}G" "$image" && chmod 600 "$image" && mkfs.ext4 -q -m 1 -L "erp-$I" "$image"
  fi
  # nofail: without this disk the machine still starts; only this installation does not (R-3323).
  grep -q " $HOME_DIR ext4 " /etc/fstab || echo "$image $HOME_DIR ext4 loop,nodev,nosuid,noexec,nofail 0 2" >> /etc/fstab
  mount "$HOME_DIR"
fi
chmod 755 "$HOME_DIR"
echo "$SIZE" > "$CONF/size"
# Temporary files and the database's log count to the installation's own disk (R-3322); what lies there for ten days goes.
{ echo "d $SOCKET 0750 $DBUSER $DBUSER -"; echo "d $HOME_DIR/tmp 0711 root root -"
  echo "d $HOME_DIR/tmp/api 0700 $HOSTS $HOSTS 10d"; echo "d $HOME_DIR/tmp/worker 0700 $HOSTS $HOSTS 10d"; echo "d $HOME_DIR/tmp/db 0700 $DBUSER $DBUSER 10d"; echo "d $HOME_DIR/log 0700 $DBUSER $DBUSER -"
  echo "d $HOME_DIR/log-out 0700 $DBUSER $DBUSER -"; } > "/etc/tmpfiles.d/erp-$I.conf"
systemd-tmpfiles --create "/etc/tmpfiles.d/erp-$I.conf"
printf '%s\n' "$HOME_DIR/log/*.log {" "  su $DBUSER $DBUSER" "  weekly" "  maxsize 50M" "  rotate 8" "  compress" "  copytruncate" "  missingok" "  notifempty" "}" > "/etc/logrotate.d/erp-$I"

step "share of the machine: erp_$I.slice"
# The figures are for 12 GB and 6 processors (R-3211; measured and estimated: the runbook, section "Sizes"). To change one: edit the file, systemctl daemon-reload.
slice="/etc/systemd/system/erp_$I.slice"
if [ ! -e "$slice" ]; then
  { echo "# Everything of the installation $I runs in here: its database server, API and worker (CR-229, R-3211). Made by instance.sh, never overwritten."
    echo "[Unit]"; echo "Description=ERP installation $I"
    echo "[Slice]"
    if [ "$SIZE" = production ]; then
      printf 'MemoryLow=5G\nMemoryMax=8G\nCPUWeight=500\nIOWeight=500\nTasksMax=2000\n'
    else
      # No MemoryHigh: it slows a greedy program down without end instead of stopping it, and the rest of test with it (seen on Ubuntu 24.04).
      printf 'MemoryMax=2500M\nMemorySwapMax=1G\nCPUWeight=20\nCPUQuota=200%%\nIOWeight=20\nTasksMax=1000\n'
      if [ "$VOLUME" != 0 ]; then printf 'IOReadBandwidthMax=%s 100M\nIOWriteBandwidthMax=%s 50M\n' "$HOME_DIR" "$HOME_DIR"; fi
    fi; } > "$slice"
fi

step "PostgreSQL server 16/$I on 127.0.0.1:$PGP as $DBUSER"
mkdir -p "/etc/systemd/system/$UNIT.d"
{ echo "[Unit]"; echo "RequiresMountsFor=$HOME_DIR"; echo "After=erp-instances-firewall.service"; echo "[Service]"; echo "Slice=erp_$I.slice"; echo "PIDFile=$SOCKET/server.pid"
  # The database server's administrator can start programs: they stay inside, too, and listen nowhere but on this server's own port.
  echo "ExecStart="; echo "ExecStart=-$INSTANCE_ONLY_PORTS $PGP -- /usr/bin/pg_ctlcluster --skip-systemctl-redirect %i start"
  printf '%s\n' "NoNewPrivileges=true" "ProtectSystem=strict" "ReadWritePaths=$HOME_DIR/db $HOME_DIR/log $HOME_DIR/tmp/db $SOCKET $HOME_DIR/log-out" "BindPaths=$HOME_DIR/tmp/db:/tmp $HOME_DIR/tmp/db:/var/tmp" \
    "ProtectHome=true" "PrivateDevices=true" "ProtectControlGroups=true" "ProtectKernelModules=true" "ProtectKernelTunables=true" "RestrictSUIDSGID=true" "LimitCORE=0"; } > "/etc/systemd/system/$UNIT.d/erp.conf"
systemctl daemon-reload
if ! cluster; then
  pg_createcluster 16 "$I" -u "$DBUSER" -g "$DBUSER" -d "$HOME_DIR/db" -p "$PGP" --socketdir "$SOCKET" -l "$HOME_DIR/log/postgresql.log" --locale C.UTF-8 --start-conf manual -- \
    --username postgres --auth-local peer --auth-host scram-sha-256 --data-checksums > /dev/null
fi
conf="/etc/postgresql/16/$I"
instance_pg_conf "$I" || fail "the settings of the database server"
if [ ! -e "$conf/conf.d/erp.conf" ]; then
  mkdir -p "$conf/conf.d"
  grep -q "^include_dir" "$conf/postgresql.conf" || echo "include_dir = 'conf.d'" >> "$conf/postgresql.conf"
  # On this machine only; the administrator without a password only as root or as the server's own system user, through the socket; everybody else with a password.
  printf '%s\n' "local all postgres peer map=erp" "local replication postgres peer map=erp" "local all \"$DBUSER\" peer" "local all all scram-sha-256" "host all all 127.0.0.1/32 scram-sha-256" > "$conf/pg_hba.conf"
  printf '%s\n' "erp $DBUSER postgres" "erp root postgres" > "$conf/pg_ident.conf"
  { echo "# Made by instance.sh for $SIZE on 12 GB (CR-229, R-3211), never overwritten."
    echo "listen_addresses = '127.0.0.1'"; echo "external_pid_file = '$SOCKET/server.pid'"; echo "password_encryption = 'scram-sha-256'"
    echo "log_parameter_max_length = 0"; echo "log_parameter_max_length_on_error = 0" # values of statements are people's data
    echo "random_page_cost = 1.1"; echo "effective_io_concurrency = 200"; echo "wal_compression = on"; echo "checkpoint_timeout = '15min'"
    echo "archive_mode = on"; echo "archive_command = '/bin/true'" # nothing is kept until continuous.sh says so; that then needs no restart
    if [ "$SIZE" = production ]; then
      printf "%s\n" "max_connections = 200" "shared_buffers = '2GB'" "effective_cache_size = '4GB'" "work_mem = '16MB'" "maintenance_work_mem = '256MB'" "max_wal_size = '4GB'"
    else
      printf "%s\n" "max_connections = 100" "shared_buffers = '384MB'" "effective_cache_size = '1GB'" "work_mem = '8MB'" "maintenance_work_mem = '64MB'" "max_wal_size = '1GB'" "max_parallel_workers_per_gather = 0"
    fi; } > "$conf/conf.d/erp.conf"
fi
instance_pg_conf "$I"
chmod 700 "$HOME_DIR/db"
systemctl enable -q "$UNIT"; systemctl start "$UNIT" # by its unit alone (start-conf manual), so that "systemctl disable" really switches it off
admin() { runuser -u "$DBUSER" -- psql -h "$SOCKET" -p "$PGP" -U postgres -d postgres -v ON_ERROR_STOP=1 -qAt "$@"; }
for _ in $(seq 1 30); do admin -c "select 1" > /dev/null 2>&1 && break; sleep 1; done
admin -c "select 1" > /dev/null || fail "the database server did not start: journalctl -u $UNIT and $HOME_DIR/log/postgresql.log"
# Ubuntu's start program asks the server whether it is up under the name of the system user; the role can sign in and nothing else.
admin -c "do \$\$ begin if not exists (select 1 from pg_roles where rolname = '$DBUSER') then create role \"$DBUSER\" login; end if; end \$\$"

step "settings file $CONF/erp.env"
if [ ! -e "$CONF/erp.env" ]; then
  umask 077
  pw="$(openssl rand -hex 24)"
  sed -e "s|^ERP_PG_HOST=.*|ERP_PG_HOST=127.0.0.1|" -e "s|^ERP_PG_PORT=.*|ERP_PG_PORT=$PGP|" -e "s|^ERP_PG_ADMIN_PASSWORD=.*|ERP_PG_ADMIN_PASSWORD=$pw|" -e "s|^ERP_CLUSTER_NAME=.*|ERP_CLUSTER_NAME=$I|" \
      -e "s|^ERP_STATE=.*|ERP_STATE=$HOME_DIR/state|" -e "s|^ERP_SECRETS_FILE=.*|ERP_SECRETS_FILE=$HOME_DIR/state/secrets/secret-store.json|" -e "s|^ERP_FILES_ROOT=.*|ERP_FILES_ROOT=$HOME_DIR/state/files|" \
      -e "s|^ERP_API_URLS=.*|ERP_API_URLS=http://127.0.0.1:$API|" -e "s|^ERP_ENTITLEMENT_KEY_ID=.*|ERP_ENTITLEMENT_KEY_ID=ent-$I-1|" -e "s|^ERP_ENTITLEMENT_PUBLIC_KEY=.*|ERP_ENTITLEMENT_PUBLIC_KEY=$CONF/ent-public.pem|" \
      "$HERE/profiles/$PROFILE.env.example" > "$CONF/erp.env.new"
  { echo; echo "# One of several installations on this machine (docs/runbooks/single-server-ubuntu.md)."; echo "ERP_INSTANCE=$I"
    echo "# The mail relay's login, when it needs one; the installer puts the password into the secret store, where the hosts read it."; echo "ERP_SMTP_USERNAME="; echo "ERP_SMTP_PASSWORD="; } >> "$CONF/erp.env.new"
  mv "$CONF/erp.env.new" "$CONF/erp.env"
  { echo "# Where the encrypted backups of $I go (deploy/server/backup.sh). The password is the only way to open them: copy it to the vault."
    echo "RESTIC_REPOSITORY="; echo "# A second place there for the continuous copy (deploy/server/continuous.sh), opened with the same password."; echo "RESTIC_REPOSITORY_CONTINUOUS="; echo "RESTIC_PASSWORD=$(openssl rand -hex 24)"; echo "AWS_ACCESS_KEY_ID="; echo "AWS_SECRET_ACCESS_KEY="; } > "$CONF/backup.env"
  echo "   written with new passwords. Still to fill in by hand: region, console address, issuer, the two administrators, mail, entitlement key (the runbook, step 5)"
else echo "   kept"; fi
# The server's administrator has the password of the settings file, also when that file came back from the vault after the machine was lost.
[ "$(. "$CONF/erp.env"; echo "$ERP_PG_PORT")" = "$PGP" ] || fail "$CONF/erp.env names another database port than --pg-port $PGP"
ERP_PW="$(. "$CONF/erp.env"; printf '%s' "$ERP_PG_ADMIN_PASSWORD")" admin <<'SQL'
\getenv pw ERP_PW
alter role postgres password :'pw';
SQL
echo "place for $I ready"
