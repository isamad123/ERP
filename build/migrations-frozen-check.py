#!/usr/bin/env python3
"""A migration that is on main is frozen: a pull request may add migration files, never change, rename or delete one (CLAUDE.md, "Migrations").

The migrator records each file's checksum, so a changed file makes every database that already ran it refuse the next migrate
(found in S1.74b2: a merged file was extended). One change is allowed: putting a file back exactly as it was first merged.
An added file never carries an earlier date than the newest migration date of the base (S1.80a, R-1890): it would run before the later release's files on a new
database and after them on an updated one, and the two would differ. The first file of a release reaches main only after the release before it has shipped.
Run with --base <ref> (default origin/main); --self-test proves the check fails on a changed and a deleted file. Exit code 1 lists the problems.
"""
import pathlib
import re
import subprocess
import sys
import tempfile


def git(root, *args):
    return subprocess.run(["git", "-C", str(root), *args], check=True, capture_output=True).stdout


def is_migration(path):
    return "/Migrations/" in path and path.endswith(".sql")


def date_of(path):
    match = re.match(r"V(\d{8})\d{4}__", path.rsplit("/", 1)[-1])
    return match.group(1) if match else None


def problems(root, base):
    dates = [date_of(p) for p in git(root, "ls-tree", "-r", "-z", "--name-only", base).decode().split("\0") if is_migration(p)]
    newest = max((d for d in dates if d), default="")
    changed = git(root, "diff", "--name-status", "--no-renames", "-z", f"{base}...HEAD").decode().split("\0")
    found = []
    for status, path in zip(changed[0::2], changed[1::2]):
        if not is_migration(path):
            continue
        if status == "A":
            if date_of(path) and date_of(path) < newest:
                found.append(f"{path}: dated before the newest migrations of {base} ({newest}); name its slice in migration_date_1_2_slices of tools/Erp.CodeGen/codegen-settings.yaml (R-1890)")
            continue
        if status == "M":
            # The oldest commit of the base that added the file holds the content as first merged.
            added = git(root, "log", "--diff-filter=A", "--format=%H", base, "--", path).decode().split()
            if added and git(root, "show", f"{added[-1]}:{path}") == git(root, "show", f"HEAD:{path}"):
                continue
        found.append(f"{path}: {'deleted or renamed' if status == 'D' else 'changed'}; a merged migration is frozen, put the change in a new file")
    return found


def self_test():
    with tempfile.TemporaryDirectory() as folder:
        root = pathlib.Path(folder)
        (root / "src" / "Migrations").mkdir(parents=True)
        one, two = root / "src" / "Migrations" / "V1.sql", root / "src" / "Migrations" / "V2.sql"

        def commit(message):
            git(root, "add", "-A")
            git(root, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "-qm", message)

        git(root, "init", "-q")
        one.write_text("select 1;\n")
        two.write_text("select 2;\n")
        commit("first")
        git(root, "branch", "base")
        (root / "src" / "Migrations" / "V3.sql").write_text("select 3;\n")
        commit("add")
        assert problems(root, "base") == [], "an added file must pass"
        one.write_text("select 1;\nselect 11;\n")
        two.unlink()
        commit("change")
        assert len(problems(root, "base")) == 2, "a changed and a deleted file must fail"
        git(root, "branch", "-f", "base")
        one.write_text("select 1;\n")
        commit("restore")
        assert problems(root, "base") == [], "restoring the first merged content must pass"
        for name in ("V202612120000__kernel__a.sql", "V202612240447__kernel__b.sql"):
            (root / "src" / "Migrations" / name).write_text("select 1;\n")
        commit("two releases")
        git(root, "branch", "-f", "base")
        (root / "src" / "Migrations" / "V202612240001__kernel__c.sql").write_text("select 1;\n")
        commit("same release")
        assert problems(root, "base") == [], "a file of the newest release must pass, whatever its place in it"
        (root / "src" / "Migrations" / "V202611150534__kernel__functions_s1_07_r2.sql").write_text("select 1;\n")
        commit("a revision with the old date")
        assert len(problems(root, "base")) == 1, "a file dated before the newest release must fail"
    print("self-test passed")


if __name__ == "__main__":
    if "--self-test" in sys.argv:
        self_test()
        sys.exit(0)
    base = sys.argv[sys.argv.index("--base") + 1] if "--base" in sys.argv else "origin/main"
    listed = problems(pathlib.Path(__file__).resolve().parent.parent, base)
    if listed:
        print("\n".join(listed))
        sys.exit(1)
    print(f"merged migrations unchanged against {base}")
