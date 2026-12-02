#!/usr/bin/env python3
"""Urdu review round trip (slice S1.19a Build item 4, Q2; R-062).

  export  writes every Urdu text of the product (screens, server messages, table labels, notification, document, option and
          setting names) to a spreadsheet for the native reviewer, with the key, the English text, the screen (catalogue) and the
          screenshots that show it.
  import  reads the reviewed spreadsheet back: only texts the reviewer corrected are changed in the catalogues, and every text the
          reviewer corrected or marked OK gets a review date in the sidecar file docs/review/urdu-reviewed.json (R-062 closes
          per reviewed key). Claude never marks a text reviewed itself: the sidecar is written only from a reviewer's file.

  python3 tools/i18n-review/i18n_review.py export --out review.xlsx [--only-unreviewed]
  python3 tools/i18n-review/i18n_review.py import --file reviewed.xlsx --reviewer "Name" [--date 2026-12-31]
  python3 tools/i18n-review/i18n_review.py --self-test

The import is all or nothing: a correction that breaks a placeholder, a row whose English text no longer matches the catalogue
(a stale sheet) or a key that no longer exists stops the import and nothing is written. Needs openpyxl (MIT licence, a
development-time tool only, recorded in docs/registers/dependencies.md).
"""
import argparse
import datetime
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(HERE)), "build"))
import i18n_lib as L  # noqa: E402

SIDECAR = os.path.join("docs", "review", "urdu-reviewed.json")
HEADERS = ["No.", "Area", "Screen", "Screenshots", "File", "Key (do not change)", "English", "Urdu now",
           "Corrected Urdu (leave blank if correct)", "Comment", "OK?"]
SCREENSHOTS = os.path.join("docs", "handoff", "screenshots")


def rel(p):
    return os.path.relpath(p, L.ROOT).replace(os.sep, "/")


def screenshots_by_screen():
    base = os.path.join(L.ROOT, SCREENSHOTS)
    names = {}
    if not os.path.isdir(base):
        return names
    for slice_dir in sorted(os.listdir(base)):
        d = os.path.join(base, slice_dir)
        if not os.path.isdir(d):
            continue
        for f in sorted(os.listdir(d)):
            m = re.match(r"^(.*)-(?:en|ur)-(?:light|dark|contrast)-\d+\.png$", f)
            if m:
                names.setdefault(m.group(1), set()).add(f"{slice_dir}/{m.group(1)}")
    return names


def shots_for(screen, index):
    stem = screen.lower().replace("_", "-")
    hit = sorted(n for k, v in index.items() if k == stem or k.startswith(stem + "-") for n in v)
    return ", ".join(hit[:4])


# ------------------------------------------------------------------ the texts
def collect():
    """[{area, screen, file, key, english, urdu, where}] for every Urdu text; `where` says how to write it back."""
    rows = []
    for name, en, ur in L.web_catalogues():
        e, u = L.texts(L.load(en)), L.texts(L.load(ur))
        for k in sorted(u):
            rows.append(dict(area="Screens", screen=name, file=rel(ur), key=k, english=e.get(k, ""), urdu=u[k], where=("catalogue", ur, k), kind="web"))
    for name, en, ur in L.server_catalogues():
        if not (en and ur):
            continue
        e, u = L.texts(L.load(en)), L.texts(L.load(ur))
        screen = name.replace("\\", "/").split("/")[-1]
        for k in sorted(u):
            rows.append(dict(area="Server messages", screen=screen, file=rel(ur), key=k, english=e.get(k, ""), urdu=u[k], where=("catalogue", ur, k), kind="server"))
    for name, path in L.label_catalogues():
        u = L.texts(L.load(path))
        for k in sorted(u):
            rows.append(dict(area="Table and field labels", screen=name, file=rel(path), key=k, english="", urdu=u[k], where=("catalogue", path, k), kind="labels"))
    for path in L.access_files():
        base = os.path.basename(path)
        area = "Notifications" if base == "notification-events.json" else "Documents" if base == "templates.json" else "Settings, options and workflow names"
        for trail, en, ur, node in L.access_pairs(path):
            where = f"{rel(path)}#{' / '.join(trail)}"
            if isinstance(en, dict):
                for sub in sorted(en):
                    if isinstance(en[sub], str) and isinstance(node["ur"], dict) and isinstance(node["ur"].get(sub), str):
                        rows.append(dict(area=area, screen=base[:-5], file=rel(path), key=f"{where} / {sub}", english=en[sub], urdu=node["ur"][sub],
                                         where=("access", path, node["ur"], sub), kind="access"))
            elif isinstance(en, str) and isinstance(ur, str):
                rows.append(dict(area=area, screen=base[:-5], file=rel(path), key=where, english=en, urdu=ur, where=("access", path, node, "ur"), kind="access"))
    return rows


def reviewed():
    p = os.path.join(L.ROOT, SIDECAR)
    if os.path.exists(p):
        return L.load(p).get("reviewedKeys", {})
    return {}


# ------------------------------------------------------------------ export
def export(out, only_unreviewed):
    from openpyxl import Workbook
    from openpyxl.styles import Alignment, Font, PatternFill

    done = reviewed()
    index = screenshots_by_screen()
    rows = [r for r in collect() if not (only_unreviewed and r["key"] in done.get(r["file"], {}))]
    wb = Workbook()
    guide = wb.active
    guide.title = "Read me"
    for line in [
        "Urdu review sheet for the ERP product (HR, attendance, leave, payroll, self-service).",
        "Read the Urdu in 'Urdu now' against the English. Table and field labels have no English column: judge them as Urdu HR and payroll terms.",
        "If it is correct, write Y in 'OK?' (or leave the row alone). If it is not, type the whole corrected text in 'Corrected Urdu' and a short reason in 'Comment'.",
        "Do not change the columns File and Key: they are how your correction is put back. Do not add, delete or reorder rows.",
        "Keep placeholders such as {name}, {count} and parts like {count, plural, one {...} other {...}} exactly as they are; change only the words around them.",
        "The agreed terms are in docs/glossary/ur.md. Where this sheet shows two words for one concept, write your preferred word in the Comment.",
        f"Texts in this sheet: {len(rows)}. Exported on {datetime.date.today().isoformat()}. Nothing here has been reviewed by a person yet unless it is in docs/review/urdu-reviewed.json.",
    ]:
        guide.append([line])
    guide.column_dimensions["A"].width = 150
    ws = wb.create_sheet("Urdu review")
    ws.append(HEADERS)
    for c in ws[1]:
        c.font = Font(bold=True, color="FFFFFF")
        c.fill = PatternFill("solid", fgColor="305496")
        c.alignment = Alignment(wrap_text=True, vertical="center")
    for i, r in enumerate(rows, 1):
        ws.append([i, r["area"], r["screen"], shots_for(r["screen"], index), r["file"], r["key"], r["english"], r["urdu"], "", "", ""])
    for col, w in zip("ABCDEFGHIJK", [7, 20, 18, 28, 36, 40, 45, 45, 45, 30, 7]):
        ws.column_dimensions[col].width = w
    for row in ws.iter_rows(min_row=2):
        for c in row:
            urdu = c.column in (8, 9)
            c.alignment = Alignment(wrap_text=True, vertical="top", horizontal="right" if urdu else None, readingOrder=2 if urdu else 0)
            if urdu:
                c.font = Font(name="Noto Naskh Arabic", size=12)
    ws.freeze_panes = "G2"
    ws.auto_filter.ref = ws.dimensions
    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
    wb.save(out)
    print(f"exported {len(rows)} Urdu texts to {out}")
    return 0


# ------------------------------------------------------------------ import
def read_sheet(path):
    from openpyxl import load_workbook

    wb = load_workbook(path, read_only=True, data_only=True)
    ws = wb["Urdu review"] if "Urdu review" in wb.sheetnames else wb.worksheets[-1]
    it = ws.iter_rows(values_only=True)
    header = [str(h or "").strip() for h in next(it)]
    col = {}
    for want, starts in {"file": "File", "key": "Key", "english": "English", "urdu": "Urdu now", "fix": "Corrected Urdu", "comment": "Comment", "ok": "OK?"}.items():
        hits = [i for i, h in enumerate(header) if h.startswith(starts)]
        if not hits:
            raise SystemExit(f"the sheet has no '{starts}' column")
        col[want] = hits[0]
    out = []
    for line, row in enumerate(it, 2):
        if not row or not any(row):
            continue
        cell = lambda n: ("" if row[col[n]] is None else str(row[col[n]])).strip() if col[n] < len(row) else ""
        out.append(dict(line=line, **{n: cell(n) for n in col}))
    return out


def indent_of(raw):
    m = re.search(r"\n( +)\"", raw)
    return len(m.group(1)) if m else 2


def import_sheet(path, reviewer, date):
    sheet = read_sheet(path)
    index = {(r["file"], r["key"]): r for r in collect()}
    problems, changes, marks = [], [], []
    for row in sheet:
        key = (row["file"], row["key"])
        current = index.get(key)
        where = f"row {row['line']} ({row['key']})"
        if current is None:
            problems.append(f"{where}: the key is no longer in {row['file']}")
            continue
        if row["english"] != current["english"] or row["urdu"] != current["urdu"]:
            problems.append(f"{where}: the sheet is out of date (the English or Urdu text changed since it was exported); export again")
            continue
        fix, ok = row["fix"], row["ok"].lower() in ("y", "yes", "ok", "✓")
        if fix and fix != current["urdu"]:
            if current["kind"] in ("web", "server", "access") and current["english"]:
                diffs = L.placeholder_differences(current["english"], fix) if current["kind"] == "web" else \
                    ([] if sorted(re.findall(r"\{\{[^}]*\}\}|\{[A-Za-z_][\w.]*\}", current["english"])) == sorted(re.findall(r"\{\{[^}]*\}\}|\{[A-Za-z_][\w.]*\}", fix)) else ["placeholders differ"])
                if diffs:
                    problems.append(f"{where}: {'; '.join(diffs)}")
                    continue
            changes.append((current, fix))
            marks.append((current, True, row["comment"]))
        elif fix or ok:
            marks.append((current, False, row["comment"]))
    if problems:
        for p in problems:
            print("PROBLEM:", p)
        print(f"nothing was imported ({len(problems)} problems)")
        return 1
    # work out every file's new text first, then write: a problem in any file writes nothing at all
    by_file = {}
    for current, fix in changes:
        by_file.setdefault(current["where"][1], []).append((current, fix))
    outputs = {}
    for file, items in by_file.items():
        if file.endswith(".g.json"):
            print(f"PROBLEM: {rel(file)} is generated: change the text in its source (for example the settings.yaml of the module) and run the generator")
            return 1
        raw = open(file, encoding="utf-8").read()
        if items[0][0]["where"][0] == "catalogue":
            data = json.loads(raw)
            for current, fix in items:
                data[current["where"][2]] = fix
            text = json.dumps(data, ensure_ascii=False, indent=indent_of(raw)) + ("\n" if raw.endswith("\n") else "")
            if json.loads(text) != data:
                raise SystemExit(f"cannot rewrite {file}")
        else:
            text = raw
            by_old = {}
            for current, fix in items:
                by_old.setdefault(current["urdu"], set()).add(fix)
            for old, fixes in by_old.items():
                literal = json.dumps(old, ensure_ascii=False)
                found = text.count(literal)
                same = sum(1 for r in index.values() if r["where"][1] == file and r["urdu"] == old and r["where"][0] == "access")
                changed_same = sum(1 for c, _ in items if c["urdu"] == old)
                if len(fixes) != 1 or found != same or same != changed_same:
                    print(f"PROBLEM: the Urdu text {old[:40]!r} appears {found} times in {rel(file)} and is not corrected the same way everywhere; edit it by hand")
                    return 1
                text = text.replace(literal, json.dumps(next(iter(fixes)), ensure_ascii=False))
        outputs[file] = text
    for file, text in outputs.items():
        with open(file, "w", encoding="utf-8", newline="") as f:
            f.write(text)
    side = os.path.join(L.ROOT, SIDECAR)
    record = reviewed()
    for current, changed, comment in marks:
        entry = {"date": date, "reviewer": reviewer, "changed": changed}
        if comment:
            entry["comment"] = comment
        record.setdefault(current["file"], {})[current["key"]] = entry
    os.makedirs(os.path.dirname(side), exist_ok=True)
    with open(side, "w", encoding="utf-8", newline="") as f:
        json.dump({"_note": "Urdu texts a named native reviewer has read (slice S1.19a, R-062). Written only by tools/i18n-review/i18n_review.py import.",
                   "reviewedKeys": {k: dict(sorted(v.items())) for k, v in sorted(record.items())}}, f, ensure_ascii=False, indent=1)
        f.write("\n")
    print(f"imported: {len(changes)} texts changed, {len(marks)} marked reviewed on {date}")
    return 0


# ------------------------------------------------------------------ self test
def self_test():
    import tempfile
    from openpyxl import load_workbook

    with tempfile.TemporaryDirectory() as root:
        def put(rel_path, data, indent=2):
            p = os.path.join(root, rel_path)
            os.makedirs(os.path.dirname(p), exist_ok=True)
            with open(p, "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False, indent=indent)
                f.write("\n")
            return p
        en = {"a.one": "Save", "a.two": "Hello {name}", "a.three": "{n, plural, one {# day} other {# days}}", "a.four": "Cancel", "a.five": "Close"}
        ur = {"a.one": "محفوظ کریں", "a.two": "ہیلو {name}", "a.three": "{n, plural, one {# دن} other {# دن}}", "a.four": "منسوخ", "a.five": "بند کریں"}
        put("web/packages/i18n/messages/a.en.json", en)
        ur_path = put("web/packages/i18n/messages/a.ur.json", ur)
        put("web/packages/i18n/labels/x.ur.json", {"entities.x": "ایکس"})
        os.makedirs(os.path.join(root, "src"), exist_ok=True)
        L.ROOT = root
        before = {p: open(p, encoding="utf-8").read() for p in [ur_path]}
        out = os.path.join(root, "sheet.xlsx")
        assert export(out, False) == 0
        wb = load_workbook(out)
        ws = wb["Urdu review"]
        rows = {ws.cell(r, 6).value: r for r in range(2, ws.max_row + 1)}
        assert len(rows) == 6, rows
        # the reviewer changes three texts, marks one OK, leaves the rest
        ws.cell(rows["a.one"], 9).value = "محفوظ"
        ws.cell(rows["a.two"], 9).value = "السلام علیکم {name}"
        ws.cell(rows["a.four"], 9).value = "ختم"
        ws.cell(rows["a.five"], 11).value = "Y"
        ok_sheet = os.path.join(root, "reviewed.xlsx")
        wb.save(ok_sheet)
        assert import_sheet(ok_sheet, "Test Reviewer", "2026-12-31") == 0
        after = L.load(ur_path)
        assert after["a.one"] == "محفوظ" and after["a.two"] == "السلام علیکم {name}" and after["a.four"] == "ختم"
        assert after["a.three"] == ur["a.three"] and after["a.five"] == ur["a.five"], "only the three corrected texts change"
        assert open(ur_path, encoding="utf-8").read().count("\n") == before[ur_path].count("\n"), "layout kept"
        side = L.load(os.path.join(root, SIDECAR))["reviewedKeys"]["web/packages/i18n/messages/a.ur.json"]
        assert side["a.one"] == {"date": "2026-12-31", "reviewer": "Test Reviewer", "changed": True}
        assert side["a.five"]["changed"] is False and "a.three" not in side, side
        # a correction that loses a placeholder is refused and nothing is written
        assert import_sheet(out, "Test Reviewer", "2026-12-31") == 1, "the first sheet is now stale"
        fresh = os.path.join(root, "fresh.xlsx")
        assert export(fresh, False) == 0
        wb = load_workbook(fresh)
        ws = wb["Urdu review"]
        rows = {ws.cell(r, 6).value: r for r in range(2, ws.max_row + 1)}
        ws.cell(rows["a.two"], 9).value = "ہیلو"
        ws.cell(rows["a.three"], 9).value = "{n} دن"
        bad = os.path.join(root, "bad.xlsx")
        wb.save(bad)
        snapshot = open(ur_path, encoding="utf-8").read()
        import io
        import contextlib
        buffer = io.StringIO()
        with contextlib.redirect_stdout(buffer):
            assert import_sheet(bad, "Test Reviewer", "2026-12-31") == 1
        assert "Urdu is missing {name}" in buffer.getvalue() and "plural in English and simple in Urdu" in buffer.getvalue(), buffer.getvalue()
        assert open(ur_path, encoding="utf-8").read() == snapshot, "a refused import writes nothing"
    print("i18n review self-test passed")
    return 0


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--self-test", action="store_true")
    sub = ap.add_subparsers(dest="cmd")
    e = sub.add_parser("export")
    e.add_argument("--out", required=True)
    e.add_argument("--only-unreviewed", action="store_true")
    i = sub.add_parser("import")
    i.add_argument("--file", required=True)
    i.add_argument("--reviewer", required=True)
    i.add_argument("--date", default=datetime.date.today().isoformat())
    a = ap.parse_args()
    if a.self_test:
        sys.exit(self_test())
    if a.cmd == "export":
        sys.exit(export(a.out, a.only_unreviewed))
    if a.cmd == "import":
        sys.exit(import_sheet(a.file, a.reviewer, a.date))
    ap.print_help()
