#!/usr/bin/env bash
# Makes one invented customer in the installation of install.sh:  CODE=sample tenant.sh   (then: CODE=sample python3 seed.py)
# The "enterprise" draft leaves several features out; they are added here so that every chapter can be seen.
set -euo pipefail; CODE=${CODE:-sample}
S=${TEST_DIR:-/srv/erp-test}; R=$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd); HERE=$R/build/release/test; RELEASE=$S/release/erp-1.0.0
WORK=$S/inst; STATE=$WORK/state; P=5180; SM=6180; SC=3310
PW=$(cat $S/password); M=(dotnet "$RELEASE/migrator/Erp.Host.Migrator.dll")
set -a; . $STATE/migrator.env; set +a
"${M[@]}" entitlement draft --edition enterprise --tenant $CODE --out $WORK/payload.json
python3 - $WORK/payload.json <<'PY'
import json,sys
p=json.load(open(sys.argv[1]));c=p['claims']
f=c.get('features');want=["platform.base","hrm.core","hrm.payroll","hrm.recruitment","hrm.performance","hrm.learning","hrm.tasks","hrm.relations","hrm.field_trails"]
if isinstance(f,list): c['features']=sorted(set(f)|set(want))
a=c.get('addons') or []
c['addons']=sorted(set(a)|{"mobile.apps","iam.sod"})
json.dump(p,open(sys.argv[1],'w'),indent=1)
PY
"${M[@]}" entitlement sign --payload $WORK/payload.json --key-id ent-test-1 --private-key $WORK/keys/ent-private.pem --out $WORK/entitlement.json
"${M[@]}" tenant provision --code $CODE --name "Sample Textiles" --host $CODE.localhost --region pk-1 --country PK --currency PKR --size-profile sme --cluster main --legal-name "Sample Textiles (Private) Limited" \
 --admin-email tariq@$CODE.test --admin-name "Tariq (administrator)" --entitlement $WORK/entitlement.json --as prov@install.test --otp "$(python3 $HERE/platform_admin.py code --state $WORK/prov.json)" > $WORK/provision-$CODE.log 2>&1 || { cat $WORK/provision-$CODE.log; exit 3; }
echo "$CODE is made; now: CODE=$CODE python3 seed.py"
