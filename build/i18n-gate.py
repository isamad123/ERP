#!/usr/bin/env python3
"""English and Urdu completeness gate (slice S1.19a, Q4: no allowance list; CR-075).

Fails (exit 1) naming each key when:
  * a web or server catalogue has an English text without an Urdu text, or the reverse, or an empty text;
  * ICU placeholders, plural or select branches differ between English and Urdu, or either text is not valid ICU;
  * a notification event, product document template, option, setting, workflow or other Access entry has an English text and
    no Urdu text (or the reverse, or different object keys, or different {placeholders});
  * a catalogue file exists for one language only.
Warns (does not fail) when an Urdu text uses a word the glossary lists under "Avoid" (docs/glossary/ur.md).

  python3 build/i18n-gate.py [--self-test] [--report <file.json>] [--quiet]
The report holds the completeness per catalogue that the Languages screen shows. Standard library only.
"""
import argparse
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import i18n_lib as L  # noqa: E402

LANGS = ["en", "ur"]
PLACEHOLDER = re.compile(r"\{\{[^}]*\}\}|\{[A-Za-z_][\w.]*\}")
# Web texts are ICU messages (react-intl). Server texts, notification texts and template names only replace {name}
# (`serverText`, the notification renderer), so a literal brace is allowed there and only the names are compared.


def rel(p):
    return os.path.relpath(p, L.ROOT).replace(os.sep, "/")


def module_of_server(name):
    """`Platform/Erp.Kernel.Contracts/Numbering/Localization/numbering` -> `numbering`."""
    return name.replace("\\", "/").split("/")[-1]


def check_pair(kind, name, en_path, ur_path, failures, report):
    module = module_of_server(name) if kind == "server" else name
    row = {"kind": kind, "module": module, "name": name, "total": 0, "ur": 0, "problems": 0}
    if not en_path or not ur_path or not os.path.exists(en_path) or not os.path.exists(ur_path):
        failures.append(f"{kind} {name}: the catalogue exists for one language only ({rel(en_path or ur_path)})")
        row["problems"] += 1
        report.append(row)
        return
    en, ur = L.texts(L.load(en_path)), L.texts(L.load(ur_path))
    row["total"] = len(en)
    for key in sorted(en):
        if not en[key].strip():
            failures.append(f"{kind} {name}: {key}: empty English text")
            row["problems"] += 1
        if key not in ur or not ur[key].strip():
            failures.append(f"{kind} {name}: {key}: no Urdu text ({rel(ur_path)})")
            row["problems"] += 1
            continue
        row["ur"] += 1
        for d in differences(kind, en[key], ur[key]):
            failures.append(f"{kind} {name}: {key}: {d}")
            row["problems"] += 1
    for key in sorted(set(ur) - set(en)):
        failures.append(f"{kind} {name}: {key}: Urdu text without an English text ({rel(ur_path)})")
        row["problems"] += 1
    report.append(row)


def template_placeholders(text):
    return sorted(PLACEHOLDER.findall(text))


def differences(kind, english, urdu):
    if kind == "web":
        return L.placeholder_differences(english, urdu)
    a, b = template_placeholders(english), template_placeholders(urdu)
    return [] if a == b else [f"placeholders differ: English {a}, Urdu {b}"]


def check_access(path, failures, report):
    base = os.path.basename(path)
    kind = "notifications" if base == "notification-events.json" else "documents" if base == "templates.json" else "configuration"
    owner = "kernel" if "/Platform/" in rel(path) or rel(path).startswith("src/Platform") else "hrm"
    row = {"kind": kind, "module": owner, "name": rel(path), "total": 0, "ur": 0, "problems": 0}
    for trail, en, ur, _node in L.access_pairs(path):
        where = f"{rel(path)}: {' / '.join(trail)}"
        pairs = [(where, en, ur)]
        if isinstance(en, dict):
            if not isinstance(ur, dict):
                failures.append(f"access {where}: no Urdu texts")
                row["total"] += len(en)
                row["problems"] += 1
                continue
            pairs = []
            for k in sorted(set(en) | set(ur)):
                pairs.append((f"{where} / {k}", en.get(k), ur.get(k)))
        for w, e, u in pairs:
            if e is None:
                failures.append(f"access {w}: Urdu text without an English text")
                row["problems"] += 1
                continue
            if not isinstance(e, str):
                continue
            row["total"] += 1
            if not isinstance(u, str) or not u.strip():
                failures.append(f"access {w}: no Urdu text")
                row["problems"] += 1
                continue
            row["ur"] += 1
            for d in differences("access", e, u):
                failures.append(f"access {w}: {d}")
                row["problems"] += 1
    if row["total"]:
        report.append(row)


def check_templates(path, failures):
    """A product document template that is a letter, payslip or e-mail has a name in both languages and, for the sample
    letters, one template body per language (the template code names the language-neutral template; the body is by
    language in the `language` column), so a template with an English body needs an Urdu sibling."""
    data = L.load(path)
    templates = data.get("templates") if isinstance(data, dict) else None
    if not templates:
        return
    by_code = {}
    for t in templates:
        if t.get("kind") == "bank_file":
            continue  # a machine layout (CSV or fixed width) has no language of its own; only its name is bilingual
        by_code.setdefault(t.get("code"), set()).add(t.get("language"))
    for code, langs in sorted(by_code.items()):
        for lang in LANGS:
            if lang not in langs:
                failures.append(f"template {rel(path)}: {code}: no {lang} body (a product template needs both languages)")


def glossary_warnings():
    """Urdu texts whose English text contains a glossary term (whole word, plural s allowed) and that use a word of the
    term's Avoid column. Warnings only: the glossary is the reviewer's to change (Q8)."""
    path = os.path.join(L.ROOT, "docs", "glossary", "ur.md")
    if not os.path.exists(path):
        return []
    rules = []
    with open(path, encoding="utf-8") as f:
        for line in f:
            cells = [c.strip() for c in line.strip().strip("|").split("|")]
            if len(cells) < 6 or cells[0].lower() == "english term" or set(cells[0]) <= set("-: "):
                continue
            variants = [v.strip().strip("`") for v in re.split(r"[،,;]", cells[2]) if v.strip().strip("`") not in ("", "-", "—", "none")]
            if variants:
                rules.append((cells[0], cells[1], variants))
    out = []
    if not rules:
        return out
    pairs = []
    for name, en, ur in L.web_catalogues() + L.mobile_catalogues() + L.server_catalogues():
        if en and ur and os.path.exists(en) and os.path.exists(ur):
            e, u = L.texts(L.load(en)), L.texts(L.load(ur))
            pairs += [(rel(ur), k, e[k], u[k]) for k in e if k in u]
    for term, preferred, variants in rules:
        english = re.compile(r"(?<![A-Za-z])" + re.escape(term) + r"s?(?![A-Za-z])", re.I)
        for variant in variants:
            urdu = re.compile(r"(?<![\w\u0600-\u06FF])" + re.escape(variant) + r"(?![\w\u0600-\u06FF])")
            for file, key, e, u in pairs:
                if english.search(e) and urdu.search(u):
                    out.append(f"glossary: {file}: {key}: uses '{variant}' for '{term}'; the glossary term is '{preferred}'")
    return out


def run(report_path, quiet, report_only=False):
    failures, report = [], []
    for name, en, ur in L.web_catalogues():
        check_pair("web", name, en, ur, failures, report)
    for name, en, ur in L.mobile_catalogues():
        check_pair("mobile", name, en, ur, failures, report)
    for name, en, ur in L.server_catalogues():
        check_pair("server", name, en, ur, failures, report)
    for name, path in L.label_catalogues():
        urdu = L.texts(L.load(path))
        empty = [k for k, v in urdu.items() if not v.strip()]
        for k in empty:
            failures.append(f"labels {name}: {k}: empty Urdu label")
        report.append({"kind": "labels", "module": name, "name": name, "total": len(urdu), "ur": len(urdu) - len(empty), "problems": len(empty)})
    for path in L.access_files():
        check_access(path, failures, report)
        if os.path.basename(path) == "templates.json":
            check_templates(path, failures)
    warnings = glossary_warnings()
    if report_path:
        os.makedirs(os.path.dirname(os.path.abspath(report_path)), exist_ok=True)
        with open(report_path, "w", encoding="utf-8") as f:
            json.dump({"languages": LANGS, "catalogues": report}, f, ensure_ascii=False, indent=1)
            f.write("\n")
    total = sum(r["total"] for r in report)
    done = sum(r["ur"] for r in report)
    if not quiet:
        for w in warnings[:50]:
            print("warning:", w)
        if len(warnings) > 50:
            print(f"warning: ... and {len(warnings) - 50} more glossary warnings")
    for f in failures:
        print("FAIL:", f)
    print(f"i18n gate: {len(report)} catalogues, {total} texts, Urdu present for {done}; "
          f"{len(failures)} failures, {len(warnings)} glossary warnings")
    return 0 if report_only else (1 if failures else 0)


def self_test():
    """The gate must catch each kind of gap (acceptance: removing a key, a different placeholder, a missing event text)."""
    import tempfile
    sig = L.icu_signature
    assert sig("Hello {name}")[0] == {"name": ("simple", ())}
    assert sig("{n, plural, one {# day} other {# days}}")[0]["n"] == ("plural", ("one", "other"))
    assert not L.placeholder_differences("Hi {name}", "ہیلو {name}")
    assert L.placeholder_differences("Hi {name}", "ہیلو {nam}")
    assert L.placeholder_differences("Hi {name}", "ہیلو")
    assert L.placeholder_differences("{n, plural, one {# day} other {# days}}", "{n} دن")
    assert not L.placeholder_differences("{n, plural, one {# day} other {# days}}", "{n, plural, =0 {کوئی نہیں} other {# دن}}")
    assert L.placeholder_differences("{n, plural, one {a} }", "x")  # no other branch
    assert not L.placeholder_differences("It''s '{x}' {name}", "'{x}' {name}")
    assert differences("server", "Each { in {name}", "{nam}") and not differences("server", "Each { needs }", "ہر { کے ساتھ }")
    with tempfile.TemporaryDirectory() as d:
        en, ur = os.path.join(d, "a.en.json"), os.path.join(d, "a.ur.json")
        with open(en, "w", encoding="utf-8") as f:
            json.dump({"k.one": "Hi {name}", "k.two": "Two"}, f)
        with open(ur, "w", encoding="utf-8") as f:
            json.dump({"k.one": "ہیلو {nom}"}, f)
        failures = []
        check_pair("web", "a", en, ur, failures, [])
        assert any("k.one" in x and "missing {name}" in x for x in failures), failures
        assert any("k.two" in x and "no Urdu text" in x for x in failures), failures
    print("i18n gate self-test passed")
    return 0


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--self-test", action="store_true")
    ap.add_argument("--report")
    ap.add_argument("--quiet", action="store_true")
    ap.add_argument("--report-only", action="store_true", help="write the report and exit 0 (the web build; CI runs the gate itself)")
    a = ap.parse_args()
    sys.exit(self_test() if a.self_test else run(a.report, a.quiet, a.report_only))
