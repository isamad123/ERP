set -euo pipefail
S=${ERP_TEST_DIR:?set the working folder}; R=$S/rel/erp-1.0.0-test; T=/home/user/ERP/build/release/test; W=$S/inst; STATE=$W/state
M() { (set -a; . $STATE/migrator.env; set +a; dotnet $R/migrator/Erp.Host.Migrator.dll "$@"); }
python3 - <<P
import json
p=json.load(open('$W/payload.json')); c=p['claims']
c['features']+=[f for f in ('hrm.tasks','hrm.relations','hrm.recruitment','hrm.field_trails') if f not in c['features']]
c['addons']=['mobile.apps','iam.sod']
json.dump(p,open('$W/payload.json','w'),indent=1)
P
M entitlement sign --payload $W/payload.json --key-id ent-test-1 --private-key $W/keys/ent-private.pem --out $W/ent.json
sleep 31
M tenant provision --code sample --name "Sample Textiles" --host sample.install.test --region pk-1 --country PK --currency PKR --size-profile sme --cluster main --legal-name "Sample Textiles (Private) Limited" --admin-email tariq@sample.test --admin-name "Tariq Mehmood" --entitlement $W/ent.json --packs country-pk --as prov@install.test --otp "$(python3 $T/platform_admin.py code --state $W/prov.json)" > $W/provision.log 2>&1 || true
grep -v token= $W/provision.log | tail -15
