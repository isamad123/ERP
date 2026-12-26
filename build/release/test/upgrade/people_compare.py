#!/usr/bin/env python3
"""Compares what the customer's people saw through the API before and after an upgrade (slice S1.76d; files of `customer.py read`).

  people_compare.py before.json after.json
Every fact of the first file must be in the second with the same value. A newer release may add fields to an answer; those are not a difference. Exit code 4 = something differs.
"""
import json
import sys


def differences(old, new, path=""):
    if isinstance(old, dict) and isinstance(new, dict):
        for key, value in old.items():
            if key not in new:
                yield f"{path}.{key}: gone"
            else:
                yield from differences(value, new[key], f"{path}.{key}")
    elif isinstance(old, list) and isinstance(new, list):
        if len(old) != len(new):
            yield f"{path}: {len(old)} entries before, {len(new)} now"
        for i, (a, b) in enumerate(zip(old, new)):
            yield from differences(a, b, f"{path}[{i}]")
    elif old != new:
        yield f"{path}: {old!r} -> {new!r}"


if __name__ == "__main__":
    before, after = (json.load(open(p, encoding="utf-8")) for p in sys.argv[1:3])
    found = list(differences(before, after))
    pdfs = sum(1 for a, b in zip(before["payslips"], after["payslips"]) if a["pdfSha256"] == b["pdfSha256"])
    print(f"what people see: {len(before['payslips'])} payslips, {pdfs} with exactly the same PDF bytes; {len(found)} differences")
    for line in found[:40]:
        print("  " + line)
    sys.exit(4 if found else 0)
