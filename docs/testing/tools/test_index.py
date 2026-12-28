#!/usr/bin/env python3
"""Lists the automatic tests of the repository with the requirement ids their names carry.

  test_index.py --out index.json            every test: name as used in the case files, and its requirement ids
C# tests are written `Class.method`, web, phone and browser tests `file :: title` (the form of docs/testing/cases/leave.csv).
"""
import argparse, json, pathlib, re

ROOT = pathlib.Path(__file__).resolve().parents[3]
AREA = r"(?:FR[-_]HRM[-_]|FR[-_]KRN[-_]|FR[-_]ADM[-_])?"
PREFIX = {}
import csv
for r in csv.DictReader(open(ROOT / "docs/registers/requirements.csv", encoding="utf-8")):
    p, n = r["id"].rsplit("-", 1)
    PREFIX.setdefault(p.split("-", 2)[-1] if p.startswith("FR-") and p.count("-") == 2 else p, set()).add(r["id"])


def ids(text):
    """Full ids (FR-HRM-MOB-61, FR_HRM_MOB_61) and the short form of the phone tests (MOB-61, -62)."""
    t = text.replace("_", "-")
    found = set(re.findall(r"(?:FR-(?:HRM|KRN|ADM)-[A-Z]{3,4}-\d+|FR-XM-\d+|GHR-\d+|NFR-\d+)", t))
    for family, area, first, rest in re.findall(r"FR-(HRM|KRN|ADM)-([A-Z]{3,4})-(\d+)((?:,? (?:and )?-\d+)+)", t):
        found |= {f"FR-{family}-{area}-{n}" for n in re.findall(r"-(\d+)", rest)}
    for area, n, rest in re.findall(r"(?<![A-Z-])([A-Z]{3,4})-(\d+)((?:,? (?:and )?-\d+)*)", t):
        for k in [n, *re.findall(r"-(\d+)", rest)]:
            hits = [i for i in PREFIX.get(area, ()) if i.endswith("-" + k)]
            hrm = [i for i in hits if i.startswith("FR-HRM-")] or hits
            found |= set(hrm[:1])
    return sorted(found)


def index():
    out = []
    for f in sorted((ROOT / "tests").rglob("*.cs")):
        if "/obj/" in str(f) or "/bin/" in str(f):
            continue
        text = f.read_text(encoding="utf-8-sig")
        cls = None
        for m in re.finditer(r"^\s*(?:public|internal)[\w\s]*class (\w+)|\[(?:Fact|Theory)[^\n]*\n(?:\s*(?:\[|//)[^\n]*\n)*\s*public (?:async )?(?:Task|void|ValueTask) (\w+)", text, re.M):
            if m[1]:
                cls = m[1]
            elif cls:
                out.append({"test": f"{cls}.{m[2]}", "ids": ids(m[2]), "file": str(f.relative_to(ROOT))})
    for top in ("web/apps/web/src", "web/apps/web/e2e", "web/packages", "mobile/apps/app/src", "mobile/packages"):
        for f in sorted((ROOT / top).rglob("*")):
            if "node_modules" in f.parts or not re.search(r"\.(test|spec)\.tsx?$", f.name):
                continue
            text = f.read_text(encoding="utf-8")
            for m in re.finditer(r"""(?<![\w.])(?:it|test)(?:\.each\([^\n]*?\))?\(\s*(['"`])((?:\\.|(?!\1).)*)\1""", text):
                title = m[2].replace("\\'", "'").replace('\\"', '"')
                out.append({"test": f"{f.relative_to(ROOT)} :: {title}", "ids": ids(title), "file": str(f.relative_to(ROOT))})
    return out


if __name__ == "__main__":
    a = argparse.ArgumentParser(); a.add_argument("--out", required=True); a = a.parse_args()
    t = index()
    pathlib.Path(a.out).write_text(json.dumps(t, ensure_ascii=False, indent=0), encoding="utf-8")
    print(len(t), "tests,", sum(bool(x["ids"]) for x in t), "name a requirement")
