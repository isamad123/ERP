#!/usr/bin/env python3
"""Compares a customer database before and after an upgrade (slice S1.76d). Reads only (prove: writes, and only into a throw-away copy).

  snapshot.py take    --psql "<libpq uri>" --out before.json
      Every table: its columns, row count and a checksum of the rows that does not depend on their order; every number series; the business totals (TOTALS below).
      Of the tables EXPECTED names, every single row, as checksums.
  snapshot.py compare --psql "<libpq uri>" --before before.json [--report report.txt] [--exact yes]
      Reads the same columns again and lists what is different. A table may change only when EXPECTED names it, with the reason, and only in the way it says;
      anything else fails (exit code 4). --exact yes (a restored backup) allows nothing.
  snapshot.py prove   --psql "<libpq uri of a throw-away copy>" --before before.json
      Is the comparison itself any good? Damages the copy in many ways (DAMAGE below) and fails when the comparison does not name every one of them.

What EXPECTED allows:
  "adds"     new rows only; every old row must still be there, unchanged.
  "changes"  rows the PRODUCT ships may be brought up to date: found again by their key, and only the listed columns may differ. A row the CUSTOMER made or changed
             (written by one of their people, or belonging to a role of their own) must be there unchanged, and none may be added beside it.
             Columns with a pattern each may differ only in the rows whose key fits it.
             A shipped row may be missing only when LOST names it with the reason.
A new column of the newer release is not a difference; a removed column, table or row is. Standard library only; psql on PATH.
"""
import argparse
import collections
import json
import re
import subprocess
import sys

ROLE = "(select r.code from iam.roles r where r.id = t.role_id)"
OWN_ROLE = "exists (select 1 from iam.roles r where r.id = t.role_id and r.source = 'tenant')"
WRITTEN = ("updated_at", "updated_by", "row_version")  # who wrote a shipped row last, and how often


def changes(reason, key, columns, own="false"):
    return {"mode": "changes", "reason": reason, "key": key, "own": own, "may": (*columns, *WRITTEN), "only": columns if isinstance(columns, dict) else {}}


def adds(reason):
    return {"mode": "adds", "reason": reason}


# What a migration, the first `migrate` of a release or a running worker may write, and why. As strict as the last rehearsed upgrade allows (1.0 to December 2026):
# a release that changes more adds the column or the lost key here, after somebody has looked at it.
EXPECTED = {
    "meta.schema_history": adds("every database script that ran is recorded"),
    "iam.permissions": changes("the new release's permissions; those no address asks for any more are marked retired (kept, never given again)", "t.code", ("retired_at",)),
    "iam.roles": changes("new shipped roles", "t.code", (), "t.source = 'tenant'"),
    "iam.role_permissions": changes("shipped roles gain the new release's permissions",
                                    f"{ROLE} || ' ' || (select p.code from iam.permissions p where p.id = t.permission_id)", (), OWN_ROLE),
    "iam.role_data_scopes": changes("the shipped roles' record scopes", f"{ROLE} || ' ' || t.resource_type", (), OWN_ROLE),
    "iam.field_policies": changes("the shipped roles' field rules", f"{ROLE} || ' ' || t.resource_type || ' ' || t.field_key", (), OWN_ROLE),
    "cfg.settings": changes("the list of settings the new release knows, with what it says about each (not the customer's values)", "t.key",
                            {"description_i18n": r"hrm\.pay\.change_approval", "help_i18n": r"hrm\.pay\.change_approval|iam\.maker_checker\.expiry_days"}),
    "cfg.feature_flags": changes("the list of switches the new release knows (not the customer's choices)", "t.key", ()),
    "cfg.config_versions": changes("counters that make the hosts read their settings again", "t.name", ("version", "changed_at")),
    "cfg.option_lists": changes("the shipped choice lists", "t.code", (), "not t.is_system"),
    "cfg.option_list_items": changes("the shipped choice lists; a shipped choice nobody changed gets the details a release adds (R-3308)",
                                     "(select l.code from cfg.option_lists l where l.id = t.list_id) || ' ' || t.code", ("attributes",)),
    "cfg.setting_values": adds("the staff directory arrives switched off for a customer that existed before it (S1.71a, R-1651)"),
    "cfg.setting_value_history": adds("the history line of that one value"),
    "itg.import_templates": changes("import layouts of new kinds of data; a shipped layout nobody changed reads the new release's columns, the pay group of an employee for one (S1.87, R-2549)", "t.code", ("mapping",),
                                    "not t.is_default or t.version > 1"),
    "cfg.numbering_schemes": adds("number series of new kinds of document"),
    "wf.workflow_definitions": adds("approval routes of new kinds of document"),
    "wf.workflow_versions": adds("approval routes of new kinds of document"),
    "job.definitions": changes("the new release's background jobs, and what each may be asked with (attendance: one pay group, CR-258)", "t.code", {"parameters": r"hrm\.attendance_process"}),
    "ntf.templates": changes("the new release's messages, and a shipped one in better words (the published roster, CR-258); a text the customer wrote is a version of its own and stays", "t.event_code || ' ' || t.channel || ' ' || t.language || ' ' || t.version",
                             {"body": r"hrm\.roster\.published .*"}),
    "ntf.subscriptions": changes("the new release's messages", "t.id::text", ()),
    "doc.templates": changes("the new release's document layouts; a shipped one nobody changed goes on with its next version (R-3308)", "t.id::text", ("active_version_id",), "t.source = 'tenant'"),
    "doc.template_versions": changes("the new release's document layouts; the version before the next one is retired, its text stays (R-3308)", "t.id::text", ("status",)),
}

# Shipped rows a release takes away on purpose: pattern of "<table> <key>" and the reason.
LOST = {
    r"iam\.role_permissions hr_admin hrm\.loans\.installments_adjust": "loan installments are changed by the payroll roles; HR Admin loses the right unless the customer changed the role (R-3147)",
}

TOTALS = {
    "people": "select count(*) from hrm.persons",
    "employments by status": "select string_agg(status || '=' || n, ' ' order by status) from (select status, count(*) n from hrm.employments group by 1) x",
    "salary lines in force": "select count(*) || ' lines, ' || coalesce(sum(amount), 0) from hrm.compensation_lines",
    "payroll runs by status": "select string_agg(status || '=' || n, ' ' order by status) from (select status, count(*) n from hrm.pay_runs group by 1) x",
    "gross of all payslip results": "select sum(gross) from hrm.pay_results",
    "deductions of all payslip results": "select sum(deductions) from hrm.pay_results",
    "net of all payslip results": "select sum(net) from hrm.pay_results",
    "payslip lines": "select count(*) || ' lines, ' || sum(amount) from hrm.pay_result_lines",
    "payroll input fingerprints": "select md5(string_agg(encode(snapshot_hash, 'hex'), '' order by pay_run_id, employment_id)) from hrm.pay_run_employees",
    "payroll result fingerprints": "select md5(string_agg(trace->>'resultHash', '' order by result_id)) from hrm.pay_traces",
    "payslips": "select count(*) from hrm.payslips",
    "leave ledger": "select count(*) || ' entries, ' || sum(quantity) from hrm.leave_ledger",
    "attendance days in force": "select count(*) || ' days, ' || coalesce(sum(worked_minutes), 0) || ' minutes' from hrm.attendance_days where superseded_at is null",
    "punches": "select count(*) from hrm.attendance_events",
    "open approvals": "select count(*) from wf.workflow_tasks where status = 'pending'",
    "accounting events": "select count(*) from itg.accounting_events",
    "change log entries": "select count(*) from aud.change_log",
    "users": "select count(*) from iam.users",
    "stored files": "select count(*) || ' files, ' || coalesce(sum(size_bytes), 0) || ' bytes' from doc.files",
}

# prove: one damage each (a statement that must hit at least one row) and the text the comparison must then print.
FIRST = "(select ctid from {0} where {1} order by 1 limit 1)"
DAMAGE = [
    ("delete from iam.role_permissions where role_id in (select id from iam.roles where source = 'tenant')", "iam.role_permissions: the customer's own row"),
    ("delete from iam.field_policies where role_id in (select id from iam.roles where source = 'tenant')", "iam.field_policies: the customer's own row"),
    ("update iam.roles set name_i18n = '{\"en\": \"x\"}' where source = 'tenant'", "iam.roles: the customer's own row"),
    ("insert into iam.role_permissions (role_id, permission_id) select r.id, p.id from iam.roles r, iam.permissions p where r.source = 'tenant' and p.code = 'iam.users.read'", "iam.role_permissions: added beside the customer's own"),
    ("delete from iam.role_permissions where ctid = " + FIRST.format("iam.role_permissions", "role_id in (select id from iam.roles where code = 'payroll_manager')"), "iam.role_permissions: gone: payroll_manager"),
    ("delete from iam.field_policies where role_id in (select id from iam.roles where code = 'auditor')", "iam.field_policies: gone: auditor"),
    ("delete from cfg.option_list_items where code = 'rehearsal_reason'", "cfg.option_list_items: the customer's own row"),
    ("delete from ntf.templates where body like '%own words.'", "ntf.templates: the customer's own row"),
    ("delete from ntf.templates where channel = 'in_app' and language = 'ur'", "ntf.templates: gone:"),
    ("update doc.templates set is_active = false where source = 'tenant'", "doc.templates: the customer's own row"),
    ("update doc.template_versions set body = body || 'x' where ctid = " + FIRST.format("doc.template_versions", "created_by in (select id from iam.users where is_system)"), "doc.template_versions: body changed"),
    ("update job.definitions set is_enabled = not is_enabled where ctid = " + FIRST.format("job.definitions", "true"), "job.definitions: is_enabled changed"),
    ("update job.definitions set parameters = '[]' where code = 'hrm.leave_accrual'", "job.definitions: parameters changed: hrm.leave_accrual"),
    ("update cfg.settings set help_i18n = '{\"en\": \"x\"}' where key = 'hrm.pay.chunk_size'", "cfg.settings: help_i18n changed: hrm.pay.chunk_size"),
    ("update ntf.templates set body = body || 'x' where event_code = 'hrm.contract_ending' and source = 'product'", "ntf.templates: body changed: hrm.contract_ending"),
    ("update itg.import_templates set is_active = not is_active where ctid = " + FIRST.format("itg.import_templates", "is_default"), "itg.import_templates: is_active changed"),
    ("update cfg.setting_values set value = 'false' where ctid = " + FIRST.format("cfg.setting_values", "true"), "cfg.setting_values: "),
    ("update hrm.pay_results set net = net + 0.01 where ctid = " + FIRST.format("hrm.pay_results", "true"), "hrm.pay_results: "),
    ("delete from hrm.leave_ledger where ctid = " + FIRST.format("hrm.leave_ledger", "true"), "hrm.leave_ledger: "),
    ("update hrm.persons set last_name = last_name || 'x' where ctid = " + FIRST.format("hrm.persons", "true"), "hrm.persons: "),
    ("update aud.change_log set occurred_at = occurred_at + interval '1 second' where ctid = " + FIRST.format("aud.change_log", "true"), "aud.change_log: "),
    ("select setval(format('%I.%I', schemaname, sequencename)::regclass, 1, false) from (select * from pg_sequences where last_value > 1 order by 1, 2 limit 1) s", "number series "),
]

SETTINGS = "set timezone = 'UTC'; set datestyle = 'ISO, YMD'; set intervalstyle = 'postgres'; set extra_float_digits = 3; set bytea_output = 'hex';"
ROWS = "('x' || substr(md5(row({cols})::text), 1, 16))::bit(64)::bigint"


def psql(uri, text, write=False):
    head = SETTINGS + ("" if write else " set default_transaction_read_only = on;")
    done = subprocess.run(["psql", uri, "-v", "ON_ERROR_STOP=1", "-qAt", "-F", "\t"], input=head + "\n" + text, capture_output=True, text=True)
    if done.returncode:
        raise SystemExit("psql: " + done.stderr.strip())
    return done.stdout.strip("\n")


def tables(uri):
    found = collections.OrderedDict()
    for line in psql(uri, """
        select format('%I.%I', n.nspname, c.relname), quote_ident(a.attname)
        from pg_class c join pg_namespace n on n.oid = c.relnamespace join pg_attribute a on a.attrelid = c.oid and a.attnum > 0 and not a.attisdropped
        where c.relkind in ('r', 'p') and not c.relispartition and c.relpersistence <> 't' and n.nspname not in ('pg_catalog', 'information_schema') and n.nspname not like 'pg_toast%'
        order by 1, a.attnum;""").splitlines():
        table, column = line.split("\t")
        found.setdefault(table, []).append(column)
    return found


def series(uri):
    """Every sequence with the last number it gave ('-' = none yet): they are no tables, and a number must never be given twice (FR-XM-05)."""
    out = psql(uri, "select format('%I.%I', schemaname, sequencename), coalesce(last_value::text, '-') from pg_sequences order by 1;")
    return dict(line.split("\t") for line in out.splitlines())


def measure(uri, columns):
    """Row count and sum of row checksums of each table over the given columns, all from one snapshot of the database."""
    parts = [f"select '{t}', count(*), coalesce(sum(({ROWS.format(cols=', '.join('t.' + c for c in cols))})::numeric), 0) from {t} t" for t, cols in columns.items()]
    out = psql(uri, "begin isolation level repeatable read;\n" + ";\n".join(parts) + ";\ncommit;") if parts else ""
    return {t: [int(n), s] for t, n, s in (line.split("\t") for line in out.splitlines())}


def row_sums(uri, table, columns):
    return psql(uri, f"select {ROWS.format(cols=', '.join('t.' + c for c in columns))} from {table} t").split()


def keyed(uri, table, columns):
    """key -> [is it the customer's own?, column -> checksum]."""
    rule = EXPECTED[table]
    people = "(select u.id from iam.users u where not u.is_system)"
    own = " or ".join([rule["own"], *(f"t.{c} in {people}" for c in ("created_by", "updated_by") if c in columns)])
    cells = " || ".join(f"jsonb_build_object('{c}', left(md5(coalesce(t.{c}::text, '~')), 12))" for c in columns)
    found = {}
    for line in psql(uri, f"select jsonb_build_array({rule['key']}, coalesce({own}, false), {cells}) from {table} t;").splitlines():
        key, mine, values = json.loads(line)
        if key is None or key in found:
            raise SystemExit(f"{table}: the key '{key}' names no single row; correct EXPECTED")
        found[key] = [mine, values]
    return found


def totals(uri):
    return {name: psql(uri, q + ";") for name, q in TOTALS.items()}


def take(a):
    columns = tables(a.psql)
    rows = measure(a.psql, columns)
    kept = {t: row_sums(a.psql, t, columns[t]) if rule["mode"] == "adds" else keyed(a.psql, t, columns[t]) for t, rule in EXPECTED.items() if t in columns}
    numbers = series(a.psql)
    json.dump({"columns": columns, "rows": rows, "kept": kept, "series": numbers, "totals": totals(a.psql)}, open(a.out, "w", encoding="utf-8"), indent=1)
    own = sum(1 for t, k in kept.items() if EXPECTED[t]["mode"] == "changes" for mine, _ in k.values() if mine)
    print(f"taken: {len(columns)} tables, {sum(n for n, _ in rows.values())} rows, {len(numbers)} number series; {own} rows of the customer's own among those the product ships")
    return 0


def short(keys):
    keys = sorted(keys)
    return ", ".join(keys[:8]) + (f" and {len(keys) - 8} more" if len(keys) > 8 else "")


def look_inside(table, old, new):
    """What is not allowed in a table of the kind "changes", and a line on what is."""
    may, wrong, touched, lost = EXPECTED[table]["may"], [], {}, []
    own_bad = [k for k, (mine, values) in old.items() if mine and (k not in new or any(new[k][1].get(c) != v for c, v in values.items()))]
    if own_bad:
        wrong.append(f"{table}: the customer's own row changed or gone: {short(own_bad)}")
    beside = [k for k, (mine, _) in new.items() if mine and k not in old]
    if beside:
        wrong.append(f"{table}: added beside the customer's own: {short(beside)}")
    for key, (mine, values) in old.items():
        if mine:
            continue
        if key not in new:
            (lost if any(re.fullmatch(p, f"{table} {key}") for p in LOST) else touched.setdefault("gone", [])).append(key)
            continue
        for column in (c for c, v in values.items() if new[key][1].get(c) != v):
            touched.setdefault(column, []).append(key)
    gone = touched.pop("gone", [])
    if gone:
        wrong.append(f"{table}: gone: {short(gone)}")
    for column, keys in touched.items():
        pattern = EXPECTED[table]["only"].get(column)
        beyond = keys if column not in may else [k for k in keys if pattern and not re.fullmatch(pattern, k)]
        if beyond:
            wrong.append(f"{table}: {column} changed: {short(beyond)}")
    told = [f"{len(set(new) - set(old))} added", *(f"{c} of {len(k)}: {short(k)}" for c, k in touched.items() if c in may and c not in WRITTEN), *([f"{len(lost)} taken away on purpose"] if lost else [])]
    return wrong, ", ".join(told)


def compare(a):
    before = json.load(open(a.before, encoding="utf-8"))
    now = tables(a.psql)
    lines, wrong = [], []
    for table, columns in before["columns"].items():
        if table not in now:
            wrong.append(f"{table}: the table is gone")
        elif set(columns) - set(now[table]):
            wrong.append(f"{table}: columns gone: {', '.join(sorted(set(columns) - set(now[table])))}")
    common = {t: c for t, c in before["columns"].items() if t in now and not set(c) - set(now[t])}
    rows = measure(a.psql, common)
    same = 0
    for table in common:
        old, new = before["rows"][table], rows[table]
        if old[0] == new[0] and str(old[1]) == str(new[1]):
            same += 1
            continue
        rule = None if a.exact == "yes" else EXPECTED.get(table)
        text = f"{table}: {old[0]} rows before, {new[0]} now"
        if rule is None:
            wrong.append(text + " (contents differ; not expected)")
        elif rule["mode"] == "adds":
            missing = collections.Counter(before["kept"][table]) - collections.Counter(row_sums(a.psql, table, common[table]))
            if missing:
                wrong.append(f"{text}; {sum(missing.values())} old rows changed or missing")
            else:
                lines.append(f"  expected   {text}, every old row unchanged: {rule['reason']}")
        else:
            found, told = look_inside(table, before["kept"][table], keyed(a.psql, table, common[table]))
            wrong += found
            lines.append(f"  expected   {text} ({told}): {rule['reason']}")
    numbers = series(a.psql)
    for name, last in before["series"].items():
        if numbers.get(name) != last:
            wrong.append(f"number series {name}: last number {last} before, {numbers.get(name, 'the series is gone')} now")
    after = totals(a.psql)
    for name, value in before["totals"].items():
        ok = after[name] == value
        lines.append(f"  {'same     ' if ok else 'DIFFERENT'}  {name}: {value}" + ("" if ok else f" -> {after[name]}"))
        if not ok:
            wrong.append(f"total '{name}' changed: {value} -> {after[name]}")
    added = [t for t in now if t not in before["columns"]]
    head = [f"tables compared: {len(common)}; identical over the old columns: {same}; number series compared: {len(before['series'])}; "
            f"tables the new release adds: {len(added)}; unexpected differences: {len(wrong)}"]
    text = "\n".join(head + lines + ["  WRONG      " + w for w in wrong])
    if a.action == "compare":
        print(text)
    if a.report:
        with open(a.report, "w", encoding="utf-8") as f:
            f.write(text + "\n")
    a.wrong = wrong
    return 4 if wrong else 0


def prove(a):
    a.exact = "no"
    if compare(a):
        raise SystemExit("prove needs a copy that compares clean: " + "; ".join(a.wrong[:5]))
    for statement, _ in DAMAGE:
        body = f"with hit as ({statement} returning 1) select count(*) from hit;" if not statement.startswith("select") else f"select count(*) from ({statement}) hit;"
        if psql(a.psql, "set session_replication_role = replica;\n" + body, write=True).splitlines()[-1] == "0":
            raise SystemExit("this damage hit no row, so it proves nothing: " + statement)
    compare(a)
    missed = [text for _, text in DAMAGE if not any(w.startswith(text) for w in a.wrong)]
    for text in missed:
        print("  NOT SEEN   " + text)
    print(f"the comparison itself: {len(DAMAGE)} kinds of damage done to a copy, {len(DAMAGE) - len(missed)} of them named")
    return 5 if missed else 0


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("action", choices=["take", "compare", "prove"])
    p.add_argument("--psql", required=True)
    for name in ("out", "before", "report", "exact"):
        p.add_argument("--" + name)
    args = p.parse_args()
    sys.exit({"take": take, "compare": compare, "prove": prove}[args.action](args))
