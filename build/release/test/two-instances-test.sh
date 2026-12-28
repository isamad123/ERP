#!/usr/bin/env bash
# Two installations on one Ubuntu 24.04 machine (CR-229, R-3217; docs/runbooks/single-server-ubuntu.md). Run as root on a machine that may be thrown away, by the release workflow or by hand:
#
#   sudo build/release/test/two-instances-test.sh --archive erp-<version>-onprem.tar.gz [--machine-ready yes] [--volume-gb 12]
#
# Follows the runbook with the scripts of the package: the machine, a place for "prod" and one for "test", both installations, a customer with the SAME code in each. Then it checks that they
# share nothing and cannot reach each other, that "test" can use up neither the memory nor the disk of "prod", the proxy, backup, trial restore, an upgrade of "test" while "prod" is asked twice a
# second, and that "test" can be lost and built again from its backup. "test" starts with a release that lacks the newest database script, so its upgrade really changes its databases.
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
SINK=""; PROBE=""
trap '[ -z "$SINK" ] || kill "$SINK" 2>/dev/null; [ -z "$PROBE" ] || kill "$PROBE" 2>/dev/null; true' EXIT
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

log "4. the settings a person fills in"
SMTP=2525; mkdir -p "$WORK/mails"; python3 "$HERE/smtp_sink.py" --port $SMTP --out "$WORK/mails" & SINK=$!
for i in prod test; do
  openssl ecparam -name prime256v1 -genkey -noout 2>/dev/null | openssl pkcs8 -topk8 -nocrypt -out "$WORK/ent-$i.pem"
  openssl ec -in "$WORK/ent-$i.pem" -pubout -out "/etc/erp/$i/ent-public.pem" 2>/dev/null
  sed -i -e "s|^ERP_REGION=.*|ERP_REGION=pk-1|" -e "s|^ERP_CONSOLE_HOST=.*|ERP_CONSOLE_HOST=console-$i.two.test|" -e "s|^ERP_AUTH_ISSUER=.*|ERP_AUTH_ISSUER=https://$i.two.test|" \
    -e "s|^ERP_PLATFORM_ADMIN_EMAIL=.*|ERP_PLATFORM_ADMIN_EMAIL=admin@$i.two.test|" -e "s|^ERP_SMTP_HOST=.*|ERP_SMTP_HOST=127.0.0.1|" -e "s|^ERP_SMTP_PORT=.*|ERP_SMTP_PORT=$SMTP|" \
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
wrong "the name of prod" "the service user is erp-prod" "s|^ERP_INSTANCE=.*|ERP_INSTANCE=prod\nERP_SERVICE_USER=erp-test|"
for key in ERP_SECRETS_KEY ERP_BACKUP_KEY; do wrong "the key $key of prod" "the key $key" "/^$key=/d; \$a $key=$(env_of prod $key)"; done
chmod o+w /opt/erp/test; wrong "programs that others can change" "can be changed by somebody else" ""; chmod o-w /opt/erp/test
[ ! -e /srv/erp-test/state ] && ok "a refused install leaves nothing behind" || die "a refused install made a folder"
install test; customer test; smoke test; smoke prod
wrong "another name on the folders of test" "the folder" "s|^ERP_INSTANCE=.*|ERP_INSTANCE=third|"

log "6. nothing is shared"
sort -u > "$WORK/all" < <(for i in prod test; do for v in ERP_PG_ADMIN_PASSWORD ERP_SECRETS_KEY ERP_BACKUP_KEY ERP_CP_OWNER_PASSWORD ERP_CP_API_PASSWORD ERP_CP_WORKER_PASSWORD ERP_CP_CONSOLE_PASSWORD; do env_of $i $v; echo; done; done)
is "fourteen keys and passwords, all different" 14 "$(grep -c . "$WORK/all")"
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
is "the service user can change nothing in /etc or among the programs" "" "$(runuser -u erp-test -- find /etc /opt /usr/lib/systemd -writable ! -type l 2>/dev/null | head -3 || true)"
is "no settings file stands in a folder of the service user" "" "$(find /srv/erp-test/state -name '*.env' | head -3)"
# Links planted by a service user that was taken over: an operator program run by root must not follow them out of the installation.
goal="$(sha256sum < /srv/erp-prod/state/secrets/secret-store.json)"; dir=/srv/erp-test/state/secrets
runuser -u erp-test -- ln -s /srv/erp-prod/state/secrets/secret-store.json $dir/secret-store.json.tmp
ERP_MAIL_PASSWORD=planted "$NEW/deploy/server/migrator.sh" test mail relay-password > "$WORK/planted" 2>&1 && die "the operator program followed a planted link" || true
is "a planted link does not lead root into the secret store of prod" "$goal" "$(sha256sum < /srv/erp-prod/state/secrets/secret-store.json)"
rm $dir/secret-store.json.tmp; ERP_MAIL_PASSWORD=stored "$NEW/deploy/server/migrator.sh" test mail relay-password > /dev/null; is "the operator program works, and the secret store stays the service user's" erp-test "$(stat -c %U $dir/secret-store.json)"
pid="$(systemctl show -p MainPID --value erp-api-test)"
for name in ERP_PG_ADMIN_PASSWORD ERP_CP_OWNER_PASSWORD ERP_SMTP_PASSWORD; do [ "$(tr '\0' '\n' < "/proc/$pid/environ" | grep -c "^$name=")" = 0 ] || die "the running API of test holds $name"; done
ok "the running API holds no password of an administrator"

log "7. the browser prints inside the limits of the service, with its own sandbox"
if command -v google-chrome-stable > /dev/null; then
  echo '<p>print test</p>' > /srv/erp-test/state/print.html; chown erp-test /srv/erp-test/state/print.html
  props=(); while IFS= read -r p; do props+=(-p "$p"); done < <(sed -n '/^\[Service\]/,$p' /etc/systemd/system/erp-api-test.service.d/10-instance.conf | grep -E '^(Protect|Private|Restrict|UMask|Limit|ReadWritePaths)')
  if systemd-run -q --wait --pipe --collect --slice=erp_test.slice -p User=erp-test -p NoNewPrivileges=true -p PrivateTmp=true "${props[@]}" \
    google-chrome-stable --headless --disable-gpu --disable-dev-shm-usage --user-data-dir=/tmp/print --print-to-pdf=/srv/erp-test/state/print.pdf file:///srv/erp-test/state/print.html > "$WORK/print" 2>&1 \
    && head -c 5 /srv/erp-test/state/print.pdf | grep -q '%PDF-'; then ok "a PDF was printed"; else tail -5 "$WORK/print" >&2; die "no PDF: the browser does not work in the service"; fi
  rm -f /srv/erp-test/state/print.*
else die "Google Chrome is missing"; fi

log "8. test cannot use up the machine"
healthy() { curl -fsS -m 5 -o /dev/null "http://127.0.0.1:${API[prod]}/health"; }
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

log "9. the proxy"
for i in prod test; do for kind in app console; do
  name="$i.two.test"; [ $kind = app ] || name="console-$i.two.test"
  openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 30 -subj "/CN=$name" -addext "subjectAltName=DNS:$name" -keyout "$WORK/$i-$kind.key" -out "$WORK/$i-$kind.crt" 2>/dev/null
done; done
"$NEW/deploy/server/proxy.sh" --instance prod --customers prod.two.test --console-allow none > "$WORK/proxy"; grep -q "certbot certonly .*--cert-name erp-prod-console -d console-prod.two.test" "$WORK/proxy" && ok "without a certificate it says how to get one" || die "proxy without a certificate"
"$NEW/deploy/server/proxy.sh" --instance prod --customers prod.two.test,second.two.test --console-allow none --app-cert "$WORK/prod-app.crt" --app-key "$WORK/prod-app.key" > "$WORK/proxy"
grep -q "no certificate yet for second.two.test" "$WORK/proxy" && ok "a further customer's name asks for a wider certificate" || die "a name without a certificate went unnoticed"
is "plain http is sent on to https" 301 "$(curl -s -o /dev/null -w '%{http_code}' -H 'Host: prod.two.test' http://127.0.0.1/)"
address="$(ip -4 route get 192.0.2.1 2>/dev/null | grep -o 'src [0-9.]*' | cut -d' ' -f2)"; address="${address:-$(hostname -I | tr ' ' '\n' | grep -m1 '\.')}"
for i in prod test; do "$NEW/deploy/server/proxy.sh" --instance $i --customers $i.two.test --console-allow none --app-cert "$WORK/$i-app.crt" --app-key "$WORK/$i-app.key" --console-cert "$WORK/$i-console.crt" --console-key "$WORK/$i-console.key" > /dev/null; done
web() { local host="$1" at="$2" cert="$3" path="$4"; shift 4; curl -s --cacert "$cert" --resolve "$host:443:$at" "$@" "https://$host$path"; }
for i in prod test; do
  is "$i: the customer's page over https" 200 "$(web $i.two.test "$address" "$WORK/$i-app.crt" / -o /dev/null -w '%{http_code}')"
  is "$i: strict https" "max-age=31536000" "$(web $i.two.test "$address" "$WORK/$i-app.crt" / -o /dev/null -D - | tr -d '\r' | awk -F': ' 'tolower($1) == "strict-transport-security" {print $2}')"
  is "$i: the console is shut to the outside" 403 "$(web console-$i.two.test "$address" "$WORK/$i-console.crt" /platform.html -o /dev/null -w '%{http_code}')"
  is "$i: the console opens through the tunnel" 200 "$(web console-$i.two.test 127.0.0.1 "$WORK/$i-console.crt" /platform.html -o /dev/null -w '%{http_code}')"
done
is "an unknown name gets no certificate" 000 "$(curl -sk -o /dev/null -w '%{http_code}' --resolve "nobody.two.test:443:$address" https://nobody.two.test/ || true)"
web prod.two.test "$address" "$WORK/prod-app.crt" /api/iam/auth/sign-in -o /dev/null -H 'X-Forwarded-For: 198.51.100.99' -H 'Content-Type: application/json' -d '{"login":"nobody-here","password":"wrong"}'
seen="$(psql -h /run/erp-prod-db -p 5432 -U postgres -d erp_t_acme -qAtXc "select string_agg(distinct host(ip_address), ',') from iam.login_attempts" 2>&1)"
is "the product sees the caller's address, not one the caller made up" "$address" "$seen"
web prod.two.test "$address" "$WORK/prod-app.crt" "/activate?token=never-in-a-log" -o /dev/null; web prod.two.test "$address" "$WORK/prod-app.crt" /report -o /dev/null; web prod.two.test "$address" "$WORK/prod-app.crt" /api/public/relations/page -o /dev/null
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

psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qc 'create database "../../planted"'
refused "a database name that leads to another folder stops the backup" "a name this product does not make" "$NEW/deploy/server/backup.sh" --instance test
[ ! -e /srv/planted.dump ] && [ ! -e /srv/erp-test/planted.dump ] || die "the name was followed"
psql -h /run/erp-test-db -p 5433 -U postgres -d postgres -qc 'drop database "../../planted"'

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
systemctl stop erp-api-test erp-worker-test; cp -a /etc/erp/test "$WORK/vault"
pg_dropcluster --stop 16 test; umount /srv/erp-test; rm -rf /etc/erp/test /etc/postgresql/16/test /var/lib/erp-volumes/test.img /etc/systemd/system/erp-*-test.service*; sed -i '/erp-test/d' /etc/fstab; systemctl daemon-reload
cp -a "$WORK/vault" /etc/erp/test
"$NEW/deploy/server/instance.sh" --instance test --size test --pg-port 5433 --api-port 5180 --volume-gb "$VOLUME" > /dev/null
"${REL[test]}/deploy/server/restore.sh" --instance test --rebuild yes; install test; smoke test
is "the files are back, and belong to the service user" "a file of test" "$(runuser -u erp-test -- cat /srv/erp-test/state/files/tenants/acme/files/kept)"
is "the people of the customer are back" "$rows" "$(psql -h /run/erp-test-db -p 5433 -U postgres -d erp_t_acme -qAtXc "select count(*) from iam.users")"
python3 "$HERE/platform_admin.py" signin --url "http://127.0.0.1:5180" --host console-test.two.test --email prov@test.two.test --password "Two-Prov-2026!" --state "$WORK/prov-test.json" > /dev/null && ok "a person signs in with the password and authenticator of before" || die "sign-in after the rebuild"

log "13. the daily check"
kill -0 "$SINK"; "$NEW/deploy/server/check.sh" --mail prod || true
grep -lq "thing(s) to look at\|everything in order" "$WORK"/mails/*.eml && ok "its e-mail arrived" || die "no e-mail of the check"
for i in prod test; do "$NEW/deploy/server/backup.sh" --instance $i --schedule 21:30 > /dev/null; done; "$NEW/deploy/server/check.sh" --schedule 04:30 --mail prod > /dev/null
systemctl start erp-backup-prod.service && ok "the daily backup runs as systemd starts it" || { journalctl -n 20 --no-pager -u erp-backup-prod >&2; die "the daily backup"; }

log "14. test is switched off and on"
systemctl disable -q --now erp-api-test erp-worker-test postgresql@16-test erp-backup-test.timer; systemctl daemon-reload
is "nothing of test starts again by itself" "disabled disabled disabled" "$(systemctl is-enabled erp-api-test erp-worker-test postgresql@16-test | paste -sd' ')"
[[ "$("$NEW/deploy/server/check.sh" || true)" == *"test is switched off on purpose"* ]] && ok "the daily check knows it" || die "the daily check of a switched-off test"
healthy && ok "prod answers" || die "prod does not answer"
systemctl enable -q --now postgresql@16-test erp-api-test erp-worker-test erp-backup-test.timer; smoke test

log "memory now (idle, one customer each)"
for i in prod test; do for unit in postgresql@16-$i erp-api-$i erp-worker-$i; do echo "  $unit: $(( $(systemctl show -p MemoryCurrent --value $unit | grep -E '^[0-9]+$' || echo 0) / 1048576 )) MB"; done; done
log "two installations on one machine: $passed checks passed"
