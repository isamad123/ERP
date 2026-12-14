"""Shared reading of the product's text catalogues (slice S1.19a). Standard library only.

A catalogue is one of:
  web      web/packages/i18n/messages/<name>.{en,ur}.json (core texts are en.json and ur.json)
  server   src/**/Localization/<name>.{en,ur}.json
  labels   web/packages/i18n/labels/<module>.ur.json (Urdu only; English comes from the generator)
  access   {"en": ..., "ur": ...} pairs inside src/**/Access/*.json (notification events, templates, options, settings,
           workflow, jobs, roles ...), addressed by their path inside the file.
"""
import json
import os
import re

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
SKIP_DIRS = {"bin", "obj", "node_modules", ".git"}


def load(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def walk(base, accept):
    for dirpath, dirnames, filenames in os.walk(base):
        dirnames[:] = [d for d in dirnames if d not in SKIP_DIRS]
        for name in sorted(filenames):
            full = os.path.join(dirpath, name)
            if accept(full):
                yield full


def texts(data):
    """The string entries of a catalogue (keys starting with an underscore are notes)."""
    return {k: v for k, v in data.items() if not k.startswith("_") and isinstance(v, str)}


# ---------------------------------------------------------------- ICU placeholders
def icu_signature(message):
    """(arguments, errors): arguments maps a name to its type ('simple', 'plural', 'select', ...) and, for plural and
    select, the branch selectors. Apostrophe quoting is honoured the way ICU does: '{' starts a quoted run."""
    errors = []
    args = {}
    n = len(message)

    def parse(i, in_branch):
        out = []
        while i < n:
            c = message[i]
            if c == "'":
                if i + 1 < n and message[i + 1] == "'":
                    i += 2
                    continue
                if i + 1 < n and message[i + 1] in "{}<":
                    j = message.find("'", i + 1)
                    i = n if j < 0 else j + 1
                    continue
                i += 1
            elif c == "{":
                i = argument(i + 1)
            elif c == "}":
                if in_branch:
                    return i
                errors.append("unbalanced }")
                i += 1
            else:
                i += 1
        return i

    def argument(i):
        j = i
        while j < n and message[j] not in ",}":
            j += 1
        name = message[i:j].strip()
        if not name:
            errors.append("empty argument")
        if j >= n:
            errors.append("unclosed {")
            return n
        if message[j] == "}":
            args.setdefault(name, ("simple", ()))
            return j + 1
        k = j + 1
        m = k
        while m < n and message[m] not in ",}":
            m += 1
        kind = message[k:m].strip()
        if kind in ("plural", "select", "selectordinal"):
            if m >= n or message[m] != ",":
                errors.append(f"{name}: no branches")
                return n
            i2 = m + 1
            selectors = []
            while True:
                while i2 < n and message[i2].isspace():
                    i2 += 1
                if i2 >= n:
                    errors.append(f"{name}: unclosed {{")
                    return n
                if message[i2] == "}":
                    i2 += 1
                    break
                s = i2
                while i2 < n and not message[i2].isspace() and message[i2] != "{":
                    i2 += 1
                selector = message[s:i2]
                if selector.startswith("offset:"):
                    continue
                while i2 < n and message[i2].isspace():
                    i2 += 1
                if i2 >= n or message[i2] != "{":
                    errors.append(f"{name}: selector {selector} has no text")
                    return n
                selectors.append(selector)
                end = parse(i2 + 1, True)
                if end >= n:
                    errors.append(f"{name}: unclosed branch {selector}")
                    return n
                i2 = end + 1
            if kind != "select" and "other" not in selectors:
                errors.append(f"{name}: no 'other' branch")
            if kind == "select" and "other" not in selectors:
                errors.append(f"{name}: no 'other' branch")
            args[name] = (kind, tuple(sorted(selectors)))
            return i2
        # number, date, time: format may follow
        end = m
        depth = 1
        while end < n and depth:
            if message[end] == "{":
                depth += 1
            elif message[end] == "}":
                depth -= 1
            end += 1
        args.setdefault(name, (kind, ()))
        return end

    parse(0, False)
    for tag in re.findall(r"</?([A-Za-z][\w-]*)\s*/?>", message):
        args.setdefault("<" + tag + ">", ("tag", ()))
    return args, errors


def placeholder_differences(english, urdu):
    """Human sentences describing how the Urdu text's placeholders differ from the English one (empty when they match).
    Plural branches may differ in their selectors (Urdu and English both use one/other, but =0 may be added), except for
    select, whose branches must match; plural needs 'other' in both."""
    a, ea = icu_signature(english)
    b, eb = icu_signature(urdu)
    out = [f"English text is not valid ICU: {e}" for e in ea] + [f"Urdu text is not valid ICU: {e}" for e in eb]
    for name in sorted(set(a) | set(b)):
        if name not in b:
            out.append(f"Urdu is missing {{{name}}}")
        elif name not in a:
            out.append(f"Urdu has {{{name}}} which English does not")
        elif a[name][0] != b[name][0]:
            out.append(f"{{{name}}} is {a[name][0]} in English and {b[name][0]} in Urdu")
        elif a[name][0] == "select" and a[name][1] != b[name][1]:
            out.append(f"{{{name}}} select branches differ")
    return out


# ---------------------------------------------------------------- catalogue discovery
def web_catalogues():
    """[(name, en_path, ur_path)]"""
    base = os.path.join(ROOT, "web", "packages", "i18n", "messages")
    names = set()
    for f in os.listdir(base):
        m = re.match(r"^(.*?)\.?(en|ur)\.json$", f)
        if m:
            names.add(m.group(1) or "core")
    out = []
    for n in sorted(names):
        stem = "" if n == "core" else n + "."
        out.append((n, os.path.join(base, stem + "en.json"), os.path.join(base, stem + "ur.json")))
    return out


def mobile_catalogues():
    """[(name, en_path, ur_path)] of the mobile workspace (slice S1.65a): mobile/packages/i18n/messages, same naming as web."""
    base = os.path.join(ROOT, "mobile", "packages", "i18n", "messages")
    if not os.path.isdir(base):
        return []
    names = set()
    for f in os.listdir(base):
        m = re.match(r"^(.*?)\.?(en|ur)\.json$", f)
        if m:
            names.add(m.group(1) or "core")
    out = []
    for n in sorted(names):
        stem = "" if n == "core" else n + "."
        out.append((n, os.path.join(base, stem + "en.json"), os.path.join(base, stem + "ur.json")))
    return out


def server_catalogues():
    base = os.path.join(ROOT, "src")
    out = {}
    for p in walk(base, lambda f: os.path.dirname(f).endswith("Localization") and re.search(r"\.(en|ur)\.json$", f)):
        stem = re.sub(r"\.(en|ur)\.json$", "", p)
        out.setdefault(stem, {})[p[-7:-5]] = p
    return [(os.path.relpath(stem, base), d.get("en"), d.get("ur")) for stem, d in sorted(out.items())]


def label_catalogues():
    base = os.path.join(ROOT, "web", "packages", "i18n", "labels")
    return [(os.path.basename(p)[:-8], p) for p in walk(base, lambda f: f.endswith(".ur.json"))]


def access_files():
    base = os.path.join(ROOT, "src")
    return list(walk(base, lambda f: os.sep + "Access" + os.sep in f and f.endswith(".json")))


def access_pairs(path):
    """Yields (json_path, english, urdu, node) for every {'en': ..., 'ur': ...} pair in an Access file. A text pair holds
    strings; a structured pair (for example notification texts with title and body) holds objects, compared by key."""
    data = load(path)

    def rec(node, trail):
        if isinstance(node, dict):
            if "en" in node and isinstance(node["en"], (str, dict)):
                yield trail, node.get("en"), node.get("ur"), node
            else:
                for k, v in node.items():
                    yield from rec(v, trail + [str(k)])
        elif isinstance(node, list):
            for i, v in enumerate(node):
                label = None
                if isinstance(v, dict):
                    label = v.get("code") or v.get("key") or v.get("id") or v.get("name") if isinstance(v.get("name"), str) else (v.get("code") or v.get("key") or v.get("id"))
                yield from rec(v, trail + [str(label) if label else f"[{i}]"])

    yield from rec(data, [])
