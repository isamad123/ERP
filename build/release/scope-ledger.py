#!/usr/bin/env python3
"""The scope ledger of Release 1 (slice S1.76d): every requirement of the release with its state and its proof, and the plain list of what is missing.

  python3 build/release/scope-ledger.py            writes docs/release/release-1-requirements.csv and docs/release/release-1-missing.md
  python3 build/release/scope-ledger.py --check    fails when the two files are not what the script would write now
  python3 build/release/scope-ledger.py --self-test

Sources: docs/registers/requirements.csv (release 1.0, 1.1, 1.2 or 1: all of them are Release 1, R-1990; 1.3 is not, R-2503), the test files that name a requirement, and
docs/release/release-1-findings.csv: what was found when a requirement was looked at one by one (state, proof, what is missing, who must act, source; a number in
"first" puts it in the short list at the top).
Rule: a requirement that no test names and nobody looked at is an error, never "done". A test that names a requirement shows that some of it is checked, not that
all of it is built: that is what the findings are for. A finding is judged again in the final round.
"""
import collections
import csv
import io
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
RELEASE = {"1.0", "1.1", "1.2", "1"}
STATES = collections.OrderedDict([
    ("done", "Built, and an automated test names it"),
    ("proved", "Built, and checked by a test that does not name it (looked up by hand)"),
    ("built_no_test", "Built, but no test checks it"),
    ("page_later", "Works and is tested on the server; a web page for it, or for a part of it, comes with Release 1.3 (R-2308)"),
    ("partly", "Partly built: something it asks for is missing or untested"),
    ("mechanism_only", "The program can do it, but it waits for data or a check from outside"),
    ("in_progress", "In an open pull request"),
    ("not_built", "Not built"),
    ("person", "Only a person can fulfil it"),
])
SPAN = re.compile(r"\b(?:FR-)?(?:(HRM|KRN|ADM)-([A-Z]{2,4})|(XM)|(NFR|GHR))-(\d{2,3})(?!\d)((?:\s*(?:,|and|to|/|&)\s*(?:and\s*)?-\d{2,3}(?!\d))*)")


def named(text):
    """The ids a text names: FR-HRM-ATT-23, FR_HRM_ATT_23, ATT list forms with their prefix ("FR-HRM-ATT-23, -25"). A span ("-23 to -34") counts its two ends only."""
    found = set()
    for m in SPAN.finditer(text.replace("_", "-")):
        prefix = f"FR-{m[1]}-{m[2]}-" if m[1] else "FR-XM-" if m[3] else m[4] + "-"
        for n in [m[5], *re.findall(r"-(\d{2,3})", m[6])]:
            found.add(f"{prefix}{int(n):02d}")
    return found


def is_test(path):
    return (path.startswith("tests/") and path.endswith(".cs")) or re.search(r"\.(test|spec)\.tsx?$", path) or (path.startswith("mobile/tests/") and path.endswith(".ts"))


def tracked():
    return subprocess.run(["git", "-C", str(ROOT), "ls-files"], check=True, capture_output=True, text=True).stdout.splitlines()


def read_csv(name):
    with open(ROOT / name, encoding="utf-8", newline="") as f:
        return list(csv.DictReader(f))


def ledger():
    requirements = [r for r in read_csv("docs/registers/requirements.csv") if r["release"] in RELEASE]
    findings = read_csv("docs/release/release-1-findings.csv")
    files = tracked()
    cited = collections.defaultdict(list)
    for path in files:
        if is_test(path):
            for i in named((ROOT / path).read_text(encoding="utf-8", errors="ignore")):
                cited[i].append(path)
    errors, looked = [], {}
    ids = {r["id"] for r in requirements}
    for f in findings:
        if f["id"] in looked:
            errors.append(f"{f['id']}: two findings")
        looked[f["id"]] = f
        if f["id"] not in ids:
            errors.append(f"{f['id']}: not a requirement of Release 1")
        if f["state"] not in STATES or f["state"] == "done":
            errors.append(f"{f['id']}: unknown state {f['state']}")
        if f["state"] not in ("proved",) and not f["missing"]:
            errors.append(f"{f['id']}: says {f['state']} but not what is missing")
        if f["state"] == "page_later" and not (f["proof"] or cited[f["id"]]):
            errors.append(f"{f['id']}: its page comes later, but no test checks the server")
        if f["state"] == "proved" and not f["proof"]:
            errors.append(f"{f['id']}: proved, but no test is given")
        for place in re.findall(r"[\w./-]+\.(?:cs|tsx?|mjs|py|yml|md)(?= ::|;|$)", f["proof"]):
            if "/" in place and place not in files:
                errors.append(f"{f['id']}: {place} is not in the repository")
    out = []
    for r in requirements:
        f, tests = looked.get(r["id"]), sorted(cited[r["id"]])
        if not f and not tests:
            errors.append(f"{r['id']}: no test names it and nobody looked at it")
        shown = "; ".join(tests[:4]) + (f"; and {len(tests) - 4} more" if len(tests) > 4 else "")
        out.append({"id": r["id"], "area": r["area"], "priority": r["priority"], "earlier_release_name": r["release"], "summary": r["summary"], "state": f["state"] if f else "done",
                    "proof": (f["proof"] if f and f["proof"] else shown), "missing": f["missing"] if f else "", "who": f["who"] if f else "", "source": f["source"] if f else "", "first": f["first"] if f else ""})
    return out, errors


def as_csv(rows):
    text = io.StringIO()
    w = csv.DictWriter(text, fieldnames=[c for c in rows[0] if c != "first"], extrasaction="ignore", lineterminator="\n")
    w.writeheader()
    w.writerows(rows)
    return text.getvalue()


def as_missing(rows):
    count = collections.Counter(r["state"] for r in rows)
    must = {"M": "must", "S": "should", "C": "could", "W": "won't"}
    lines = ["# What is missing in Release 1 (first round of the rehearsal)", "",
             "**This is not a statement that the release is ready.** Parts of Release 1 are still being built; the list is made again in the final round.", "",
             "Made by `build/release/scope-ledger.py` from `release-1-findings.csv`: change the findings, not this file. Every requirement with its proof: `release-1-requirements.csv`.", "",
             "## The count", "", "| State | Requirements |", "| --- | --- |"]
    lines += [f"| {text} | {count[s]} |" for s, text in STATES.items()]
    lines += [f"| **All of Release 1** | **{len(rows)}** |", "",
              "\"A test names it\" means that at least part of the requirement is checked automatically. The open points below were found by reading the handoff notes, the register and the code; "
              "a requirement that is not listed can still have a gap nobody has written down.", ""]
    first = sorted((r for r in rows if r["first"]), key=lambda r: int(r["first"]))
    if first:
        lines += ["## Look at these first", ""] + [f"{n}. {r['missing']} ({r['id']}; {r['who']})" for n, r in enumerate(first, 1)] + [""]
    groups = [("not_built", "Not built"), ("in_progress", "Being built (open pull requests)"), ("partly", "Partly built"), ("page_later", "Works on the server; the web page comes with Release 1.3"), ("built_no_test", "Built without a test"),
              ("mechanism_only", "Waits for data or a check from outside"), ("person", "Only a person can do it")]
    for state, title in groups:
        found = [r for r in rows if r["state"] == state]
        if not found:
            continue
        lines += [f"## {title} ({len(found)})", "", "| Requirement | What is missing | Who must act | Source |", "| --- | --- | --- | --- |"]
        for r in sorted(found, key=lambda r: ("MSCW".index(r["priority"]), r["id"])):
            cell = lambda t: t.replace("|", "/").replace("\n", " ")
            lines.append(f"| {r['id']} ({must[r['priority']]}) | {cell(r['missing'])} | {cell(r['who'])} | {cell(r['source'])} |")
        lines.append("")
    return "\n".join(lines).rstrip("\n") + "\n"


def self_test():
    assert named("FR_HRM_ATT_23_30_a_site") == {"FR-HRM-ATT-23"}
    assert named("(FR-HRM-TFA-27 to -29, -31)") == {"FR-HRM-TFA-27", "FR-HRM-TFA-29", "FR-HRM-TFA-31"}
    assert named("NFR-04 and KRN_NTF_07, FR-XM-05") == {"NFR-04", "FR-KRN-NTF-07", "FR-XM-05"}
    assert is_test("web/apps/web/src/a.test.tsx") and not is_test("web/apps/web/src/a.tsx")
    print("self-test passed")


def main():
    if "--self-test" in sys.argv:
        self_test()
        return 0
    rows, errors = ledger()
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    wrong = 0
    for name, text in (("docs/release/release-1-requirements.csv", as_csv(rows)), ("docs/release/release-1-missing.md", as_missing(rows))):
        path = ROOT / name
        if "--check" in sys.argv:
            if not path.exists() or path.read_text(encoding="utf-8") != text:
                print(f"{name} is not up to date: run python3 build/release/scope-ledger.py", file=sys.stderr)
                wrong = 1
        else:
            path.write_text(text, encoding="utf-8")
    count = collections.Counter(r["state"] for r in rows)
    print(f"{len(rows)} requirements: " + ", ".join(f"{s} {count[s]}" for s in STATES if count[s]))
    return wrong


if __name__ == "__main__":
    sys.exit(main())
