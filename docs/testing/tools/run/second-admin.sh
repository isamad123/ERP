#!/usr/bin/env bash
# Makes danish the second tenant administrator, as the vendor's operator does it (nobody can approve the first sensitive role otherwise). seed.py calls it.
set -euo pipefail; CODE=${CODE:-sample}; S=${TEST_DIR:-/srv/erp-test}; R=$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd)
set -a; . $S/inst/state/migrator.env; set +a
dotnet $S/release/erp-1.0.0/migrator/Erp.Host.Migrator.dll tenant admin-grant --code $CODE --email danish@$CODE.test --reason "second administrator" --as admin@install.test --otp "$(python3 $R/build/release/test/platform_admin.py code --state $S/inst/admin.json)"
