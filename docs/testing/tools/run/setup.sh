#!/usr/bin/env bash
# test installation: SaaS profile, customer "sample"
set -euo pipefail
S=${ERP_TEST_DIR:?set the working folder}; R=$S/rel/erp-1.0.0-test; T=/home/user/ERP/build/release/test; W=$S/inst; mkdir -p $W/keys $W/mails
P=5280; URL=http://127.0.0.1:$P; CONSOLE=console.install.test; HOST=sample.install.test; STATE=$W/state
for k in ent pack; do openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out $W/keys/$k-private.pem; openssl ec -in $W/keys/$k-private.pem -pubout -out $W/keys/$k-public.pem 2>/dev/null; done
(setsid nohup python3 $T/smtp_sink.py --port 6280 --out $W/mails >$W/smtp.log 2>&1 &)
(setsid nohup python3 $T/upgrade/scanner_stand_in.py --port 7280 >$W/scan.log 2>&1 &)
sed -e "s|^ERP_PG_HOST=.*|ERP_PG_HOST=127.0.0.1|" -e "s|^ERP_PG_PORT=.*|ERP_PG_PORT=5432|" -e "s|^ERP_PG_ADMIN_USER=.*|ERP_PG_ADMIN_USER=postgres|" -e "s|^ERP_PG_ADMIN_PASSWORD=.*|ERP_PG_ADMIN_PASSWORD=postgres|" -e "s|^ERP_STATE=.*|ERP_STATE=$STATE|" -e "s|^ERP_SECRETS_FILE=.*|ERP_SECRETS_FILE=$STATE/secrets/secret-store.json|" -e "s|^ERP_FILES_ROOT=.*|ERP_FILES_ROOT=$STATE/files|" -e "s|^ERP_CONSOLE_HOST=.*|ERP_CONSOLE_HOST=$CONSOLE|" -e "s|^ERP_PLATFORM_ADMIN_EMAIL=.*|ERP_PLATFORM_ADMIN_EMAIL=admin@install.test|" -e "s|^ERP_ENTITLEMENT_KEY_ID=.*|ERP_ENTITLEMENT_KEY_ID=ent-test-1|" -e "s|^ERP_ENTITLEMENT_PUBLIC_KEY=.*|ERP_ENTITLEMENT_PUBLIC_KEY=$W/keys/ent-public.pem|" -e "s|^ERP_PACK_KEY_ID=.*|ERP_PACK_KEY_ID=pack-test-1|" -e "s|^ERP_PACK_PUBLIC_KEY=.*|ERP_PACK_PUBLIC_KEY=$W/keys/pack-public.pem|" -e "s|^ERP_API_URLS=.*|ERP_API_URLS=$URL|" -e "s|^ERP_REGION=.*|ERP_REGION=pk-1|" -e "s|^ERP_SMTP_HOST=.*|ERP_SMTP_HOST=127.0.0.1|" -e "s|^ERP_SMTP_PORT=.*|ERP_SMTP_PORT=6280|" -e "s|^ERP_SMTP_SECURITY=.*|ERP_SMTP_SECURITY=none|" -e "s|^ERP_MAIL_FROM=.*|ERP_MAIL_FROM=no-reply@install.test|" -e "s|^ERP_SCAN_HOST=.*|ERP_SCAN_HOST=127.0.0.1|" -e "s|^ERP_SCAN_PORT=.*|ERP_SCAN_PORT=7280|" $R/deploy/profiles/saas.env.example > $W/erp.env
echo "ERP_PDF_NO_SANDBOX=true" >> $W/erp.env; echo "ERP_SERVICE_USER=root" >> $W/erp.env; chmod 600 $W/erp.env
sed -i '/^ERP_SERVICE_USER=erp/d' $W/erp.env
$R/deploy/install.sh --profile saas --env $W/erp.env --generate-keys yes --start yes > $W/install.log 2>&1 || { tail -20 $W/install.log; exit 1; }
M() { (set -a; . $STATE/migrator.env; set +a; dotnet $R/migrator/Erp.Host.Migrator.dll "$@"); }
person() { python3 $T/platform_admin.py "$@"; }
LINK=$(M platform admin-link --email admin@install.test --host $CONSOLE | grep -o 'token=[^ ]*' | cut -d= -f2); TOKEN=$(python3 -c 'import sys,urllib.parse;print(urllib.parse.unquote(sys.argv[1]))' "$LINK")
person activate --url $URL --host $CONSOLE --token="$TOKEN" --password "Install-Test-2026!" --state $W/admin.json >/dev/null
person invite --url $URL --host $CONSOLE --state $W/admin.json --email prov@install.test --role provisioning >/dev/null
person activate --url $URL --host $CONSOLE --token="$(person link --mails $W/mails --to prov@install.test)" --password "Install-prov-2026!" --state $W/prov.json >/dev/null
otp() { person code --state $W/prov.json; }
cp -r /home/user/ERP/packs/country-pk $W/pack
M pack build --folder $W/pack --out $W/pack.zip; M pack sign --pack $W/pack.zip --key-id pack-test-1 --private-key $W/keys/pack-private.pem --out $W/pack-signed.zip; M pack publish --file $W/pack-signed.zip --as prov@install.test --otp "$(otp)"
M entitlement draft --edition enterprise --tenant sample --out $W/payload.json || M entitlement draft --edition business --tenant sample --out $W/payload.json
cat $W/payload.json
