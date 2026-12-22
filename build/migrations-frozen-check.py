#!/usr/bin/env python3
"""A migration that is on main is frozen: a pull request may add migration files, never change, rename or delete one (CLAUDE.md, "Migrations").

The migrator records each file's checksum, so a changed file makes every database that already ran it refuse the next migrate
(found in S1.74b2: a merged file was extended). One change is allowed: putting a file back exactly as it was first merged.
Run with --base <ref> (default origin/main); --self-test proves the check fails on a changed and a deleted file. Exit code 1 lists the problems.
"""
import pathlib
import subprocess
import sys
import tempfile


def git(root, *args):
    return subprocess.run(["git", "-C", str(root), *args], check=True, capture_output=True).stdout


def is_migration(path):
    return "/Migrations/" in path and path.endswith(".sql")


def problems(root, base):
    changed = git(root, "diff", "--name-status", "--no-renames", "-z", f"{base}...HEAD").decode().split("\0")
    found = []
    for status, path in zip(changed[0::2], changed[1::2]):
        if not is_migration(path) or status == "A":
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
