#!/bin/bash
# hosts.sh <offset seconds>
S=${ERP_TEST_DIR:?set the working folder}; R=$S/rel/erp-1.0.0-test; ST=$S/inst/state; O=$1
for p in api worker; do kill $(cat $ST/$p.pid) 2>/dev/null; pkill -f "Erp.Host.${p^}.dll"; done; sleep 2
service postgresql stop >/dev/null; sleep 1
LIB=/usr/lib/x86_64-linux-gnu/faketime/libfaketime.so.1; FT=""; [ "$O" != 0 ] && FT="LD_PRELOAD=$LIB FAKETIME=+${O}s FAKETIME_DONT_FAKE_MONOTONIC=1"
su postgres -c "$FT /usr/lib/postgresql/16/bin/pg_ctl -D /var/lib/postgresql/16/main -o '-c config_file=/etc/postgresql/16/main/postgresql.conf' -l /tmp/pg.log start" >/dev/null; sleep 1
for h in api worker; do d="Erp.Host.${h^}.dll"; (cd $R/$h; setsid nohup env -i PATH=$PATH HOME=$ST LANG=C.UTF-8 $FT bash -c 'set -a; . "$1"; set +a; exec dotnet "$2"' x $ST/$h.env $d >> $ST/logs/$h.log 2>&1 & echo $! > $ST/$h.pid); done
echo $O > $S/offset
for i in $(seq 60); do curl -fs -o /dev/null http://127.0.0.1:5280/health && break; sleep 1; done; curl -s -D- -o /dev/null http://127.0.0.1:5280/health | grep -i ^date
