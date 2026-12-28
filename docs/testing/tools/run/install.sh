#!/usr/bin/env bash
# Installs the release package on this machine (saas profile) for looking at the product; leaves mail sink, scanner stand-in, API and worker running.
#   TEST_DIR=/srv/erp-test install.sh        first: build/release/package.sh --version 1.0.0 --out $TEST_DIR/release
# TEST_DIR must not lie under a folder other users may not enter (/root, a session scratchpad): the hosts run as the user "erp".
set -euo pipefail
mkdir -p ${TEST_DIR:-/srv/erp-test}; [ -f ${TEST_DIR:-/srv/erp-test}/password ] || { (umask 077; echo "Test-$(openssl rand -hex 8)-Aa!" > ${TEST_DIR:-/srv/erp-test}/password); }
S=${TEST_DIR:-/srv/erp-test}; R=$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd); HERE=$R/build/release/test; RELEASE=$S/release/erp-1.0.0
WORK=$S/inst; STATE=$WORK/state; P=5180; SM=6180; SC=3310
PW=$(cat $S/password); M=(dotnet "$RELEASE/migrator/Erp.Host.Migrator.dll")
mkdir -p $WORK/keys $WORK/mails; chmod 755 $WORK
pgrep -f smtp_sink.py >/dev/null || (setsid nohup python3 $HERE/smtp_sink.py --port $SM --out $WORK/mails >/dev/null 2>&1 &)
pgrep -f scanner_stand_in.py >/dev/null || (setsid nohup python3 $HERE/upgrade/scanner_stand_in.py --port $SC >$WORK/scan.log 2>&1 &)
[ -f $WORK/keys/ent-private.pem ] || { openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out $WORK/keys/ent-private.pem; openssl ec -in $WORK/keys/ent-private.pem -pubout -out $WORK/keys/ent-public.pem; }
ENV=$WORK/erp.env
sed -e "s|^ERP_PG_HOST=.*|ERP_PG_HOST=127.0.0.1|" -e "s|^ERP_PG_ADMIN_PASSWORD=.*|ERP_PG_ADMIN_PASSWORD=postgres|" -e "s|^ERP_STATE=.*|ERP_STATE=$STATE|" \
 -e "s|^ERP_SECRETS_FILE=.*|ERP_SECRETS_FILE=$STATE/secrets/secret-store.json|" -e "s|^ERP_FILES_ROOT=.*|ERP_FILES_ROOT=$STATE/files|" \
 -e "s|^ERP_CONSOLE_HOST=.*|ERP_CONSOLE_HOST=console.localhost|" -e "s|^ERP_PLATFORM_ADMIN_EMAIL=.*|ERP_PLATFORM_ADMIN_EMAIL=admin@install.test|" \
 -e "s|^ERP_ENTITLEMENT_KEY_ID=.*|ERP_ENTITLEMENT_KEY_ID=ent-test-1|" -e "s|^ERP_ENTITLEMENT_PUBLIC_KEY=.*|ERP_ENTITLEMENT_PUBLIC_KEY=$WORK/keys/ent-public.pem|" \
 -e "s|^ERP_API_URLS=.*|ERP_API_URLS=http://127.0.0.1:$P|" -e "s|^ERP_SMTP_HOST=.*|ERP_SMTP_HOST=127.0.0.1|" -e "s|^ERP_SMTP_PORT=.*|ERP_SMTP_PORT=$SM|" -e "s|^ERP_SMTP_SECURITY=.*|ERP_SMTP_SECURITY=none|" \
 -e "s|^ERP_MAIL_FROM=.*|ERP_MAIL_FROM=no-reply@install.test|" "$RELEASE/deploy/profiles/saas.env.example" > $ENV.new
[ -f $ENV ] || mv $ENV.new $ENV; chmod 600 $ENV
"$RELEASE/deploy/install.sh" --profile saas --env $ENV --generate-keys yes --start yes
set -a; . $STATE/migrator.env; set +a
if [ ! -f $WORK/admin.json ]; then
 T="$("${M[@]}" platform admin-link --email admin@install.test --host console.localhost | grep -o 'token=[^ ]*' | cut -d= -f2)"; T="$(python3 -c 'import sys,urllib.parse;print(urllib.parse.unquote(sys.argv[1]))' "$T")"
 python3 $HERE/platform_admin.py activate --url http://127.0.0.1:$P --host console.localhost --token="$T" --password "$PW" --state $WORK/admin.json
 python3 $HERE/platform_admin.py invite --url http://127.0.0.1:$P --host console.localhost --state $WORK/admin.json --email prov@install.test --role provisioning; sleep 3
 T="$(python3 $HERE/platform_admin.py link --mails $WORK/mails --to prov@install.test)"
 python3 $HERE/platform_admin.py activate --url http://127.0.0.1:$P --host console.localhost --token="$T" --password "$PW" --state $WORK/prov.json
fi
