#!/usr/bin/env bash
# Puts a restored copy of ONE customer's database in service in place of the present one (slice S1.76d; docs/runbooks/tenant-backup-restore.md, "When a
# customer must go back to a backup"). Run it on the database server's operations host while the API and worker hosts are STOPPED.
#
#   ERP_PG_ADMIN_PASSWORD=... deploy/put-in-service.sh --code <customer code> --restored <database made by `tenant restore`> --pg-host <h> --pg-port <p> --pg-admin-user <u>
#
# The present database is not deleted: it is renamed to erp_out_<code>_<time> and stays until somebody drops it. The restored database takes over the name and
# the login rights of the present one, so no setting of the hosts changes. Everything the customer entered after the backup was taken is only in the
# database that was put aside. Exit code 0 = switched.
set -euo pipefail

CODE="" RESTORED="" PGH="" PGP="5432" PGU="postgres"
while [ $# -gt 0 ]; do
  case "$1" in
    --code) CODE="$2" ;; --restored) RESTORED="$2" ;; --pg-host) PGH="$2" ;; --pg-port) PGP="$2" ;; --pg-admin-user) PGU="$2" ;;
    *) echo "unknown option $1" >&2; exit 1 ;;
  esac
  shift 2
done
[ -n "$PGH" ] && [ -n "$CODE" ] && [ -n "$RESTORED" ] || { echo "see the usage in $0" >&2; exit 1; }
[[ "$CODE" =~ ^[a-z][a-z0-9]{1,29}$ ]] && [[ "$RESTORED" =~ ^[a-z][a-z0-9_]{0,62}$ ]] || { echo "--code or --restored is not a name this product makes" >&2; exit 1; }
export PGPASSWORD="${ERP_PG_ADMIN_PASSWORD:-}" PGCONNECT_TIMEOUT=15
PRESENT="erp_t_$CODE"
ASIDE="erp_out_${CODE}_$(date -u +%Y%m%d%H%M%S)"
admin() { psql -h "$PGH" -p "$PGP" -U "$PGU" -d postgres -v ON_ERROR_STOP=1 -qAt "$@"; }
for db in "$PRESENT" "$RESTORED"; do
  [ "$(admin -c "select count(*) from pg_database where datname = '$db'")" = 1 ] || { echo "there is no database $db on this server" >&2; exit 2; }
done
[ "$PRESENT" != "$RESTORED" ] || { echo "--restored is the database in service" >&2; exit 2; }
[ "$(admin -c "select a.datdba = b.datdba from pg_database a, pg_database b where a.datname = '$PRESENT' and b.datname = '$RESTORED'")" = t ] \
  || { echo "$RESTORED does not belong to customer $CODE (another owner)" >&2; exit 2; }
inside="$(admin -c "select count(*) from pg_stat_activity where datname in ('$PRESENT', '$RESTORED')")"
[ "$inside" = 0 ] || { echo "$inside connection(s) are still open to $PRESENT or $RESTORED: stop the API and worker hosts first" >&2; exit 3; }
# Rights and names in one transaction: the same logins may connect as before, or nothing changes.
admin <<SQL
begin;
do \$\$
declare r record;
begin
  execute format('revoke all on database %I from public', '$RESTORED');
  for r in select g.rolname, a.privilege_type from pg_database d, aclexplode(d.datacl) a join pg_roles g on g.oid = a.grantee
           where d.datname = '$PRESENT' and a.grantee <> d.datdba loop
    execute format('grant %s on database %I to %I', r.privilege_type, '$RESTORED', r.rolname);
  end loop;
end \$\$;
alter database "$PRESENT" rename to "$ASIDE";
alter database "$RESTORED" rename to "$PRESENT";
commit;
SQL
echo "$CODE: $RESTORED is in service as $PRESENT; the database it replaces is kept as $ASIDE"
echo "start the hosts; then decide with the customer what was entered after the backup and must be entered again (it is in $ASIDE)"
