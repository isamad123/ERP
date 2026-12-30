#!/usr/bin/env bash
# Two installations on one Ubuntu 24.04 machine (CR-229, R-3217; docs/runbooks/single-server-ubuntu.md). Run as root on a machine that may be thrown away, by the release workflow or by hand:
#
#   sudo build/release/test/two-instances-test.sh --archive erp-<version>-onprem.tar.gz [--machine-ready yes] [--volume-gb 12]
#
# Follows the runbook with the scripts of the package: the machine, a place for "prod" and one for "test", both installations, a customer with the SAME code in each. Then it checks that they
# share nothing and cannot reach each other, that "test" can use up neither the memory nor the disk of "prod", the proxy, backup, trial restore, an upgrade of "test" while "prod" is asked twice a
# second, and that "test" can be lost and built again from its backup, and from the continuous copy, and that one customer can go back to a minute. "test" starts with a release that lacks the newest database script, so its upgrade really changes its databases.
set -euo pipefail; umask 022
HERE="$(cd "$(dirname "$0")" && pwd)"
ARCHIVE="" READY=no VOLUME=12
while [ $# -gt 0 ]; do case "$1" in --archive) ARCHIVE="$(realpath "$2")" ;; --machine-ready) READY="$2" ;; --volume-gb) VOLUME="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2; done
[ "$(id -u)" = 0 ] && [ -f "$ARCHIVE" ] || { echo "see the usage in $0" >&2; exit 1; }
[ ! -e /etc/erp ] || { echo "/etc/erp exists: this test wants a machine without an installation" >&2; exit 1; }
WORK="$(mktemp -d /root/two-instances.XXXX)"; started=$(date +%s); passed=0
log() { echo "[$(( $(date +%s) - started ))s] $*"; }
ok() { echo "  ok    $*"; passed=$((passed + 1)); }
die() { echo "  FAIL  $*" >&2; exit 3; }
is() { [ "$2" = "$3" ] && ok "$1" || die "$1 (expected '$2', got '$3')"; }
refused() { local what="$1" word="$2"; shift 2; if "$@" > "$WORK/refused" 2>&1; then die "$what: it was not refused"; fi; grep -q -- "$word" "$WORK/refused" || { cat "$WORK/refused" >&2; die "$what: refused for another reason"; }; ok "$what"; }
SINK="" PROBE="" ACME=""
trap '[ -z "$SINK" ] || kill "$SINK" 2>/dev/null; [ -z "$PROBE" ] || kill "$PROBE" 2>/dev/null; [ -z "$ACME" ] || kill "$ACME" 2>/dev/null; true' EXIT
declare -A PG=([prod]=5432 [test]=5433) API=([prod]=5080 [test]=5180) REL
port_of() { echo "${API[$1]}"; }
env_of() { (. "/etc/erp/$1/erp.env"; printf '%s' "${!2:-}"); }

log "1. the release, unpacked once for each installation"
unpack() { # archive, installation: prints the folder
  mkdir -p "/opt/erp/$2"; tar -xzf "$1" -C "/opt/erp/$2"; ls -dt "/opt/erp/$2"/erp-*/ | head -1 | sed 's|/$||'
}
NEW="$(unpack "$ARCHIVE" prod)"; REL[prod]="$NEW"
other() { # version: the same release under another version number, for test
  local to="/opt/erp/test/erp-$1"; mkdir -p /opt/erp/test; cp -r "$NEW" "$to"; rm "$to/release-manifest.json"; echo "$1" > "$to/VERSION"
  [ "$1" != 0.9.0 ] || rm "$(find "$to/migrator/migrations" -path '*Hrm*' -name '*__functions_*.sql' | sort | tail -1)" # what the upgrade will bring
  dotnet "$NEW/migrator/Erp.Host.Migrator.dll" release manifest --folder "$to" --version "$1" --commit 0000000000000000000000000000000000000000 --built-at 2026-01-01T00:00:00Z > /dev/null
  REL[test]="$to"
}

log "2. the machine"
if [ "$READY" = no ]; then "$NEW/deploy/server/machine.sh" --swap-gb 1; fi
other 0.9.0

log "3. a place for each"
"$NEW/deploy/server/instance.sh" --instance prod --size production --pg-port 5432 --api-port 5080
refused "a second database server on the same port" "port of another PostgreSQL server" "$NEW/deploy/server/instance.sh" --instance test --size test --pg-port 5432 --api-port 5180
"$NEW/deploy/server/instance.sh" --instance test --size test --pg-port 5433 --api-port 5180 --volume-gb "$VOLUME"
systemctl show -p Slice --value postgresql@16-test | grep -qx erp_test.slice && ok "the database server of test runs in its own share of the machine" || die "slice of the test database"

is "a database server's log and temporary files stand on its own disk" "/srv/erp-test/log/postgresql.log" "$(psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qAtXc "select pg_current_logfile()" | sed 's|^$|/srv/erp-test/log/postgresql.log|')"
[ -s /srv/erp-test/log/postgresql.log ] || die "the database server of test does not write its log on its own disk"
refused "a port nobody may be kept from is not taken" "between 1024 and 32767" "$NEW/deploy/server/instance.sh" --instance third --size test --pg-port 40000 --api-port 5280
grep -q ' /srv/erp-test ext4 .*nofail' /etc/fstab && ok "the machine starts also without the disk of test" || die "fstab"

log "4. the settings a person fills in"
SMTP=2525; mkdir -p "$WORK/mails"; python3 "$HERE/smtp_sink.py" --port $SMTP --out "$WORK/mails" & SINK=$!
for i in prod test; do
  openssl ecparam -name prime256v1 -genkey -noout 2>/dev/null | openssl pkcs8 -topk8 -nocrypt -out "$WORK/ent-$i.pem"
  openssl ec -in "$WORK/ent-$i.pem" -pubout -out "/etc/erp/$i/ent-public.pem" 2>/dev/null
  sed -i -e "s|^ERP_REGION=.*|ERP_REGION=pk-1|" -e "s|^ERP_CONSOLE_HOST=.*|ERP_CONSOLE_HOST=console-$i.two.test|" -e "s|^ERP_AUTH_ISSUER=.*|ERP_AUTH_ISSUER=https://$i.two.test|" \
    -e "s|^ERP_PLATFORM_ADMIN_EMAIL=.*|ERP_PLATFORM_ADMIN_EMAIL=admin@$i.two.test|" -e "s|^ERP_PLATFORM_ADMIN2_EMAIL=.*|ERP_PLATFORM_ADMIN2_EMAIL=admin2@$i.two.test|" -e "s|^ERP_PLATFORM_ADMIN2_NAME=.*|ERP_PLATFORM_ADMIN2_NAME=\"Second Admin\"|" \
    -e "s|^ERP_SMTP_HOST=.*|ERP_SMTP_HOST=127.0.0.1|" -e "s|^ERP_SMTP_PORT=.*|ERP_SMTP_PORT=$SMTP|" \
    -e "s|^ERP_SMTP_SECURITY=.*|ERP_SMTP_SECURITY=none|" -e "s|^ERP_MAIL_FROM=.*|ERP_MAIL_FROM=no-reply@$i.two.test|" -e "s|^ERP_OPERATOR_EMAIL=.*|ERP_OPERATOR_EMAIL=operator@$i.two.test|" "/etc/erp/$i/erp.env"
done

customer() { # installation: admin, provisioning person, customer "acme"
  local i="$1" m url token; url="http://127.0.0.1:$(port_of "$i")"; m="${REL[$i]}/deploy/server/migrator.sh"
  link="$("$m" "$i" platform admin-link --email "admin@$i.two.test" --host "console-$i.two.test" | grep -o 'token=[^ ]*' | cut -d= -f2)"
  token="$(python3 -c 'import sys, urllib.parse; print(urllib.parse.unquote(sys.argv[1]))' "$link")"
  python3 "$HERE/platform_admin.py" activate --url "$url" --host "console-$i.two.test" --token="$token" --password "Two-Test-2026!" --state "$WORK/admin-$i.json" > /dev/null
  python3 "$HERE/platform_admin.py" invite --url "$url" --host "console-$i.two.test" --state "$WORK/admin-$i.json" --email "prov@$i.two.test" --role provisioning > /dev/null
  token="$(python3 "$HERE/platform_admin.py" link --mails "$WORK/mails" --to "prov@$i.two.test")"
  python3 "$HERE/platform_admin.py" activate --url "$url" --host "console-$i.two.test" --token="$token" --password "Two-Prov-2026!" --state "$WORK/prov-$i.json" > /dev/null
  "$m" "$i" entitlement draft --edition business --tenant acme --out "$WORK/payload-$i.json" > /dev/null
  "$m" "$i" entitlement sign --payload "$WORK/payload-$i.json" --key-id "ent-$i-1" --private-key "$WORK/ent-$i.pem" --out "$WORK/ent-$i.json" > /dev/null
  "$m" "$i" tenant provision --code acme --name "Acme $i" --host "$i.two.test" --region pk-1 --country PK --currency PKR --size-profile sme --cluster "$i" --legal-name "Acme $i (Private) Limited" \
    --admin-email "hr@$i.two.test" --admin-name "HR $i" --entitlement "$WORK/ent-$i.json" --as "prov@$i.two.test" --otp "$(python3 "$HERE/platform_admin.py" code --state "$WORK/prov-$i.json")" > "$WORK/provision-$i.log" 2>&1 \
    || { grep -v token= "$WORK/provision-$i.log" >&2; die "customer of $i"; }
}
healthy() { curl -fs -m 5 -o /dev/null "http://127.0.0.1:${API[prod]}/health"; }
smoke() { # the API learns a new host name within 30 s
  for _ in $(seq 1 45); do [ "$(curl -s -o /dev/null -w '%{http_code}' -H "Host: $1.two.test" "http://127.0.0.1:$(port_of "$1")/api/kernel/branding")" = 200 ] && break; sleep 1; done
  "$NEW/deploy/smoke.sh" --url "http://127.0.0.1:$(port_of "$1")" --console "console-$1.two.test" --customer "$1.two.test" > "$WORK/smoke" || { cat "$WORK/smoke" >&2; die "smoke test of $1"; }
  ok "smoke test of $1: $(grep -c '^  ok' "$WORK/smoke") checks"
}
install() { "${REL[$1]}/deploy/install.sh" --profile saas --env "/etc/erp/$1/erp.env" --generate-keys yes --start yes > "$WORK/install-$1.log" 2>&1 || { tail -20 "$WORK/install-$1.log" >&2; journalctl -n 20 --no-pager -u "erp-api-$1" >&2; die "install of $1"; }; }
wrong() { # what, the word of the refusal, sed expression on the settings file of test
  sed "$3" /etc/erp/test/erp.env > /etc/erp/test/wrong.env; chmod 600 /etc/erp/test/wrong.env
  refused "test is not installed with $1" "$2" "${REL[test]}/deploy/install.sh" --profile saas --env /etc/erp/test/wrong.env --generate-keys yes --start no
}

log "5. prod, then test"
install prod; customer prod; smoke prod
wrong "the database server of prod" "the PostgreSQL server" "s|^ERP_PG_PORT=.*|ERP_PG_PORT=5432|"
wrong "a folder inside the state folder of prod" "the folder" "s|^ERP_FILES_ROOT=.*|ERP_FILES_ROOT=/srv/erp-prod/state/files/test|"
wrong "the port of prod" "the port 5080" "s|^ERP_API_URLS=.*|ERP_API_URLS=http://127.0.0.1:5080|"
wrong "the console address of prod" "the console address" "s|^ERP_CONSOLE_HOST=.*|ERP_CONSOLE_HOST=console-prod.two.test|"
wrong "the entitlement key of prod" "the entitlement key" "s|^ERP_ENTITLEMENT_PUBLIC_KEY=.*|ERP_ENTITLEMENT_PUBLIC_KEY=/etc/erp/prod/ent-public.pem|"
wrong "a file store outside its own folder" "is not below /srv/erp-test" "s|^ERP_FILES_ROOT=.*|ERP_FILES_ROOT=/srv/elsewhere|"
sed -i.bak -e '$a ERP_FILES_S3_BUCKET=erp-files' -e '$a ERP_FILES_S3_SERVICE_URL=https://s3.two.test' /etc/erp/prod/erp.env; install prod; mv /etc/erp/prod/erp.env.bak /etc/erp/prod/erp.env
wrong "the S3 bucket of prod" "the S3 bucket erp-files" "/^ERP_FILES_S3_/d; \$a ERP_FILES_S3_BUCKET=erp-files\nERP_FILES_S3_SERVICE_URL=https://s3.two.test/"
install prod
wrong "no name at all" "names none: ERP_INSTANCE is missing" "/^ERP_INSTANCE=/d"
wrong "the name of prod" "the service user is erp-prod" "s|^ERP_INSTANCE=.*|ERP_INSTANCE=prod\nERP_SERVICE_USER=erp-test|"
for key in ERP_SECRETS_KEY ERP_OPERATOR_SECRETS_KEY ERP_BACKUP_KEY; do wrong "the key $key of prod" "the key $key" "/^$key=/d; \$a $key=$(env_of prod $key)"; done
chmod o+w /opt/erp/test; wrong "programs that others can change" "can be changed by somebody else" ""; chmod o-w /opt/erp/test
[ ! -e /srv/erp-test/state ] && ok "a refused install leaves nothing behind" || die "a refused install made a folder"
install test; customer test; smoke test; smoke prod
wrong "another name on the folders of test" "the folder" "s|^ERP_INSTANCE=.*|ERP_INSTANCE=third|"

log "6. nothing is shared"
sort -u > "$WORK/all" < <(for i in prod test; do for v in ERP_PG_ADMIN_PASSWORD ERP_SECRETS_KEY ERP_OPERATOR_SECRETS_KEY ERP_BACKUP_KEY ERP_CP_OWNER_PASSWORD ERP_CP_API_PASSWORD ERP_CP_WORKER_PASSWORD ERP_CP_CONSOLE_PASSWORD; do env_of $i $v; echo; done; done)
is "sixteen keys and passwords, all different" 16 "$(grep -c . "$WORK/all")"
sys() { psql -h "/run/erp-$1-db" -p "${PG[$1]}" -U postgres -d postgres -qAtXc "select system_identifier from pg_control_system()"; }
[ "$(sys prod)" != "$(sys test)" ] && ok "two database servers with identities of their own" || die "one database server"
for pair in prod:test test:prod; do
  mine="${pair%:*}" theirs="${pair#*:}"
  for user in "erp-$mine" "erp-$mine-db"; do
    found="$(runuser -u "$user" -- find "/srv/erp-$theirs" "/etc/erp/$theirs" /var/lib/erp-volumes "/run/erp-$theirs-db" "/etc/postgresql/16/$theirs/pg_hba.conf" -type f -readable 2>/dev/null | head -3 || true)"
    is "$user can read no file of $theirs" "" "$found"
    is "$user can write into no folder of $theirs" "" "$(runuser -u "$user" -- find "/srv/erp-$theirs" /etc/erp /opt/erp "/run/erp-$theirs-db" -writable ! -type l 2>/dev/null | head -3 || true)"
    for port in "${PG[$theirs]}" "${API[$theirs]}"; do
      is "$user cannot open port $port of $theirs" closed "$(runuser -u "$user" -- timeout 5 bash -c "exec 3<> /dev/tcp/127.0.0.1/$port" 2>/dev/null && echo open || echo closed)"
    done
    is "$user reaches its own database port" open "$(runuser -u "$user" -- timeout 5 bash -c "exec 3<> /dev/tcp/127.0.0.1/${PG[$mine]}" 2>/dev/null && echo open || echo closed)"
  done
  for login in postgres:ERP_PG_ADMIN_PASSWORD erp_cp_owner:ERP_CP_OWNER_PASSWORD erp_cp_api:ERP_CP_API_PASSWORD; do # as root, whom the port rules do not stop: the passwords alone
    ! PGPASSWORD="$(env_of "$mine" "${login#*:}")" psql -h 127.0.0.1 -p "${PG[$theirs]}" -U "${login%:*}" -d postgres -qAtXc "select 1" > /dev/null 2>&1 || die "$login of $mine opens the database server of $theirs"
  done
  ok "no password of $mine opens the database server of $theirs"
  # The strongest login of an installation, the database server's administrator, can start programs as the server's system user: also from there nothing of the other one can be read.
  psql -h "/run/erp-$mine-db" -p "${PG[$mine]}" -U postgres -d postgres -qAtX > "$WORK/program" <<Q
create temp table seen (line text);
copy seen from program 'id -un; cat /srv/erp-$theirs/state/secrets/secret-store.json /srv/erp-$theirs/db/PG_VERSION /etc/erp/$theirs/erp.env 2>/dev/null; true';
select string_agg(line, ',') from seen;
Q
  is "a program started by the database administrator of $mine reads nothing of $theirs" "erp-$mine-db" "$(cat "$WORK/program")"
done
for f in api.env migrator.env; do ! runuser -u erp-test -- cat /etc/erp/test/settings/$f > /dev/null 2>&1 || die "the service user can read $f"; done; ok "the service user cannot read its settings files, the control-plane owner's login least of all"
for i in prod test; do # X2 (R-3340)
  is "the operator's store of $i is root's alone" "root 600" "$(stat -c '%U %a' "/etc/erp/$i/operator.store")"
  is "the administrator's credential of $i stands in the operator's store only" "operator" "$(for s in "operator:/etc/erp/$i/operator.store:ERP_OPERATOR_SECRETS_KEY" "hosts:$(env_of "$i" ERP_SECRETS_FILE):ERP_SECRETS_KEY"; do
    IFS=: read -r who file key <<< "$s"; ! ERP_SECRETS_KEY="$(env_of "$i" "$key")" python3 "$HERE/secret_store.py" names --file "$file" | grep -xF "cluster/$i/admin" > /dev/null || echo "$who"; done | paste -sd' ')"
  is "no operator program of $i left a copy of the store behind" "" "$(find "/etc/erp/$i" -name '.operator.*')"
done
is "the service user can change nothing in /etc or among the programs" "" "$(runuser -u erp-test -- find /etc /opt /usr/lib/systemd -writable ! -type l 2>/dev/null | head -3 || true)"
is "no settings file stands in a folder of the service user" "" "$(find /srv/erp-test/state -name '*.env' | head -3)"
is "the database server's user can change nothing there either, its own settings included" "" "$(runuser -u erp-test-db -- find /etc /opt /usr/lib/systemd -writable ! -type l 2>/dev/null | head -3 || true)"
is "cron takes work from root only" "refused refused" "$(for u in erp-test erp-test-db; do echo '* * * * * true' | runuser -u $u -- crontab - 2>/dev/null && echo taken || echo refused; done | paste -sd' ')"
# While a server of prod restarts, its port is free for a moment. Nobody else can sit down on it (limits of the share), and if somebody could, nobody would hear their answer (rules).
sit='import socket, sys, threading
s = socket.socket(); s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
try: s.bind(("127.0.0.1", int(sys.argv[1])))
except PermissionError: sys.exit("not allowed")
s.listen(); print("sits", flush=True); s.settimeout(int(sys.argv[2]))
try: c = s.accept()[0]; c.sendall(b"false answer"); c.close()
except OSError: pass'
heard() { timeout 4 python3 -c 'import socket, sys
s = socket.create_connection(("127.0.0.1", int(sys.argv[1])), 3); s.settimeout(3); print(s.recv(40).decode())' "$1" 2>/dev/null || true; }
prefix() { systemctl cat "$1" | sed -n 's/^ExecStart=-\?\(.*only-ports .*\)-- .*/\1/p' | tail -1; } # how systemd starts this unit: "only-ports <ports>"
sat() { $(prefix "$1") -- runuser -u "$2" -- python3 -c "$sit" "$3" 1 2>&1 | head -1 || true; } # what a program inside this unit can do
systemctl stop erp-api-prod
for unit in erp-api-test:erp-test erp-worker-test:erp-test postgresql@16-test:erp-test-db; do is "nothing inside ${unit%:*} can sit down on the free API port of prod" "not allowed" "$(sat "${unit%:*}" "${unit#*:}" 5080)"; done
# The same as it really happens: the administrator of the database server of test starts a program.
psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qAtX > "$WORK/program" <<Q
create temp table seen (line text);
copy seen from program 'python3 -c "import socket; socket.socket().bind((str(), 5080))" 2>&1 | tail -1';
select line from seen;
Q
is "a program started by the database administrator of test cannot either" "PermissionError: [Errno 13] Permission denied" "$(cat "$WORK/program")"
systemctl start erp-api-prod
systemctl stop erp-api-test; is "a program in the API's unit of test may use its own port" sits "$(sat erp-api-test erp-test 5180)"; systemctl start erp-api-test
for _ in $(seq 1 60); do healthy && curl -fs -m 5 -o /dev/null http://127.0.0.1:5180/health && break; sleep 1; done
systemctl stop erp-api-prod # started by hand, outside every share, as if the limits did not exist
for user in erp-test nobody root; do
  runuser -u $user -- python3 -c "$sit" 5080 6 > "$WORK/sits" & sleep 1
  is "$user sits on the API port of prod, and nobody hears it" "sits/" "$(cat "$WORK/sits")/$(heard 5080)"; wait $!
done
runuser -u erp-prod -- python3 -c "$sit" 5080 6 > "$WORK/sits" & sleep 1; is "(the same program is heard when it is prod's)" "false answer" "$(heard 5080)"; wait $!
systemctl start erp-api-prod; for _ in $(seq 1 120); do healthy && break; sleep 1; done; healthy || die "prod does not answer again"
systemctl stop postgresql@16-prod; runuser -u erp-test-db -- python3 -c "$sit" 5432 6 > "$WORK/sits" & sleep 2
is "erp-test-db sits on the database port of prod, and nobody hears it" "" "$(heard 5432)"; wait $! || true
systemctl start postgresql@16-prod erp-api-prod erp-worker-prod; for _ in $(seq 1 120); do healthy && break; sleep 1; done; smoke prod
is "a system service cannot open the pages of the proxy from this machine, a person's tunnel can" "closed closed" "$(for u in erp-test clamav; do id $u > /dev/null 2>&1 || { echo closed; continue; }; python3 -c "$sit" 80 4 > /dev/null & sleep 1; runuser -u $u -- timeout 3 bash -c 'exec 3<> /dev/tcp/127.0.0.1/80' 2>/dev/null && echo open || echo closed; wait $! || true; done | paste -sd' ')"
# Links planted by a service user that was taken over: an operator program run by root must not follow them out of the installation. It writes under a name nobody knows, so it does its work.
goal="$(sha256sum < /srv/erp-prod/state/secrets/secret-store.json)"; dir=/srv/erp-test/state/secrets
runuser -u erp-test -- ln -s /srv/erp-prod/state/secrets/secret-store.json $dir/secret-store.json.tmp
ERP_MAIL_PASSWORD=planted "$NEW/deploy/server/migrator.sh" test mail relay-password > "$WORK/planted" 2>&1 || { tail -5 "$WORK/planted" >&2; die "a link beside its store stopped the operator program"; }
is "the link planted there is as it was" "/srv/erp-prod/state/secrets/secret-store.json" "$(readlink $dir/secret-store.json.tmp)"
is "a planted link does not lead root into the secret store of prod" "$goal" "$(sha256sum < /srv/erp-prod/state/secrets/secret-store.json)"
rm $dir/secret-store.json.tmp; ERP_MAIL_PASSWORD=stored "$NEW/deploy/server/migrator.sh" test mail relay-password > /dev/null; is "the operator program works, and the secret store stays the service user's" erp-test "$(stat -c %U $dir/secret-store.json)"
# The same with the whole folder.
runuser -u erp-test -- mv $dir $dir.kept; runuser -u erp-test -- ln -s /srv/erp-prod/state/secrets $dir
refused "an operator program does not start when its folder is a link" "is not an ordinary folder" env ERP_MAIL_PASSWORD=planted "$NEW/deploy/server/migrator.sh" test mail relay-password
is "and the folder it leads to is as it was" "$goal erp-prod" "$(sha256sum < /srv/erp-prod/state/secrets/secret-store.json) $(stat -c %U /srv/erp-prod/state/secrets | uniq)"
rm $dir; mv $dir.kept $dir
programs="$(cd /opt && find . -type f -newer "$WORK/planted" | head -3)"; is "no program file was changed" "" "$programs"
# The file an operator command writes comes to the folder it is called from, and over no other file.
(cd "$WORK"; "$NEW/deploy/server/migrator.sh" test entitlement draft --edition business --tenant acme --out draft.json > /dev/null); [ -s "$WORK/draft.json" ] && ok "a file of an operator command comes where it was asked for" || die "no draft.json"
refused "an operator command writes over no file" "exists already" "$NEW/deploy/server/migrator.sh" test entitlement draft --edition business --tenant acme --out "$WORK/draft.json"
pid="$(systemctl show -p MainPID --value erp-api-test)"
for name in ERP_PG_ADMIN_PASSWORD ERP_CP_OWNER_PASSWORD ERP_SMTP_PASSWORD; do [ "$(tr '\0' '\n' < "/proc/$pid/environ" | grep -c "^$name=")" = 0 ] || die "the running API of test holds $name"; done
ok "the running API holds no password of an administrator"

log "7. the browser prints inside the limits of the service, with its own sandbox"
if command -v google-chrome-stable > /dev/null; then
  echo '<p>print test</p>' > /srv/erp-test/state/print.html; chown erp-test /srv/erp-test/state/print.html
  props=(); while IFS= read -r p; do props+=(-p "$p"); done < <(sed -n '/^\[Service\]/,$p' /etc/systemd/system/erp-api-test.service.d/10-instance.conf | grep -E '^(Protect|Private|Restrict|UMask|Limit|ReadWritePaths|BindPaths)')
  if systemd-run -q --wait --pipe --collect --slice=erp_test.slice -p User=erp-test -p NoNewPrivileges=true "${props[@]}" \
    google-chrome-stable --headless --disable-gpu --disable-dev-shm-usage --user-data-dir=/tmp/print --print-to-pdf=/srv/erp-test/state/print.pdf file:///srv/erp-test/state/print.html > "$WORK/print" 2>&1 \
    && head -c 5 /srv/erp-test/state/print.pdf | grep -q '%PDF-'; then ok "a PDF was printed"; else tail -5 "$WORK/print" >&2; die "no PDF: the browser does not work in the service"; fi
  rm -f /srv/erp-test/state/print.*
else die "Google Chrome is missing"; fi

log "8. test cannot use up the machine"
before="$(systemctl show -p MainPID --value erp-api-prod erp-worker-prod | tr '\n' ' ')"
if timeout 300 systemd-run -q --wait --pipe --collect --slice=erp_test.slice -p User=erp-test -p MemorySwapMax=0 python3 -c 'b = [bytearray(64 * 1024 * 1024) for _ in range(80)]; print("5 GB")' > "$WORK/hog" 2>&1; then die "a program of test got 5 GB"; else [ $? != 124 ] || die "a program of test that wants 5 GB is neither served nor stopped"; ok "a program of test that wants 5 GB is stopped"; fi
healthy && ok "prod answers" || die "prod does not answer"
runuser -u erp-test -- bash -c 'head -c 1000G /dev/zero > /srv/erp-test/state/files/full' 2>/dev/null && die "the disk of test never filled up" || true
free="$(df --output=avail -B1M / | tail -1)"
[ "$free" -gt 500 ] && ok "the disk of test is full ($(df --output=pcent /srv/erp-test | tail -1 | tr -d ' ')), the machine's disk has $free MB left" || die "test filled the machine's disk"
healthy && ok "prod answers" || die "prod does not answer"
rm -f /srv/erp-test/state/files/full
systemctl restart postgresql@16-test erp-api-test erp-worker-test; smoke test
is "prod was never restarted" "$before" "$(systemctl show -p MainPID --value erp-api-prod erp-worker-prod | tr '\n' ' ')"
if [ -f /sys/fs/cgroup/cgroup.controllers ]; then
  is "test may use two processors at most" "200000 100000" "$(cat /sys/fs/cgroup/erp_test.slice/cpu.max)"
  grep -q 'wbps=52428800\|wbps=50000000' /sys/fs/cgroup/erp_test.slice/io.max && ok "the disk speed of test is limited: $(cat /sys/fs/cgroup/erp_test.slice/io.max)" || echo "  note  no limit of the disk speed on this machine"
fi

log "9. the addresses and their certificates"
proxy() { "$NEW/deploy/server/proxy.sh" "$@" > "$WORK/proxy" 2>&1; }
says() { grep -q -- "$2" "$WORK/proxy" && ok "$1" || { cat "$WORK/proxy" >&2; die "$1"; }; }
address="$(ip -4 route get 192.0.2.1 2>/dev/null | grep -o 'src [0-9.]*' | cut -d' ' -f2)"; address="${address:-$(hostname -I | tr ' ' '\n' | grep -m1 '\.')}"
export no_proxy="$address,localhost,127.0.0.1" NO_PROXY="$address,localhost,127.0.0.1"
# The authority that signs certificates: Let's Encrypt's own test server, on this machine. It asks for the proof over port 80 as the real one does; the "DNS" is /etc/hosts.
version=v2.10.3; curl -fsSL -o "$WORK/pebble.tgz" "https://github.com/letsencrypt/pebble/releases/download/$version/pebble-linux-amd64.tar.gz"
echo "7e33cf3e426b67e9e647c44e8cc91683caa8ab331f7a99e5e27fcee291c4c7e2  $WORK/pebble.tgz" | sha256sum -c --quiet; mkdir -p "$WORK/pebble"; tar -xzf "$WORK/pebble.tgz" -C "$WORK/pebble"; ACME_PROGRAM="$(find "$WORK/pebble" -type f -name pebble)"; chmod 755 "$ACME_PROGRAM"
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 30 -subj "/CN=localhost" -addext "subjectAltName=DNS:localhost" -keyout "$WORK/acme.key" -out "$WORK/acme.crt" 2>/dev/null
cp "$WORK/acme.crt" /usr/local/share/ca-certificates/erp-test-acme.crt; update-ca-certificates > /dev/null 2>&1
echo "{\"pebble\": {\"listenAddress\": \"127.0.0.1:14000\", \"managementListenAddress\": \"127.0.0.1:15000\", \"certificate\": \"$WORK/acme.crt\", \"privateKey\": \"$WORK/acme.key\", \"httpPort\": 80, \"tlsPort\": 443, \"ocspResponderURL\": \"\", \"externalAccountBindingRequired\": false}}" > "$WORK/acme.json"
acme() { PEBBLE_VA_NOSLEEP=1 PEBBLE_WFE_NONCEREJECT=0 "$ACME_PROGRAM" -config "$WORK/acme.json" > "$WORK/acme.log" 2>&1 & ACME=$!
  for _ in $(seq 1 30); do curl -fsS -o /dev/null https://localhost:14000/dir 2> /dev/null && break; sleep 1; done
  curl -fsS https://localhost:15000/roots/0 > "$WORK/ca.crt"; }
web() { local host="$1" at="$2" path="$3"; shift 3; curl -s --cacert "$WORK/ca.crt" --resolve "$host:443:$at" "$@" "https://$host$path"; }
status() { web "$@" -o /dev/null -w '%{http_code}' || true; }
named() { for n in "$@"; do echo "$address $n" >> /etc/hosts; done; }
domain() { local what="$1" i="$2"; "$NEW/deploy/server/migrator.sh" "$i" tenant domain "$what" --tenant acme --host "$3" --as "prov@$i.two.test" --otp "$(python3 "$HERE/platform_admin.py" code --state "$WORK/prov-$i.json")"; }

proxy --instance prod --console-allow none; says "the customer's address comes from the control database; without an e-mail address no certificate is asked for" "no https yet for prod.two.test: no certificate; give --email"
is "plain http is sent on to https" 301 "$(curl -s -o /dev/null -w '%{http_code}' -H 'Host: prod.two.test' "http://$address/")"
refused "the console is never open to everybody" "never open to everybody" "$NEW/deploy/server/proxy.sh" --instance prod --console-allow all
acme; for i in prod test; do proxy --instance $i --console-allow none --email owner@two.test --acme-server https://localhost:14000/dir; done
says "a name that does not lead here yet is not asked for" "no https yet for test.two.test: the name does not lead to this machine yet"
named prod.two.test console-prod.two.test test.two.test console-test.two.test nobody.two.test
proxy --auto yes; for h in prod.two.test console-prod.two.test test.two.test console-test.two.test; do grep -q "https is open for $h" "$WORK/proxy" || { cat "$WORK/proxy" "$WORK/acme.log" >&2; die "no certificate for $h"; }; done; ok "four addresses, four certificates, without anybody's doing"
stamp="$(stat -c %Y%i /etc/nginx/sites-available/erp-prod.conf)"; proxy --auto yes; is "a run with nothing new changes nothing" "$stamp" "$(stat -c %Y%i /etc/nginx/sites-available/erp-prod.conf)"
is "a name that only points to this machine gets no answer" "000 000" "$(curl -s -o /dev/null -w '%{http_code}' http://nobody.two.test/ || true) $(curl -sk -o /dev/null -w '%{http_code}' --resolve "nobody.two.test:443:$address" https://nobody.two.test/ || true)"
[ ! -e /etc/letsencrypt/live/erp-prod-nobody.two.test ] && ok "and no certificate" || die "a certificate for a name nobody configured"

log "   a customer's own domain, added later"
domain add prod hr.customer.test | tail -1
named hr.customer.test; proxy --instance prod --acme-server https://localhost:14999/dir; says "the certificate is refused: it waits, and says so" "no https yet for hr.customer.test: Let's Encrypt refused it"
proxy --auto yes; says "and is not asked for again at once" "no https yet for hr.customer.test: Let's Encrypt refused it 1 time(s); next attempt after"
is "before there is a certificate, everything but the proof is sent on to https" 301 "$(curl -s -o /dev/null -w '%{http_code}' http://hr.customer.test/)"
is "before the domain is verified, the product does not serve it" 404 "$(curl -s -o /dev/null -w '%{http_code}' -H 'Host: hr.customer.test' http://127.0.0.1:5080/api/kernel/branding)"
domain verify prod hr.customer.test > "$WORK/verify" 2>&1 && ok "the proof of the domain is reachable before there is a certificate" || { cat "$WORK/verify" >&2; die "tenant domain verify"; }
rm /var/lib/erp-proxy/prod/hr.customer.test # the hour is over
domain add test hr.customer.test > /dev/null
proxy --instance prod --acme-server https://localhost:14000/dir; proxy --auto yes; grep -q "https is open for hr.customer.test" "$WORK/proxy" || { cat "$WORK/proxy" "$WORK/acme.log" >&2; die "no certificate for the customer's own domain"; }
says "an address of a customer of prod is not given to test" "no https yet for hr.customer.test: another installation of this machine has this address"
for _ in $(seq 1 45); do [ "$(status hr.customer.test "$address" /api/kernel/branding)" = 200 ] && break; sleep 1; done
is "the customer's own domain is served over https" 200 "$(status hr.customer.test "$address" /api/kernel/branding)"
domain make-first prod hr.customer.test > /dev/null; "$NEW/deploy/server/migrator.sh" prod tenant domain list --tenant acme > "$WORK/domains"
grep -q "^hr.customer.test.*(primary)" "$WORK/domains" && ! grep -q "^prod.two.test.*(primary)" "$WORK/domains" && ok "a served domain becomes the first address" || { cat "$WORK/domains" >&2; die "make-first"; }
domain make-first prod prod.two.test > /dev/null
serial() { openssl s_client -connect "$address:443" -servername "$1" < /dev/null 2>/dev/null | openssl x509 -noout -serial; }
old="$(serial prod.two.test)"; certbot renew --force-renewal --cert-name erp-prod-prod.two.test --no-random-sleep-on-renew > "$WORK/renew" 2>&1 || { tail "$WORK/renew" >&2; die "renewal"; }; sleep 3
[ -n "$old" ] && [ "$old" != "$(serial prod.two.test)" ] && ok "a renewed certificate is in use without anybody's doing" || die "the renewed certificate is not in use"
domain remove prod hr.customer.test > /dev/null; domain remove test hr.customer.test > /dev/null; proxy --auto yes; says "a removed domain loses its certificate" "certificate of hr.customer.test deleted"
is "and its answer" 000 "$(status hr.customer.test "$address" /)"
systemctl stop postgresql@16-test; "$NEW/deploy/server/proxy.sh" --auto yes > "$WORK/proxy" 2>&1 && die "a silent database went unnoticed" || true; is "while a control database is silent, its addresses stay as they are" 1 "$(grep -c "server_name test.two.test;" /etc/nginx/sites-available/erp-test.conf)"
systemctl start postgresql@16-test; systemctl restart erp-api-test erp-worker-test; smoke test
psql -h /run/erp-test-db -p 5433 -U postgres -d "$(env_of test ERP_CP_DATABASE | grep . || echo erp_control_plane)" -qAtXc "begin; lock table cp.tenant_domains; select pg_sleep(75)" > /dev/null & held=$!; sleep 1; asked=$(date +%s)
"$NEW/deploy/server/proxy.sh" --auto yes > "$WORK/proxy" 2>&1 && die "a control database that never answers went unnoticed" || true; [ $(($(date +%s) - asked)) -lt 72 ] && ok "a control database that never answers holds the run up for a minute, not for ever" || die "the run waited $(($(date +%s) - asked)) s"; wait $held
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 30 -subj "/CN=*.two.test" -addext "subjectAltName=DNS:*.two.test" -keyout /etc/erp/test/wild.key -out /etc/erp/test/wild.crt 2>/dev/null
proxy --instance test --cert /etc/erp/test/wild.crt --key /etc/erp/test/wild.key; is "a certificate of one's own, a wildcard, comes first" "/etc/erp/test/wild.crt" "$(sed -n 's/^ *ssl_certificate \(.*\);/\1/p' /etc/nginx/sites-available/erp-test.conf | sort -u)"
sed -i -E 's/^declare -a (CERTS|KEYS)=.*/declare -a \1=()/' /etc/erp/test/proxy.env; proxy --instance test; systemctl start erp-proxy.service && ok "the timer's run works as systemd starts it" || { journalctl -n 20 --no-pager -u erp-proxy >&2; die "erp-proxy.service"; }
for i in prod test; do
  is "$i: the customer's page over https" 200 "$(status $i.two.test "$address" /)"
  is "$i: strict https" "max-age=31536000" "$(web $i.two.test "$address" / -o /dev/null -D - | tr -d '\r' | awk -F': ' 'tolower($1) == "strict-transport-security" {print $2}')"
  is "$i: the console is shut to the outside" 403 "$(status console-$i.two.test "$address" /platform.html)"
  is "$i: the console opens through the tunnel" 200 "$(status console-$i.two.test 127.0.0.1 /platform.html)"
  answer="$(status console-$i.two.test "$address" "/api/public/tenant-endpoint?code=acme")"; [ "$answer" != 403 ] && [ "$answer" != 000 ] && ok "$i: phones may ask for a company code ($answer)" || die "$i: company code: $answer"
done
web prod.two.test "$address" /api/iam/auth/sign-in -o /dev/null -H 'X-Forwarded-For: 198.51.100.99' -H 'Content-Type: application/json' -d '{"login":"nobody-here","password":"wrong"}'
seen="$(psql -h /run/erp-prod-db -p 5432 -U postgres -d erp_t_acme -qAtXc "select string_agg(distinct host(ip_address), ',') from iam.login_attempts" 2>&1)"
is "the product sees the caller's address, not one the caller made up" "$address" "$seen"
web prod.two.test "$address" "/activate?token=never-in-a-log" -o /dev/null; web prod.two.test "$address" /report -o /dev/null; web prod.two.test "$address" /api/public/relations/page -o /dev/null
! grep -rq "never-in-a-log" /var/log/nginx && ok "no token in the proxy's log" || die "a token is in the proxy's log"
! grep -qE "/report|public/relations" /var/log/nginx/erp-prod*.log && ok "the anonymous-report page leaves no line in the proxy's log" || die "the proxy's log knows the reporter"

log "10. backups, and a trial restore of each"
for i in prod test; do sed -i "s|^RESTIC_REPOSITORY=.*|RESTIC_REPOSITORY=$WORK/store-$i|" /etc/erp/$i/backup.env; done
sed -i "s|^RESTIC_REPOSITORY=.*|RESTIC_REPOSITORY=$WORK/store-prod|" /etc/erp/test/backup.env
refused "test does not write into the backup store of prod" "names the same store" "$NEW/deploy/server/backup.sh" --instance test --init yes
sed -i "s|^RESTIC_REPOSITORY=.*|RESTIC_REPOSITORY=$WORK/store-test|" /etc/erp/test/backup.env
for i in prod test; do
  mkdir -p "/srv/erp-$i/state/files/tenants/acme/files"; echo "a file of $i" > "/srv/erp-$i/state/files/tenants/acme/files/kept"; chown -R "erp-$i:" "/srv/erp-$i/state/files"
  "$NEW/deploy/server/backup.sh" --instance $i --init yes | tail -1
  "$NEW/deploy/server/restore.sh" --instance $i --trial yes > "$WORK/trial" 2>&1 || { cat "$WORK/trial" >&2; die "trial restore of $i"; }
  grep "  ok " "$WORK/trial"; ok "trial restore of $i"
done
[ -z "$(ls -A /srv/erp-prod/backup-work /srv/erp-prod/restore-work 2>/dev/null)" ] && ok "nothing readable is left behind" || die "a work folder was left"
! grep -rqa "Acme prod" "$WORK/store-prod" && ok "the store holds nothing readable" || die "the store is not encrypted"

# Every program gets only the settings it needs. A look from inside, while each job runs, by both system users; and a program started by a rule of the database when a trial brings it back.
cat > /usr/local/bin/erp-look <<'L'
found=none
keys='^(RESTIC_|AWS_|ERP_SECRETS_KEY=|ERP_BACKUP_KEY=)'; [ "$(id -un)" != erp-test ] || keys='^(RESTIC_|AWS_)' # the hosts themselves need the key of the secret store
for f in /proc/[0-9]*/environ; do if (tr '\0' '\n' < "$f" | grep -E "$keys") > /dev/null 2>&1; then found=environment; fi; done
for f in /etc/erp/test/backup.env /srv/erp-test/state/secrets/secret-store.json /srv/erp-test/restore-work/out/srv/erp-test/backup-work/secret-store.json; do if cat "$f" > /dev/null 2>&1 && [ "${1:-}" = inside ]; then found=file; fi; done
if [ "${1:-}" = inside ]; then
  if (exec 3<> /dev/tcp/127.0.0.1/5433) 2> /dev/null; then found=network; fi
  if touch /srv/erp-test/log-out/planted 2> /dev/null; then found=folder; fi
fi
echo "$found"
L
looked() { # user, command ...: what the user finds while the command runs
  local user="$1" pid; shift; : > "$WORK/looks"; "$@" > "$WORK/looked" 2>&1 & pid=$!
  while kill -0 $pid 2> /dev/null; do runuser -u "$user" -- bash /usr/local/bin/erp-look >> "$WORK/looks"; done; wait $pid || { cat "$WORK/looked" >&2; echo "the job failed"; return; }; sort -u "$WORK/looks" | paste -sd' '; }
(cd /; exec env RESTIC_PASSWORD=control runuser -u erp-test-db -- sleep 20) & control=$!; sleep 1; is "(the look finds what is there to be found)" environment "$(runuser -u erp-test-db -- bash /usr/local/bin/erp-look)"; kill $control; wait $control || true; pkill -u erp-test-db sleep || true
is "during a backup the database server's user finds no login of the storage" none "$(looked erp-test-db "$NEW/deploy/server/backup.sh" --instance test)"
is "nor does the service user" none "$(looked erp-test "$NEW/deploy/server/backup.sh" --instance test)"
# What the test puts into the customer's database belongs to that database's owner, as everything of the product does.
acme() { PGOPTIONS="-c role=erp_t_acme_owner" psql -h /run/erp-test-db -p 5433 -U postgres -d erp_t_acme -qAtX -v ON_ERROR_STOP=1 "$@"; }
acme <<'Q'
create function public.look() returns boolean language plpgsql as $f$
declare said text;
begin
  if current_setting('listen_addresses') <> '' then return true; end if; -- in service
  create temp table seen (line text);
  copy pg_temp.seen from program 'bash /usr/local/bin/erp-look inside';
  select line into said from pg_temp.seen;
  raise exception 'seen from inside: %', said;
end $f$;
create table public.ruled (n int check (public.look()));
insert into public.ruled values (1);
Q
"$NEW/deploy/server/backup.sh" --instance test > /dev/null
refused "a rule of a customer's database starts no program during a trial: it runs with the rights of the database's owner" "permission denied to COPY" "$NEW/deploy/server/restore.sh" --instance test --trial yes
# And had somebody given the owner that right, the program finds nothing.
psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qc "grant pg_execute_server_program to erp_t_acme_owner"; "$NEW/deploy/server/backup.sh" --instance test > /dev/null
refused "a program started from inside the database during a trial finds no login, no key, no network and no other folder" "seen from inside: none" "$NEW/deploy/server/restore.sh" --instance test --trial yes
is "no login of a run is left on the server" 0 "$(psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qAtXc "select count(*) from pg_roles where rolname like 'erp_guest_%'")"
is "nothing of the trial goes on" "" "$(systemctl list-units --no-legend 'erp-restore-*'; ls -d /srv/erp-test/restore-work 2>/dev/null)"
psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qc "revoke pg_execute_server_program from erp_t_acme_owner"; acme -c "drop table public.ruled; drop function public.look()"; "$NEW/deploy/server/backup.sh" --instance test > /dev/null

psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qc 'create database "../../planted"'
refused "a database name that leads to another folder stops the backup" "a name this product does not make" "$NEW/deploy/server/backup.sh" --instance test
[ ! -e /srv/planted.dump ] && [ ! -e /srv/erp-test/planted.dump ] || die "the name was followed"
psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qc 'drop database "../../planted"'

# A link where the secret store should be: root must not store what it leads to.
systemctl stop erp-api-test erp-worker-test; dir=/srv/erp-test/state/secrets; runuser -u erp-test -- mv $dir/secret-store.json $dir/kept; runuser -u erp-test -- ln -s /srv/erp-prod/state/secrets/secret-store.json $dir/secret-store.json
"$NEW/deploy/server/backup.sh" --instance test > "$WORK/planted" 2>&1 && die "the backup of test followed a link into prod" || ok "the backup of test does not follow a link into prod"
rm $dir/secret-store.json; runuser -u erp-test -- ln -s /dev/zero $dir/secret-store.json
refused "nor does it take a secret store without an end" "larger than 64 MB" "$NEW/deploy/server/backup.sh" --instance test
rm $dir/secret-store.json; mv $dir/kept $dir/secret-store.json; systemctl start erp-api-test erp-worker-test
read -r size free < <(df --output=size,avail -B1M /srv/erp-test | tail -1); fallocate -l "$((free - size / 11))M" /srv/erp-test/full
refused "a restore that would fill the disk does not begin" "a tenth of it must stay free" "$NEW/deploy/server/restore.sh" --instance test --trial yes; rm /srv/erp-test/full
sed -i.bak 's/^ERP_BACKUP_KEY=.*/ERP_BACKUP_KEY=/' /etc/erp/test/erp.env; refused "no copy for the vault without the keys" "ERP_BACKUP_KEY is empty" "$NEW/deploy/server/settings-copy.sh" prod test; mv /etc/erp/test/erp.env.bak /etc/erp/test/erp.env
vault() { "$NEW/deploy/server/settings-copy.sh" "$@" > "$WORK/copy"; copy="$(grep -om1 '^/[^ ]*' "$WORK/copy")"; mv "$copy" "$copy.kept"; copy="$copy.kept"; } # it lies in the home of whoever called sudo; one file a minute
vault prod test; is "the copy for the vault is nobody else's" "${SUDO_USER:-root} 600" "$(stat -c '%U %a' "$copy")"
for i in prod test; do "$NEW/deploy/server/restore.sh" --instance $i --trial yes --vault-copy "$copy" > "$WORK/trial" 2>&1 || { cat "$WORK/trial" >&2; die "trial restore with the vault's copy"; }; done; ok "the vault's copy opens the backups"
echo "# changed" >> /etc/erp/test/backup.env; refused "an old copy is noticed" "is not today's" "$NEW/deploy/server/restore.sh" --instance test --trial yes --vault-copy "$copy"; sed -i '$d' /etc/erp/test/backup.env

log "10a. the continuous copy"
continuous() { "$NEW/deploy/server/continuous.sh" --instance "$@"; }
data() { acme -c "$1"; }
sed -i "s|^RESTIC_REPOSITORY_CONTINUOUS=.*|RESTIC_REPOSITORY_CONTINUOUS=$WORK/store-test|" /etc/erp/test/backup.env
refused "it does not share a place with the daily backup" "names the same store" "$NEW/deploy/server/continuous.sh" --instance test --start yes
for i in prod test; do sed -i "s|^RESTIC_REPOSITORY_CONTINUOUS=.*|RESTIC_REPOSITORY_CONTINUOUS=$WORK/store-$i-log|" /etc/erp/$i/backup.env; done
servers="$(systemctl show -p MainPID --value postgresql@16-prod postgresql@16-test | tr '\n' ' ')"
for i in prod test; do continuous $i --start yes --mail prod > "$WORK/started" 2>&1 || { cat "$WORK/started" >&2; die "the continuous copy of $i"; }; done; grep "copy" "$WORK/started"
is "it was switched on without a restart of a database server" "$servers" "$(systemctl show -p MainPID --value postgresql@16-prod postgresql@16-test | tr '\n' ' ')"
for i in prod test; do is "the database server's user of $i reads neither the login nor the password of the store" "" "$(for f in /etc/erp/$i/backup.env /var/lib/erp-backup/$i.continuous/bases; do runuser -u erp-$i-db -- cat $f 2>/dev/null; done)"; done
[ "$(($(date +%s) - $(cat /var/lib/erp-backup/prod.copy)))" -lt 300 ] && ok "the copy is up to date" || die "the copy of prod"
systemctl start erp-copy-prod.service erp-base-prod.service && ok "both jobs run as systemd starts them" || { journalctl -n 20 --no-pager -u erp-copy-prod -u erp-base-prod >&2; die "the jobs of the continuous copy"; }
systemctl start --no-block erp-copy-prod.service; sleep 0.3; asked=$(date +%s); continuous prod --run copy > /dev/null; [ "$(cat /var/lib/erp-backup/prod.copy)" -ge "$asked" ] && ok "a copy asked for while another one runs is made after it" || die "a copy that was asked for was left out"
watch() { "$NEW/deploy/server/check.sh" --watch yes --mail prod > "$WORK/watch" 2>&1 || true; }
letters() { grep -l "continuous copy of test $1" "$WORK"/mails/*.eml 2>/dev/null | wc -l; }
watch; is "while the copy works nobody gets an e-mail" 0 "$(letters "")"
mv "$WORK/store-test-log" "$WORK/gone"; refused "the other place does not answer: the copy fails" "the other place" "$NEW/deploy/server/continuous.sh" --instance test --run copy
healthy && data "select 1" > /dev/null && ok "and people go on working" || die "the database of test does not answer"
echo $(($(date +%s) - 2400)) > /var/lib/erp-backup/test.copy; watch; watch; is "after half an hour an e-mail says so, once" 1 "$(letters "has stopped")"
[ -d "$WORK/store-test-log" ] && rm -rf "$WORK/store-test-log"; mv "$WORK/gone" "$WORK/store-test-log"; continuous test --run copy; watch; is "it goes on by itself, and an e-mail says that, too" 1 "$(letters "works again")"
systemctl stop erp-copy-test.timer erp-base-test.timer; systemctl start erp-copy-test.service # from here each step is done by hand
# Too much waits: it is thrown away before it can hurt the database, and the copy begins again by itself, with the limit as it is (R-3741). Here 3 MB stand for 10 GB.
status=/var/lib/erp-backup/test.continuous conf=/etc/postgresql/16/test/conf.d/z-erp-continuous.conf
sed -i 's/ 10000 "%p"/ 3 "%p"/' $conf; systemctl reload postgresql@16-test; sleep 2
much() { data "create table public.much as select n, md5(n::text) from generate_series(1, 400000) n; drop table public.much" > /dev/null; psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qAtXc "select pg_switch_wal()" > /dev/null; }
handed() { for _ in $(seq 1 120); do [ -z "$(ls /srv/erp-test/db/pg_wal/archive_status/*.ready 2>/dev/null)" ] && return; sleep 0.5; done; die "the log is not handed over"; }
at_other() { # moment, further words: a restore of test from the continuous copy; the text is in $WORK/back
  local moment="$1"; shift; "$NEW/deploy/server/restore.sh" --instance test --trial yes --at "$moment" "$@" > "$WORK/back" 2>&1; }
back() { grep -o 'erp_r_acme_[0-9]*' "$WORK/back" | head -1; }
away() { psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qc "drop database $(back)"; sleep 2; } # a drop and a copy in the same second is a case of its own (R-3878, section 10b)
rows() { psql -h /run/erp-test-db -p 5433 -U postgres -d "$(back)" -qAtXc "select string_agg(n::text, ',' order by n) from public.$1"; } # of that table in the database that was brought back
brought() { rows "$1"; away; }
named() { grep -o 'it reaches until [0-9:. -]*' "$1" | sed 's/it reaches until //; s/ *$//'; }
data "create table public.gaps (n int); insert into public.gaps values (1)"; continuous test --run copy > /dev/null
mv "$WORK/store-test-log" "$WORK/gone"; much; handed; much; handed; data "insert into public.gaps values (2)"; sleep 1; inside="$(date -u '+%F %T')"; sleep 1; data "insert into public.gaps values (3)"; much; handed
[ -e /srv/erp-test/log-out/gap ] && ok "beyond its limit the waiting log is thrown away, and none of it stays on the database's own disk" || die "no gap was noted"
rm /var/lib/erp-backup/test.copy; systemctl start erp-copy-test.service 2> /dev/null && die "a copy without a place" || true
mv "$WORK/gone" "$WORK/store-test-log"
# The first copy after that lacks work, and a restore must say so (R-3877).
systemctl start erp-copy-test.service || true
refused "a moment whose work was thrown away is refused, with the moment the copy does reach" "work before that moment is missing in the copy (log was thrown away" "$NEW/deploy/server/restore.sh" --instance test --trial yes --at "$inside"; until="$(named "$WORK/refused")"
at_other latest --bring-back erp_t_acme || { cat "$WORK/back" >&2; die "the last moment of a copy with a gap"; }
grep -q "as of $until UTC stands" "$WORK/back" && grep -q "what was confirmed after $until UTC is not in it" "$WORK/back" && ok "the last moment is that moment, and the restore says so" || { cat "$WORK/back" >&2; die "which moment came back is not said"; }
is "with the work until then" 1 "$(brought gaps)"
for _ in $(seq 1 40); do systemctl start erp-copy-test.service || true; [ ! -e /var/lib/erp-backup/test.copy ] || break; sleep 3; done
[ -e /var/lib/erp-backup/test.copy ] && ok "when the place answers again, the copy goes on by itself, with a new base copy" || { journalctl -n 30 --no-pager -u erp-copy-test -u erp-base-test >&2; die "the copy did not go on"; }
echo $(($(date +%s) - 90000)) > /var/lib/erp-backup/test.copy; echo "more than 3 MB waited to be copied" > $status/broken; watch; grep -lq "Log was thrown away: more than 3 MB waited" "$WORK"/mails/*.eml && ok "its e-mail says why log was thrown away" || die "the reason is not in the e-mail"; rm $status/broken
sed -i 's/ 3 "%p"/ 10000 "%p"/' $conf; systemctl reload postgresql@16-test; sleep 2; continuous test --run copy > /dev/null; watch
refused "after the new base copy a moment inside the gap is refused as well" "it reaches until $until UTC only" "$NEW/deploy/server/restore.sh" --instance test --trial yes --at "$inside"; data "drop table public.gaps"
for i in prod test; do "$NEW/deploy/server/restore.sh" --instance $i --trial yes --at latest > "$WORK/trial" 2>&1 || { cat "$WORK/trial" >&2; die "trial restore of the continuous copy of $i"; }; grep "  ok " "$WORK/trial"; ok "trial restore of the continuous copy of $i"; done
# A piece is missing at the other place: the restore must say so, and until when it reaches, not come back with less and call it good. The moment it names has the last work in it (R-3748).
data "create table public.holes (n int)"; data "insert into public.holes values (1)"; data "select pg_switch_wal()" > /dev/null; sleep 2; hole="$(data "insert into public.holes values (2); select pg_walfile_name(pg_switch_wal() - 1)")"; data "insert into public.holes values (3)"; handed
mv /srv/erp-test/log-out/$hole.gz "$WORK/piece.gz"; continuous test --run copy > /dev/null
refused "a trial finds a missing piece of the log, and says until when it reaches" "a piece of the log is missing: it reaches until" "$NEW/deploy/server/restore.sh" --instance test --trial yes --at latest; tail -1 "$WORK/refused"
at_other "$(named "$WORK/refused")" --bring-back erp_t_acme || { cat "$WORK/back" >&2; die "the moment it named"; }
is "the moment it names holds the last work before the hole" 1 "$(brought holes)"
mv "$WORK/piece.gz" /srv/erp-test/log-out/$hole.gz; continuous test --run copy > /dev/null
at_other "$(date -u -d "@$(cat /var/lib/erp-backup/test.copy)" '+%F %T')" && ok "a moment after the last work is no reason to refuse" || { cat "$WORK/back" >&2; die "the moment of the copy itself"; }
data "drop table public.holes"
! grep -rqa "Acme prod" "$WORK/store-prod-log" && ok "the place holds nothing readable" || die "the continuous copy is not encrypted"
refused "a moment that was not copied yet is refused" "reaches until" "$NEW/deploy/server/restore.sh" --instance test --trial yes --at "$(date -u -d '+1 hour' '+%F %T')"
refused "a moment before the first base copy, too" "no base copy is as old" "$NEW/deploy/server/restore.sh" --instance test --trial yes --at "$(date -u -d '-2 hours' '+%F %T')"

log "10b. what must hold when something goes wrong"
there() { (set -a; . /etc/erp/test/backup.env; RESTIC_REPOSITORY="$RESTIC_REPOSITORY_CONTINUOUS"; set +a; exec restic -q "$@"); }
when() { cat /var/lib/erp-backup/test.copy; }
is "during a copy the database server's user finds no login of the storage" none "$(looked erp-test-db continuous test --run copy)"
is "nor during a base copy" none "$(looked erp-test-db continuous test --run base)"
is "nor does the service user" none "$(looked erp-test continuous test --run copy)"
archiver="$(pgrep -u erp-test-db -f 'archiver')"; waiting() { for _ in $(seq 1 100); do [ -z "$(ls /srv/erp-test/db/pg_wal/archive_status/*.ready 2>/dev/null)" ] || return 0; sleep 0.2; done; die "no piece of the log waits"; }
kill -STOP "$archiver"; data "create table public.later (n int); drop table public.later"; continuous test --run copy > "$WORK/copy-run" 2>&1 & one=$!; waiting; sleep 1; later=$(date +%s); data "create table public.later (n int); drop table public.later"; sleep 1; kill -CONT "$archiver"; wait $one
[ "$(when)" -lt "$later" ] && ok "a copy claims only the work before it began" || die "a copy claims work it does not hold"
data "create table public.later (n int); drop table public.later"; was="$(when)"; kill -STOP "$archiver"
refused "a copy without its last piece of the log is not complete" "not handed over within a minute" "$NEW/deploy/server/continuous.sh" --instance test --run copy; kill -CONT "$archiver"; is "and does not count as one" "$was" "$(when)"; handed
# That copy went out all the same. While it is the last one, a moment after the last work is refused; the next complete copy has it (R-3877).
data "create table public.late (n int); insert into public.late values (1)"; continuous test --run copy > /dev/null; kill -STOP "$archiver"; data "insert into public.late values (2)"; sleep 1; after="$(date -u '+%F %T')"; sleep 1
continuous test --run copy > /dev/null 2>&1 && die "a copy without its last piece" || true
refused "a moment whose work was not handed over is refused, with the moment the copy does reach" "(its last piece of the log was not handed over within a minute): it reaches until" "$NEW/deploy/server/restore.sh" --instance test --trial yes --at "$after"
at_other "$(named "$WORK/refused")" --bring-back erp_t_acme || { cat "$WORK/back" >&2; die "the moment it named"; }; is "the moment it names has the work until then" 1 "$(rows late)"
kill -CONT "$archiver"; away; handed; continuous test --run copy > /dev/null; at_other "$after" --bring-back erp_t_acme || { cat "$WORK/back" >&2; die "the next complete copy was not taken"; }
is "with the next complete copy that moment comes back whole" "1,2" "$(brought late)"; data "drop table public.late"
# PostgreSQL marks a database before it drops it; when the drop is cut short, it stays like that and lets nobody in (R-3878).
server() { psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qAtXc "$1"; }
marked() { server "update pg_database set datconnlimit = $2 where datname = '$1'"; }
server "create database erp_left"; marked erp_left -2; continuous test --run copy > /dev/null
at_other latest --bring-back erp_t_acme && grep -q "erp_left is left out" "$WORK/back" && ok "a database whose drop was cut short stops no restore; it is named" || { cat "$WORK/back" >&2; die "a restore with a database half dropped"; }; away
"$NEW/deploy/server/backup.sh" --instance test > "$WORK/back" 2>&1 && grep -q "erp_left is left out" "$WORK/back" && ok "nor the daily backup" || { cat "$WORK/back" >&2; die "a backup with a database half dropped"; }
refused "the one that is asked for is refused" "erp_left is needed" "$NEW/deploy/server/restore.sh" --instance test --trial yes --at latest --bring-back erp_left; server "drop database erp_left"
marked erp_t_acme -2; refused "a backup without a database a customer uses is refused" "erp_t_acme is needed" "$NEW/deploy/server/backup.sh" --instance test; marked erp_t_acme -1; data "select 1" > /dev/null
was="$(cat $status/bases)"; rm -f $status/trying; continuous test --run base > "$WORK/copy-run" 2>&1 & one=$!; for _ in $(seq 1 100); do [ -e $status/trying ] && break; sleep 0.1; done
runuser -u erp-test-db -- touch /srv/erp-test/log-out/gap; ! wait $one && grep -q "thrown away meanwhile" "$WORK/copy-run" && ok "a base copy during which log was thrown away fails" || { cat "$WORK/copy-run" >&2; die "a base copy with a gap"; }
is "and is not on the list" "$was" "$(cat $status/bases)"; runuser -u erp-test-db -- rm /srv/erp-test/log-out/gap

# Which pieces of the log stay here. Three base copies; their times are then moved back.
first() { sed -n "$1p" "$WORK/three" | cut -d' ' -f4; }
aged() { # hours since each of the three
  local n=0 h now; now=$(date +%s); for h in "$@"; do n=$((n + 1)); sed -n "${n}p" "$WORK/three" | awk -v b=$(($(date +%s) - h * 60)) '{$2 = b; $3 = b + 30; print}'; done > $status/bases; }
have() { if [ -e "/srv/erp-test/log-out/$(first "$1").gz" ]; then echo here; else echo gone; fi; }
for n in 1 2 3; do much; continuous test --run base > /dev/null; much; done; tail -3 $status/bases > "$WORK/three"; continuous test --run copy > /dev/null
is "base copies one soon after the other: nothing is dropped" "here here here" "$(have 1) $(have 2) $(have 3)"
aged 400 70 60; continuous test --run copy > /dev/null; is "only one that is two hours older than the last lets older log go" "here here here" "$(have 1) $(have 2) $(have 3)"
aged 900 400 60; continuous test --run copy > /dev/null; is "the log since the base copy before the last one stays, older log goes" "gone here here" "$(have 1) $(have 2) $(have 3)"

# What stays at the other place: every copy of three days, then one an hour, for 16 days; one after which log was dropped early stays all the time.
old() { echo x | there backup --host erp-test --tag "$1" ${3:+--tag "$3"} --time "$(date -u -d "$2" '+%F %T')" --stdin --stdin-filename x; }
for at in "2 days ago" "2 days ago 1 minute" "15 days ago" "20 days ago"; do old log "$at"; done; day="$(date -u -d '5 days ago' +%F)"; old log "$day 10:10"; old log "$day 10:20" kept; old log "$day 10:40"; old log "20 days ago" kept; old base "15 days ago"; old base "20 days ago"
seen() { there snapshots --json | python3 -c 'import json, sys, datetime, re
now = datetime.datetime.now(datetime.timezone.utc); out = []
for s in json.load(sys.stdin):
    at = datetime.datetime.fromisoformat(re.sub(r"\.\d+", "", s["time"]).replace("Z", "+00:00")); days = (now - at).days
    if days >= 1: out.append((-days, at.strftime("%H:%M") if days in (4, 5) else "", "+".join(s["tags"])))
print(" ".join(f"{-d}d{t}:{g}" for d, t, g in sorted(out)))'; }
is "(before the cleaning ten old ones are there)" 10 "$(seen | wc -w)"
continuous test --run base > /dev/null; seen > "$WORK/seen"
[ "$(tr ' ' '\n' < "$WORK/seen" | sed 's/^[0-9]*d//' | sort | paste -sd' ')" = "$(printf '%s\n' ":log" ":log" ":log" ":base" "10:20:log+kept" "10:40:log" | sort | paste -sd' ')" ] && ok "every copy of three days, one an hour of 16 days, the kept ones and the base copies are still there; older ones are not: $(cat "$WORK/seen")" || { cat "$WORK/seen" >&2; die "what stays at the other place"; }

# A copy that is cut short, with the file it was sending. The machine restarts, say: its lock stays there.
head -c 400M /dev/urandom > /srv/erp-test/state/files/large; chown erp-test: /srv/erp-test/state/files/large; rm /var/lib/erp-backup/test.copy
continuous test --run copy > "$WORK/copy-run" 2>&1 & one=$!; for _ in $(seq 1 200); do [ -n "$(ls "$WORK/store-test-log/locks" 2>/dev/null)" ] && [ -d /srv/erp-test/copy-work ] && pgrep -f 'restic .*backup .*erp-test' > /dev/null && break; sleep 0.1; done
run="$(systemctl list-units --no-legend --plain 'run-*' | grep "continuous.sh" | awk '{print $1}' | head -1)"; is "the first copy has hours, not minutes" 12h "$(systemctl show -p RuntimeMaxUSec --value "$run")"
sleep 1; pkill -KILL -f 'restic .*backup .*erp-test' || die "the copy had ended already"; wait $one && die "a copy without its program" || true
[ -n "$(ls "$WORK/store-test-log/locks")" ] && ok "a copy that was cut short leaves its lock there" || die "no lock was left"
timeout 120 "$NEW/deploy/server/continuous.sh" --instance test --run base > "$WORK/copy-run" 2>&1 && [ -z "$(ls "$WORK/store-test-log/locks")" ] && ok "the next base copy takes it away and cleans" || { cat "$WORK/copy-run" >&2; die "the lock"; }
rm /srv/erp-test/state/files/large; continuous test --run copy > /dev/null
rm $status/cleaned; [[ "$("$NEW/deploy/server/check.sh" || true)" == *"LOOK  test: the place of the continuous copy was cleaned"* ]] && ok "the daily check asks when the place was last cleaned" || die "the cleaning in the check"
continuous test --run base > /dev/null; [ -s $status/cleaned ] && ok "a cleaning that is due is made" || die "no cleaning"

# What a service user or the database server's user can lay down.
dir=/srv/erp-test/state/secrets; systemctl stop erp-api-test erp-worker-test; runuser -u erp-test -- mv $dir/secret-store.json $dir/kept; runuser -u erp-test -- ln -s /dev/zero $dir/secret-store.json
refused "a secret store without an end is not taken" "larger than 64 MB" "$NEW/deploy/server/continuous.sh" --instance test --run copy; rm $dir/secret-store.json; mv $dir/kept $dir/secret-store.json; systemctl start erp-api-test erp-worker-test
echo "root only" > "$WORK/roots"; pgconf=/etc/postgresql/16/test; mv $conf $conf.kept; mv $conf.kept "$WORK/z.conf"; chown -R erp-test-db: $pgconf; runuser -u erp-test-db -- ln -s "$WORK/roots" $conf # a place as an older release left it
for what in --start --stop; do refused "root follows no link among the settings of the database server ($what)" "not an ordinary file" "$NEW/deploy/server/continuous.sh" --instance test $what yes; done
is "the file it leads to is as it was" "root only root" "$(cat "$WORK/roots") $(stat -c %U "$WORK/roots")"; rm $conf; mv "$WORK/z.conf" $conf

# Switched off on a place whose settings do not know the log yet: nothing may pile up on the database's own disk.
sed -i.new '/^archive_/d' $pgconf/conf.d/erp.conf; mv $pgconf/conf.d/erp.conf.new "$WORK/erp.conf"; continuous test --stop yes > /dev/null; sleep 1; much; handed
is "switched off, the database server keeps no log, also on a place of an older release" "on /bin/true 0" "$(data "show archive_mode") $(data "show archive_command") $(ls /srv/erp-test/log-out | wc -l)"
cp "$WORK/erp.conf" $pgconf/conf.d/erp.conf

# The window is closed during the first copy; the timers go on.
"$NEW/deploy/server/continuous.sh" --instance test --start yes > "$WORK/started" 2>&1 & one=$!; for _ in $(seq 1 300); do grep -q "the first base copy" "$WORK/started" && break; sleep 0.1; done; kill -KILL $one; wait $one 2> /dev/null || true
is "whatever happens to the window of the first copy, the timers are there" "active active" "$(systemctl is-active erp-copy-test.timer erp-base-test.timer | paste -sd' ')"
for _ in $(seq 1 40); do systemctl start erp-copy-test.service || true; [ ! -e /var/lib/erp-backup/test.copy ] || break; sleep 3; done; [ -e /var/lib/erp-backup/test.copy ] && ok "and complete the first copy" || { journalctl -n 20 --no-pager -u erp-copy-test -u erp-base-test >&2; die "the first copy"; }

# The place is damaged: another one is named, as the runbook says.
sed -i "s|^RESTIC_REPOSITORY_CONTINUOUS=.*|RESTIC_REPOSITORY_CONTINUOUS=$WORK/store-test-other|" /etc/erp/test/backup.env
refused "another place is not begun without being asked" "names another place than before" "$NEW/deploy/server/continuous.sh" --instance test --run copy
continuous test --start yes > "$WORK/started" 2>&1 || { cat "$WORK/started" >&2; die "another place"; }; is "at another place the list of base copies begins anew" 1 "$(wc -l < $status/bases)"
"$NEW/deploy/server/restore.sh" --instance test --trial yes --at latest > "$WORK/trial" 2>&1 && ok "and the copy there can be restored" || { cat "$WORK/trial" >&2; die "trial at another place"; }
cp /etc/erp/test/backup.env "$WORK/backup.env"; sed -i "s|^RESTIC_PASSWORD=.*|RESTIC_PASSWORD=wrong|" /etc/erp/test/backup.env
refused "a wrong password is one clear sentence" "cannot be opened with the place, login and password" "$NEW/deploy/server/restore.sh" --instance test --trial yes --at latest; is "and no more" 1 "$(wc -l < "$WORK/refused")"; cat "$WORK/backup.env" > /etc/erp/test/backup.env

log "11. test is upgraded while prod is asked twice a second"
(while :; do healthy && echo ok || echo no; sleep 0.5; done) > "$WORK/asked" 2>/dev/null & PROBE=$!
prods="$(cat /etc/erp/prod/settings/api.env | sha256sum)"
migrated() { psql -h "/run/erp-$1-db" -p "${PG[$1]}" -U postgres -d erp_t_acme -qAtXc "select count(*) from meta.schema_history"; }
was_test="$(migrated test)" was_prod="$(migrated prod)"
other 0.9.1; units="$(cat /etc/systemd/system/erp-*-test.service /etc/erp/test/settings/*.env | sha256sum)"
"${REL[test]}/deploy/install.sh" --profile saas --env /etc/erp/test/erp.env --generate-keys yes --control-plane-only yes > "$WORK/prepared" 2>&1 || { tail -5 "$WORK/prepared" >&2; die "preparing a release for a fleet run"; }
is "a release prepared for a fleet run leaves the running one its settings and units" "$units" "$(cat /etc/systemd/system/erp-*-test.service /etc/erp/test/settings/*.env | sha256sum)"
[ -f /etc/erp/test/release-0.9.1/erp-api-test.service ] && [ -f /etc/erp/test/release-0.9.1/api.env ] || die "the prepared settings are missing"
systemctl stop erp-api-test erp-worker-test; install test; smoke test
kill "$PROBE"; PROBE=""
is "test runs the new release" "${REL[test]}/api" "$(systemctl show -p WorkingDirectory --value erp-api-test)"
is "the upgrade brought the customer of test the script it lacked" "$((was_test + 1))" "$(migrated test)"
is "the customer of prod was not touched" "$was_prod" "$(migrated prod)"
is "prod answered every time ($(grep -c . "$WORK/asked") questions)" 0 "$(grep -c no "$WORK/asked" || true)"
is "prod runs the same processes" "$before" "$(systemctl show -p MainPID --value erp-api-prod erp-worker-prod | tr '\n' ' ')"
is "the settings of prod are the same" "$prods" "$(cat /etc/erp/prod/settings/api.env | sha256sum)"
refused "the switch to a restored copy asks which installation is meant" "pg-port says which one" "$NEW/deploy/put-in-service.sh" --code acme --restored erp_r_acme --pg-host 127.0.0.1

log "12. test is lost and comes back from its backup"
"$NEW/deploy/server/backup.sh" --instance test > /dev/null
refused "a rebuild does not touch a place in use" "holds databases already" "$NEW/deploy/server/restore.sh" --instance test --rebuild yes
rows="$(psql -h /run/erp-test-db -p 5433 -U postgres -d erp_t_acme -qAtXc "select count(*) from iam.users")"
systemctl stop erp-api-test erp-worker-test; vault test
lose() { # everything of test on this machine
  systemctl disable -q --now erp-copy-test.timer erp-base-test.timer; systemctl stop erp-copy-test.service erp-base-test.service; for run in copy base; do flock -w 120 "/run/erp-$run-test.lock" true || die "a $run does not end"; done; rm -rf /var/lib/erp-backup/test.* /etc/systemd/system/erp-*-test.*
  pg_dropcluster --stop 16 test 2> /dev/null || true; umount /srv/erp-test; gone; }
gone() { rm -rf /etc/erp/test /etc/postgresql/16/test /var/lib/erp-volumes/test.img /etc/systemd/system/erp-*-test.service*; sed -i '/erp-test/d' /etc/fstab; systemctl daemon-reload; }
lose
mkdir -m 700 /etc/erp/test; tar -xzf "$copy" -C /etc/erp # from the vault, and nothing else
"$NEW/deploy/server/instance.sh" --instance test --size test --pg-port 5433 --api-port 5180 --volume-gb "$VOLUME" > /dev/null
"${REL[test]}/deploy/server/restore.sh" --instance test --rebuild yes; install test; smoke test
is "the files are back, and belong to the service user" "a file of test" "$(runuser -u erp-test -- cat /srv/erp-test/state/files/tenants/acme/files/kept)"
is "the people of the customer are back" "$rows" "$(psql -h /run/erp-test-db -p 5433 -U postgres -d erp_t_acme -qAtXc "select count(*) from iam.users")"
python3 "$HERE/platform_admin.py" signin --url "http://127.0.0.1:5180" --host console-test.two.test --email prov@test.two.test --password "Two-Prov-2026!" --state "$WORK/prov-test.json" > /dev/null && ok "a person signs in with the password and authenticator of before" || die "sign-in after the rebuild"

log "12a. test is lost once more, and comes back from the continuous copy with the work of the last minutes"
continuous test --start yes > /dev/null
data "create table public.moments (n int); insert into public.moments values (1)"; echo "handed in just now" > /srv/erp-test/state/files/tenants/acme/files/late; chown erp-test: /srv/erp-test/state/files/tenants/acme/files/late
continuous test --run copy; data "insert into public.moments values (2)"; vault test
server="$(systemctl show -p MainPID --value postgresql@16-test)"; kill -0 "$server" # killed, not stopped: it has no time to write anything down (systemctl kill reports an error on Ubuntu 24.04 although it did it)
systemctl kill -s KILL postgresql@16-test erp-api-test erp-worker-test 2> /dev/null || true; sleep 1; ! kill -0 "$server" 2> /dev/null && ok "the database server was killed in the middle of its work" || die "the database server still runs"; systemctl stop erp-api-test erp-worker-test postgresql@16-test; lose
mkdir -m 700 /etc/erp/test; tar -xzf "$copy" -C /etc/erp
"$NEW/deploy/server/instance.sh" --instance test --size test --pg-port 5433 --api-port 5180 --volume-gb "$VOLUME" > /dev/null
asked=$(date +%s); "${REL[test]}/deploy/server/restore.sh" --instance test --rebuild yes --at latest; echo "        ($(($(date +%s) - asked)) s)"; install test; smoke test
is "what was copied is back, what came after the last copy is not" 1 "$(data "select string_agg(n::text, ',' order by n) from public.moments")"
is "so is the file handed in last" "handed in just now" "$(runuser -u erp-test -- cat /srv/erp-test/state/files/tenants/acme/files/late)"
python3 "$HERE/platform_admin.py" signin --url "http://127.0.0.1:5180" --host console-test.two.test --email prov@test.two.test --password "Two-Prov-2026!" --state "$WORK/prov-test.json" > /dev/null && ok "a person signs in" || die "sign-in after the second rebuild"
[ -z "$(ls -A /srv/erp-test/restore-work 2>/dev/null)" ] && ok "no work folder is left" || die "a work folder was left"
continuous test --start yes > /dev/null && ok "the continuous copy goes on from there" || die "the continuous copy after the rebuild"

continuous test --stop yes > /dev/null; is "switched off, the database server keeps no log for it any more" "/bin/true 0" "$(psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qAtXc "show archive_command") $(ls /srv/erp-test/log-out | wc -l)"
continuous test --start yes > /dev/null

log "12b. one customer goes back to the minute before a mistake"
data "insert into public.moments values (3)"; people="$(data "select count(*) from iam.users")"; sleep 2; moment="$(date -u '+%F %T')"; sleep 2
data "delete from public.moments; insert into public.moments values (4)"; continuous test --run copy
"$NEW/deploy/server/restore.sh" --instance test --trial yes --at "$moment" --bring-back erp_t_acme > "$WORK/back" 2>&1 || { cat "$WORK/back" >&2; die "going back to a moment"; }; cat "$WORK/back"
back="$(back)"
is "the customer still works on the present one" 4 "$(data "select string_agg(n::text, ',' order by n) from public.moments")"
systemctl stop erp-api-test erp-worker-test
ERP_PG_ADMIN_PASSWORD="$(env_of test ERP_PG_ADMIN_PASSWORD)" "$NEW/deploy/put-in-service.sh" --code acme --restored "$back" --pg-host 127.0.0.1 --pg-port 5433 > "$WORK/switched" 2>&1 || { cat "$WORK/switched" >&2; die "changing over"; }
systemctl start erp-api-test erp-worker-test; smoke test; now="$(grep -om1 'erp_rb_acme_[0-9]*' "$WORK/switched")"
is "after the change everything is as it was at that moment" "1,3 $people" "$(psql -h /run/erp-test-db -p 5433 -U postgres -d "$now" -qAtXc "select (select string_agg(n::text, ',' order by n) from public.moments) || ' ' || (select count(*) from iam.users)")"

log "13. the daily check"
kill -0 "$SINK"; "$NEW/deploy/server/check.sh" --mail prod || true
[[ "$("$NEW/deploy/server/check.sh" || true)" == *"ok    prod: the continuous copy holds everything until"* ]] && ok "it knows the continuous copy" || die "the continuous copy in the check"
echo $(($(date +%s) - 7200)) > /var/lib/erp-proxy/last; [[ "$("$NEW/deploy/server/check.sh" || true)" == *"LOOK  prod: the addresses are looked after"* ]] && ok "it notices when the addresses are no longer looked after" || die "an old run of the proxy went unnoticed"; systemctl start erp-proxy.service || true
[[ "$("$NEW/deploy/server/check.sh" || true)" == *"LOOK  test: the vault holds"* ]] && ok "after the rebuild the vault's copy is to be proved again" || die "the check of the vault"
"$NEW/deploy/server/restore.sh" --instance test --trial yes --vault-copy "$copy" > /dev/null
[[ "$("$NEW/deploy/server/check.sh" || true)" == *"LOOK  prod: the vault holds"* ]] && ok "the place of the continuous copy is a setting that belongs in the vault, too" || die "a changed setting went unnoticed"
vault prod; "$NEW/deploy/server/restore.sh" --instance prod --trial yes --vault-copy "$copy" > /dev/null
"$NEW/deploy/server/check.sh" > "$WORK/check" || true; ! grep -q "LOOK.*\(vault holds\|no https\|shut off\|looked after\)" "$WORK/check" && ok "vault, addresses and separation are in order" || { cat "$WORK/check" >&2; die "the check"; }
nft delete table inet erp_instances; [[ "$("$NEW/deploy/server/check.sh" || true)" == *"LOOK  the installations are shut off from each other"* ]] && ok "it notices when the rules between the installations are gone" || die "missing rules went unnoticed"; systemctl restart erp-instances-firewall
grep -lq "thing(s) to look at\|everything in order" "$WORK"/mails/*.eml && ok "its e-mail arrived" || die "no e-mail of the check"
for i in prod test; do "$NEW/deploy/server/backup.sh" --instance $i --schedule 21:30 > /dev/null; done; "$NEW/deploy/server/check.sh" --schedule 04:30 --mail prod > /dev/null
systemctl start erp-backup-prod.service && ok "the daily backup runs as systemd starts it" || { journalctl -n 20 --no-pager -u erp-backup-prod >&2; die "the daily backup"; }

log "14. test is switched off and on"
systemctl disable -q --now erp-api-test erp-worker-test postgresql@16-test erp-backup-test.timer erp-copy-test.timer erp-base-test.timer; systemctl daemon-reload
is "nothing of test starts again by itself" "disabled disabled disabled" "$(systemctl is-enabled erp-api-test erp-worker-test postgresql@16-test | paste -sd' ')"
[[ "$("$NEW/deploy/server/check.sh" || true)" == *"test is switched off on purpose"* ]] && ok "the daily check knows it" || die "the daily check of a switched-off test"
systemctl disable -q erp-api-prod; [[ "$("$NEW/deploy/server/check.sh" || true)" == *"LOOK  prod, the production, is switched off"* ]] && ok "a switched-off production is no matter of course" || die "a switched-off production"; systemctl enable -q erp-api-prod
healthy && ok "prod answers" || die "prod does not answer"
"$NEW/deploy/server/continuous.sh" --instance prod --stop yes > /dev/null; [[ "$("$NEW/deploy/server/check.sh" || true)" == *"LOOK  prod: no continuous copy"* ]] && ok "a production without its continuous copy is no matter of course" || die "a production without a continuous copy"
systemctl enable -q --now postgresql@16-test erp-api-test erp-worker-test erp-backup-test.timer; smoke test

log "memory now (idle, one customer each)"
for i in prod test; do for unit in postgresql@16-$i erp-api-$i erp-worker-$i; do echo "  $unit: $(( $(systemctl show -p MemoryCurrent --value $unit | grep -E '^[0-9]+$' || echo 0) / 1048576 )) MB"; done; done

log "15. test is removed for good"
refused "production is not removed" "is not a test installation" "$NEW/deploy/server/remove.sh" --instance prod --yes-delete prod
refused "only when the name is said" "say --yes-delete test" "$NEW/deploy/server/remove.sh" --instance test
date -d '3 days ago' +%s > /var/lib/erp-backup/test.last; refused "only after a backup" "older than a day" "$NEW/deploy/server/remove.sh" --instance test --yes-delete test
"$NEW/deploy/server/remove.sh" --instance test --yes-delete test --without-backup yes || die "removing test"
is "nothing of test is left" "" "$(ls -d /srv/erp-test /etc/erp/test /opt/erp/test /var/lib/erp-volumes/test.img /etc/postgresql/16/test /etc/systemd/system/*test* /etc/nginx/sites-*/erp-test.conf /etc/letsencrypt/live/erp-test-* /var/lib/erp-backup/test.* 2>/dev/null; getent passwd erp-test erp-test-db; grep erp-test /etc/fstab || true)"
healthy && smoke prod
log "two installations on one machine: $passed checks passed"
