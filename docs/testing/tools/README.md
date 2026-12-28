# Notes for whoever writes the next chapters and test cases

Written on 28 December 2026 after the chapters "Attendance, shifts, sites and field work" and "Organisation and employee records".
Everything here is about an invented test company on a throwaway installation. Passwords in the scripts are invented and open nothing else.

## What is where

| Path | What it is |
| --- | --- |
| `docs/testing/tools/make_cases.py` | Makes the `.xlsx` and `.csv` of a chapter from a source; `--check` writes nothing |
| `docs/testing/tools/source/*.py` | One source per chapter: `CASES`, `GAPS`, `PARTIAL`, `EXPECTED_FAIL`, `HOWTO` |
| `docs/testing/tools/run/` | Scripts that install the product and talk to it as each person |

## Install the product (about 20 minutes)

1. Local PostgreSQL 16 on port 5432 with user and password `postgres` (see `CLAUDE.md`, Commands).
2. `export ERP_TEST_DIR=<an empty folder outside the repository>`.
3. Make the release package with version `1.0.0-test` (`build/release/package.sh`, runbook `docs/runbooks/release-and-install.md`) and unpack it to `$ERP_TEST_DIR/rel/erp-1.0.0-test`.
4. `bash setup.sh`, then `bash prov.sh`. They follow `build/release/test/install-test.sh`: keys, mail sink, virus-scanner stand-in, both hosts, the Pakistan pack and the customer `sample` with an enterprise licence plus field tasks, relations, recruitment, trails, phone apps and segregation of duties.
5. `python3 people.py`, `people2.py`, `org.py`, `hire.py`: sixteen people with shipped roles only, places, units, a pay group and nine employees. Dates in them are those of December 2026: change them.

| Script | Use |
| --- | --- |
| `lib.py` | `c(who, method, path, body)` calls as a person and gives (status, answer); `say()` turns an answer into words with the server's own texts; `approve()` decides a workflow task, `held()` a change that waits for a second person; `setting()` changes a setting with both administrators; `sql()` reads the database; `phone()` and `mp()` play the phone |
| `hosts.sh <seconds>` | Restarts database, API and worker with the clock moved forward (0 = real time; needs `libfaketime`) |
| `enrol.py <who> ...` | Sets up the second sign-in step, needed for privileged roles when the clock is more than 7 days ahead |
| `pages.js <who> '/path\|picture\|b:Button\|tab:Tab'` | Opens pages as a person, prints their text, the failed calls, and saves a picture; environment `N` characters, `D` delay. Needs a folder `shots` |
| `menu.py p <permission>` | Which shipped roles hold a permission; without arguments every menu entry with its roles (run from the repository root) |
| `expand.py` | Turns `~Class:part` and `@file.test.tsx:part` into full names of automatic tests |

## Traps

- The container pauses. Afterwards PostgreSQL, the hosts, the mail sink and the scanner are gone: `bash hosts.sh 0`, start the two helpers again as in `setup.sh` (mails belong in `$ERP_TEST_DIR/inst/mails`), delete `tokens.json`.
- Delete `tokens.json` after every change of the clock.
- With a moved clock, making a company and printing PDFs fail. That is the test tool, not the product. Do those on real time; for PDFs point `Pdf__ChromiumPath` in `api.env` and `worker.env` to `chrome.sh`.
- Before moving the clock: `pg_dump -Fc`. Going back: stop the hosts, end the connections, `pg_restore -d postgres -C --clean`. Without `-C` the partitioned tables make hundreds of errors.
- The pages run on plain http here. `crypto.randomUUID` is then missing in the browser; `pw.js` puts a stand-in in. An error about it is not a fault of the product.
- A page can fail although every call of the server works. Always do the main task of a function once by typing and clicking on the page. The worst differences of both chapters were found only like that.
- Look for long internal numbers on pages, for fields that cannot be filled in, and for fields the server knows but no page offers (compare the request class with the form).
- Approve your own test requests with the right person: `sana` and `omar` are the two HR administrators, `tariq` and `amna` the two tenant administrators.
- Start HTTP calls that should meet at the same moment from two threads with tokens fetched beforehand.

## The document

1. Create it with all sections as pending blocks, then fill them one by one. Copy the form of the finished chapters: overview, functions with eleven headings, differences by group, good to know, each requirement at a glance, what could not be checked, test cases.
2. Pictures last: upload the file to the document, make a blob from it, insert a figure. Screenshots at double scale.
3. A link inside the document goes into a small insert of its own; in a large replacement it is refused.
4. Export the text at the end and check: every difference is mentioned, every number is the same in the overview, the tables and the cases file.
5. Check the names of settings, buttons and menus against the message files. Several were wrong at first.

## Cases

- Titles must be unique in a chapter. `EXPECTED_FAIL` names cases by title.
- Every function has at least one normal, one wrong-input and one no-right case; balances, approvals and money also limits and simultaneous use.
- Base data describes a company that a tester can build. Use a person only in the role the base data gives.
- An access or security fault never goes into a case, the document, a commit or this file: only into the message to the coordinator.
- Commit only `docs/testing/*`, with `[skip ci]`.
