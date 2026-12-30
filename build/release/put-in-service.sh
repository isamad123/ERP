#!/usr/bin/env bash
# Puts a restored copy of ONE customer's database in service in place of the present one (slice S1.76d; docs/runbooks/tenant-backup-restore.md, "When a
# customer must go back to a backup"). Run it from the operations host while the API and worker hosts are STOPPED.
#
#   ERP_PG_ADMIN_PASSWORD=... deploy/put-in-service.sh --code <customer code> --restored <database made by `tenant restore`> --pg-host <h> --pg-port <p> --pg-admin-user <u>
#       [--maintenance yes]                            leave the customer closed (503) after the switch: when the hosts that start next are of a NEWER release than the
#                                                      backup, `migrate --tenant <code>` or a fleet run must upgrade the copy first and then opens it
#       [--cp-database erp_control_plane] [--cp-host <h> --cp-port <p> --cp-admin-user <u>, password ERP_CP_ADMIN_PASSWORD]   when the control database is elsewhere
#
# --pg-host and --pg-port are the customer's database server as the control database knows it (cp.db_clusters); anything else is refused.
# What it does, in this order: the copy gets the login rights of the database in service and the name erp_rb_<code>_<time> (the name a fleet rollback uses, so
# nobody takes it for a drill copy); then, in one transaction in the control database, the customer's row is pointed at it, a maintenance left by a failed
# upgrade is ended (unless --maintenance yes), the scripts the copy really ran are recorded (so the next upgrade takes this customer), an open failure of a
# fleet run is marked rolled back, and an audit entry is written. The replaced database is not touched, renamed or deleted: it stays until somebody drops it.
# Everything the customer entered after the backup is only there. Exit code 0 = switched; 1, 2 or 3 = the customer is
# where it was; 4 = the connection was lost and nobody could be asked: the message says how to find out.
set -euo pipefail

CODE="" RESTORED="" PGH="" PGP="" PGU="postgres" CLOSED="no" CPH="" CPP="" CPU="" CPD="erp_control_plane"
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || { echo "$1 needs a value" >&2; exit 1; }
  case "$1" in
    --code) CODE="$2" ;; --restored) RESTORED="$2" ;; --pg-host) PGH="$2" ;; --pg-port) PGP="$2" ;; --pg-admin-user) PGU="$2" ;; --maintenance) CLOSED="$2" ;;
    --cp-host) CPH="$2" ;; --cp-port) CPP="$2" ;; --cp-admin-user) CPU="$2" ;; --cp-database) CPD="$2" ;;
    *) echo "unknown option $1" >&2; exit 1 ;;
  esac
  shift 2
done
[ -n "$PGH" ] && [ -n "$CODE" ] && [ -n "$RESTORED" ] || { echo "see the usage in $0" >&2; exit 1; }
[[ "$CODE" =~ ^[a-z][a-z0-9]{1,29}$ ]] && [[ "$RESTORED" =~ ^[a-z][a-z0-9_]{0,62}$ ]] && [[ "$CPD" =~ ^[a-z_][a-z0-9_]{0,62}$ ]] \
  || { echo "--code, --restored or --cp-database is not a name this product makes" >&2; exit 1; }
# With several installations on the machine the usual port is one of them, perhaps not the one that is meant (CR-229).
if [ -z "$PGP" ]; then
  shopt -s nullglob; units=(/etc/systemd/system/erp-api-*.service); shopt -u nullglob
  [ "${#units[@]}" = 0 ] || { echo "this machine carries installations with names: --pg-port says which one is meant (ERP_PG_PORT in /etc/erp/<name>/erp.env); nothing was changed" >&2; exit 1; }
  PGP=5432
fi
[[ "$PGP" =~ ^[0-9]{1,5}$ ]] || { echo "--pg-port is a number" >&2; exit 1; }
case "$CLOSED" in yes) STATUS=maintenance ;; no) STATUS=ready ;; *) echo "--maintenance is yes or no" >&2; exit 1 ;; esac
export PGCONNECT_TIMEOUT=15
ADMIN_PW="${ERP_PG_ADMIN_PASSWORD:-}"
server() { local db="$1"; shift; PGPASSWORD="$ADMIN_PW" psql -h "$PGH" -p "$PGP" -U "$PGU" -d "$db" -v ON_ERROR_STOP=1 -qAt "$@"; }
control() { PGPASSWORD="${ERP_CP_ADMIN_PASSWORD:-$ADMIN_PW}" psql -h "${CPH:-$PGH}" -p "${CPP:-$PGP}" -U "${CPU:-$PGU}" -d "$CPD" -v ON_ERROR_STOP=1 -qAt "$@"; }
refuse() { echo "$CODE: $*; nothing was changed" >&2; exit 2; }

# 1. What the control database says about the customer: that, and never a name we expect, is what the hosts serve.
known="$(control -F ' ' -c "select d.id, d.database_name, d.status, c.host, c.port from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production'
  join cp.db_clusters c on c.id = d.db_cluster_id where t.code = '$CODE'")"
[ -n "$known" ] || refuse "the control database $CPD knows no such customer"
read -r DATABASE_ID PRESENT WAS CLUSTER_HOST CLUSTER_PORT <<< "$known"
[ "$CLUSTER_HOST" = "$PGH" ] && [ "$CLUSTER_PORT" = "$PGP" ] || refuse "this customer's databases are on the server $CLUSTER_HOST:$CLUSTER_PORT (cp.db_clusters), not on $PGH:$PGP"
case "$WAS" in ready|maintenance|migrating) ;; *) refuse "its database is '$WAS'" ;; esac
[ "$(control -c "select count(*) from information_schema.columns where table_schema = 'cp' and table_name = 'tenant_module_versions' and column_name = 'files_digest'")" = 1 ] \
  || refuse "the control database is older than this script: use the script of the release that upgraded it"
[ "$(control -c "select count(*) from cp.fleet_run_tenants where tenant_database_id = '$DATABASE_ID' and (status = 'running' or resolution = 'rolling_back')")" = 0 ] \
  || refuse "a fleet run is working on it"

# 2. The two databases on that server.
[ "$PRESENT" != "$RESTORED" ] || refuse "--restored is the database in service"
for db in "$PRESENT" "$RESTORED"; do
  [ "$(server postgres -c "select count(*) from pg_database where datname = '$db'")" = 1 ] || refuse "there is no database $db on this server"
done
[ "$(server postgres -c "select a.datdba = b.datdba from pg_database a, pg_database b where a.datname = '$PRESENT' and b.datname = '$RESTORED'")" = t ] \
  || refuse "$RESTORED does not belong to this customer (another owner)"
# Only people and hosts count: PostgreSQL's own cleaning processes come and go and are no reason to wait.
inside="$(server postgres -c "select count(*) from pg_stat_activity where datname in ('$PRESENT', '$RESTORED') and backend_type = 'client backend'")"
[ "$inside" = 0 ] || { echo "$inside connection(s) are still open to $PRESENT or $RESTORED: stop the API and worker hosts first; nothing was changed" >&2; exit 3; }
# The scripts the copy ran, per module: the highest version, how many, and the checksum of their sorted names (the product's own rule, ModuleFiles.cs). Read with the rights of the customer's
# owner login, never with the administrator's (R-3771): by a login made for this one question.
OWNER="$(server postgres -c "select r.rolname from pg_database d join pg_roles r on r.oid = d.datdba where d.datname = '$RESTORED' and not r.rolsuper")"
[[ "$OWNER" =~ ^[a-z_][a-z0-9_]*$ ]] || refuse "$RESTORED belongs to no customer"
GUEST="erp_guest_$(openssl rand -hex 6)"; export GUEST_PASSWORD; GUEST_PASSWORD="$(openssl rand -hex 32)"
trap 'server postgres -c "drop role if exists \"$GUEST\"" > /dev/null 2>&1 || echo "the login $GUEST of this run could not be removed: drop role \"$GUEST\"" >&2' EXIT
server postgres > /dev/null <<SQL
\getenv password GUEST_PASSWORD
create role "$GUEST" login noinherit password :'password' valid until 'tomorrow';
grant "$OWNER" to "$GUEST" with inherit true, set true, admin false;
SQL
VERSIONS="$(PGPASSWORD="$GUEST_PASSWORD" psql -h "$PGH" -p "$PGP" -U "$GUEST" -d "$RESTORED" -v ON_ERROR_STOP=1 -qAt -c "select coalesce(json_agg(json_build_object('m', module_id, 'v', v, 'n', n, 'd', d))::text, '') from (
  select module_id, max(version collate \"C\") v, count(*) n, encode(sha256(convert_to(string_agg(script_name, E'\n' order by script_name collate \"C\"), 'UTF8')), 'hex') d
  from (select module_id, script_name, max(version collate \"C\") as version from meta.schema_history group by 1, 2) f group by 1) x")" || refuse "$RESTORED could not be read"
[[ "$VERSIONS" == \[* ]] || refuse "$RESTORED holds no customer database (no list of scripts)"

# 3. The copy: rights and name in one transaction. Until step 4 nothing points at it.
while :; do
  IN_SERVICE="erp_rb_${CODE}_$(date -u +%Y%m%d%H%M%S)"
  taken="$(server postgres -c "select count(*) from pg_database where datname = '$IN_SERVICE'")"
  [ "$taken" != 0 ] || break
  sleep 1 # two runs within one second
done
server postgres > /dev/null <<SQL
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
alter database "$RESTORED" rename to "$IN_SERVICE";
commit;
SQL

# 4. The control database: all of it or nothing.
if ! control -v versions="$VERSIONS" > /dev/null <<SQL
begin;
select set_config('erp.versions', :'versions', true);
do \$\$
declare
  moment timestamptz := now();
  entry uuid := gen_random_uuid();
begin
  update cp.tenant_databases set database_name = '$IN_SERVICE', status = '$STATUS',
         schema_version = (select max((x ->> 'v') collate "C") from json_array_elements(current_setting('erp.versions')::json) x),
         maintenance_reason = case when '$STATUS' = 'maintenance' then 'operator: gone back to a backup, waits for its upgrade' end,
         maintenance_since = case when '$STATUS' = 'maintenance' then coalesce(maintenance_since, moment) end,
         updated_at = moment, updated_by = entry, row_version = row_version + 1
   where id = '$DATABASE_ID' and database_name = '$PRESENT' and status = '$WAS';
  if not found then raise exception 'the customer''s row changed meanwhile'; end if;
  delete from cp.tenant_module_versions v where v.tenant_database_id = '$DATABASE_ID'
     and not exists (select 1 from json_array_elements(current_setting('erp.versions')::json) x where x ->> 'm' = v.module_id);
  insert into cp.tenant_module_versions (id, tenant_database_id, module_id, installed_version, installed_at, files_count, files_digest, created_at, created_by, updated_at, updated_by)
  select gen_random_uuid(), '$DATABASE_ID', x ->> 'm', x ->> 'v', moment, (x ->> 'n')::int, x ->> 'd', moment, entry, moment, entry
    from json_array_elements(current_setting('erp.versions')::json) x
  on conflict (tenant_database_id, module_id) do update set installed_version = excluded.installed_version, installed_at = excluded.installed_at, files_count = excluded.files_count,
         files_digest = excluded.files_digest, updated_at = excluded.updated_at, updated_by = excluded.updated_by, row_version = cp.tenant_module_versions.row_version + 1;
  update cp.fleet_run_tenants set resolution = 'rolled_back', replaced_database = '$PRESENT', resolved_at = moment, updated_at = moment, updated_by = entry, row_version = row_version + 1
   where tenant_database_id = '$DATABASE_ID' and status = 'maintenance' and (resolution is null or resolution in ('held', 'rollback_failed'));
  -- No person is named: the script cannot check who runs it. Who, when and why goes into the operations log (the runbook says so).
  insert into cp.platform_audit (id, platform_user_id, action, tenant_id, occurred_at, details, outcome, created_at, created_by)
  select entry, null, 'tenant.put_in_service', d.tenant_id, moment,
         jsonb_build_object('tenant', '$CODE', 'restored', '$RESTORED', 'in_service', '$IN_SERVICE', 'replaced', '$PRESENT', 'status_before', '$WAS', 'status', '$STATUS', 'by', 'put-in-service.sh'),
         'success', moment, entry
    from cp.tenant_databases d where d.id = '$DATABASE_ID';
end \$\$;
commit;
SQL
then
  # The connection may have broken after the change was already made (R-2500): the control database says which. `for update` waits for a
  # change that is still under way there; only a customer that is where it was gets the copy's old name back.
  present="$(control -c "select database_name from cp.tenant_databases where id = '$DATABASE_ID' for update" || true)"
  if [ "$present" = "$PRESENT" ]; then
    server postgres -c "alter database \"$IN_SERVICE\" rename to \"$RESTORED\"" || echo "the copy is now called $IN_SERVICE" >&2
    refuse "the control database could not be changed"
  elif [ "$present" != "$IN_SERVICE" ]; then
    echo "$CODE: the connection to the control database was lost during the switch, so it is not known whether it was made. Leave the hosts stopped. The copy is now called $IN_SERVICE." >&2
    echo "When the control database answers again, run the same command with --restored $IN_SERVICE: it makes the switch, or says that this is the database in service (then it was made)." >&2
    exit 4
  fi
  echo "$CODE: the connection was lost after the switch was made; the control database confirms it"
fi

echo "$CODE: $RESTORED is in service as $IN_SERVICE; the database it replaces is kept as $PRESENT"
if [ "$STATUS" = maintenance ]; then
  echo "the customer stays closed (503) until the copy is upgraded: \`migrate --tenant $CODE\` or a fleet run that names it"
else
  echo "start the hosts of the release the backup belongs to; the next upgrade takes this customer again"
fi
echo "then decide with the customer what was entered after the backup and must be entered again (it is in $PRESENT)"
