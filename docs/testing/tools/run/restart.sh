#!/usr/bin/env bash
# starts the already installed hosts again after the machine was restarted (nothing is installed or migrated)
S=${TEST_DIR:-/srv/erp-test}; H=$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd)/build/release/test; ST=$S/inst/state; REL=$S/release/erp-1.0.0
pg_isready -q || sudo service postgresql start
pgrep -f smtp_sink.py >/dev/null || (setsid nohup python3 $H/smtp_sink.py --port 6180 --out $S/inst/mails >/dev/null 2>&1 &)
pgrep -f scanner_stand_in.py >/dev/null || (setsid nohup python3 $H/upgrade/scanner_stand_in.py --port 3310 >$S/inst/scan.log 2>&1 &)
for h in api worker; do d=$( [ $h = api ] && echo Erp.Host.Api || echo Erp.Host.Worker ); pgrep -f "$d.dll" >/dev/null || (setsid nohup sudo -u erp env -i PATH=/usr/bin:/bin:/usr/local/bin HOME=/tmp bash -c "set -a; . $ST/$h.env; set +a; cd $REL/$h && exec $(readlink -f $(command -v dotnet)) $d.dll" >> $ST/logs/$h.log 2>&1 &); done
for i in $(seq 40); do curl -fs -m2 http://127.0.0.1:5180/health >/dev/null && { echo up; exit 0; }; sleep 1; done; echo down; tail -5 $ST/logs/api.log
