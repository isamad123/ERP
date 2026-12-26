#!/usr/bin/env python3
"""Compares a customer database before and after an upgrade (slice S1.76d). Reads only.

  snapshot.py take    --psql "<libpq uri>" --out before.json
      Every table: its columns, row count and a checksum of the rows that does not depend on their order; the business totals (TOTALS below).
  snapshot.py compare --psql "<libpq uri>" --before before.json [--report report.txt] [--exact yes]
      Reads the same columns again and lists what is different. A table may change only when EXPECTED names it, with the reason; anything else fails (exit code 4).
      A table that is allowed to gain rows may still not lose or change one: the old rows are looked up one by one. --exact yes (a restored backup) allows nothing.

A new column of the newer release is not a difference; a removed column, table or row is. Standard library only; psql on PATH.
"""
import argparse
import collections
import json
import subprocess
import sys

# What a migration, the first `migrate` of a release or a running worker may write, and why. "adds" = old rows must all still be there, unchanged.
EXPECTED = {
    "meta.schema_history": ("adds", "every database script that ran is recorded"),
    "iam.permissions": ("changes", "the new release's permissions and their texts"),
    "iam.roles": ("changes", "new shipped roles; shipped roles brought up to date"),
    "iam.role_permissions": ("changes", "shipped roles gain the new release's permissions; reserved ones are taken away (S1.81c)"),
    "iam.role_data_scopes": ("changes", "the shipped roles' record scopes"),
    "iam.field_policies": ("changes", "the shipped roles' field rules"),
    "cfg.settings": ("changes", "the list of settings the new release knows (not the customer's values)"),
    "cfg.feature_flags": ("changes", "the list of switches the new release knows (not the customer's choices)"),
    "cfg.config_versions": ("changes", "counters that make the hosts read their settings again"),
    "cfg.option_lists": ("changes", "the shipped choice lists"),
    "cfg.option_list_items": ("changes", "the shipped choice lists"),
    "cfg.setting_values": ("adds", "the staff directory arrives switched off for a customer that existed before it (S1.71a, R-1651)"),
    "cfg.setting_value_history": ("adds", "the history line of that one value"),
    "itg.import_templates": ("adds", "import layouts of new kinds of data"),
    "cfg.numbering_schemes": ("adds", "number series of new kinds of document"),
    "wf.workflow_definitions": ("adds", "approval routes of new kinds of document"),
    "wf.workflow_versions": ("adds", "approval routes of new kinds of document"),
    "job.definitions": ("changes", "the new release's background jobs"),
    "ntf.templates": ("changes", "the new release's messages"),
    "ntf.subscriptions": ("changes", "the new release's messages"),
    "doc.templates": ("changes", "the new release's document layouts"),
    "doc.template_versions": ("adds", "the new release's document layouts"),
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

SETTINGS = ("set timezone = 'UTC'; set datestyle = 'ISO, YMD'; set intervalstyle = 'postgres'; set extra_float_digits = 3; set bytea_output = 'hex'; "
            "set default_transaction_read_only = on;")
ROWS = "('x' || substr(md5(row({cols})::text), 1, 16))::bit(64)::bigint"


def psql(uri, text):
    done = subprocess.run(["psql", uri, "-v", "ON_ERROR_STOP=1", "-qAt", "-F", "\t"], input=SETTINGS + "\n" + text, capture_output=True, text=True)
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


def measure(uri, columns):
    """Row count and sum of row checksums of each table over the given columns, all from one snapshot of the database."""
    parts = [f"select '{t}', count(*), coalesce(sum(({ROWS.format(cols=', '.join('t.' + c for c in cols))})::numeric), 0) from {t} t" for t, cols in columns.items()]
    out = psql(uri, "begin isolation level repeatable read;\n" + ";\n".join(parts) + ";\ncommit;") if parts else ""
    return {t: [int(n), s] for t, n, s in (line.split("\t") for line in out.splitlines())}


def row_sums(uri, table, columns):
    return psql(uri, f"select {ROWS.format(cols=', '.join('t.' + c for c in columns))} from {table} t").split()


def totals(uri):
    return {name: psql(uri, q + ";") for name, q in TOTALS.items()}


def take(a):
    columns = tables(a.psql)
    rows = measure(a.psql, columns)
    kept = {t: row_sums(a.psql, t, columns[t]) for t, (mode, _) in EXPECTED.items() if mode == "adds" and t in columns}
    json.dump({"columns": columns, "rows": rows, "kept": kept, "totals": totals(a.psql)}, open(a.out, "w", encoding="utf-8"), indent=1)
    print(f"taken: {len(columns)} tables, {sum(n for n, _ in rows.values())} rows")
    return 0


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
        mode, reason = ("none", "") if a.exact == "yes" else EXPECTED.get(table, ("none", ""))
        text = f"{table}: {old[0]} rows before, {new[0]} now"
        if mode == "none":
            wrong.append(text + " (contents differ; not expected)")
        elif mode == "adds":
            lost = collections.Counter(before["kept"][table]) - collections.Counter(row_sums(a.psql, table, common[table]))
            if lost:
                wrong.append(f"{text}; {sum(lost.values())} old rows changed or missing")
            else:
                lines.append(f"  expected   {text}, every old row unchanged: {reason}")
        else:
            lines.append(f"  expected   {text}: {reason}")
    after = totals(a.psql)
    for name, value in before["totals"].items():
        ok = after[name] == value
        lines.append(f"  {'same     ' if ok else 'DIFFERENT'}  {name}: {value}" + ("" if ok else f" -> {after[name]}"))
        if not ok:
            wrong.append(f"total '{name}' changed: {value} -> {after[name]}")
    added = [t for t in now if t not in before["columns"]]
    head = [f"tables compared: {len(common)}; identical over the old columns: {same}; tables the new release adds: {len(added)}; unexpected differences: {len(wrong)}"]
    text = "\n".join(head + lines + ["  WRONG      " + w for w in wrong])
    print(text)
    if a.report:
        with open(a.report, "w", encoding="utf-8") as f:
            f.write(text + "\n")
    return 4 if wrong else 0


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("action", choices=["take", "compare"])
    p.add_argument("--psql", required=True)
    for name in ("out", "before", "report", "exact"):
        p.add_argument("--" + name)
    args = p.parse_args()
    sys.exit(take(args) if args.action == "take" else compare(args))
