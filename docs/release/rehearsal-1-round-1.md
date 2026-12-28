# Release rehearsal of Release 1: round 1 (2026-12-26, slice S1.76d)

**This round does not say that Release 1 is ready. It is not:** parts are still being built. It proves the tools and finds problems early. The final round runs all of it again on the finished code and writes its own report.

## The answer in short
| Question | Answer in this round |
| --- | --- |
| Does the package build the same twice? | **Yes**, two builds from two copies of the code are the same, byte for byte |
| Does it install on an empty server? | **Yes**, on-premises and SaaS |
| Does a customer survive the upgrade with all data? | **Yes**: in no table was anything of the customer's changed or lost, 19 totals and all 24 payslips are the same afterwards, and the customer can go on working |
| Can we go back? | **Yes, since the repair after the review**: also after an upgrade that failed, and the next upgrade takes the customer again |
| Does an installed phone app go on working? | **Yes** for every function; the app of 2026-12-25 keeps faults that were cured in it a day later |
| Can a customer start with it? | **Not yet.** In this round no screen took a salary (R-2396); the pages have been built since (S1.86, S1.87) and the final round tries them. Statutory values are unchecked, and the outside steps of `go-live-checklist-1.md` are open |

**This report was corrected after the review of 2026-12-26** (`docs/reviews/S1.76d-review.md`). The first version tried the way back only after an upgrade that succeeded. The reviewer let one fail: the customer stayed offline (R-2404). That and
the other findings are repaired, and everything in sections 1 and 2 was run again with the repairs.

## 1. Package and install
| Check | By hand, second time (`2a9630ac`, `1.0.0-rehearsal.2`) | On GitHub's machines (workflow `release`, run 51977358080, `24c6eff2`, `1.0.0-rehearsal.2`) |
| --- | --- | --- |
| Two packages from two clones | identical; SHA-256 `b040297e…2ff` | identical; SHA-256 `d1613442…fb86` (another commit, so another package) |
| Install test on-premises (test licence key) | passed, 15 smoke checks, `0 check(s) failed` | passed |
| Install test SaaS (signature made with a throw-away key) | passed, `0 check(s) failed` | passed |
| Running servers hold no administrator password; a lost key is not replaced | passed | passed |
| Container images | not built | built; the api image was started only to list its tools. **No image has run as a server** |
| Upgrade with data, both ways of hosting | passed (section 2) | passed, with the failed upgrade and the way back |

The commits after `2a9630ac` change documents only. An earlier run (51927751199, `40ab4c88`, `1.0.0-rehearsal.1`) passed with the first form of the rehearsal.
After the merge of #422 a small follow-up repaired R-2408, R-2409 and R-2500 to R-2502; the final round runs with it.

## 2. Upgrade with data
**The old side:** the files of 1.0 (commit `6d591913`, 2026-12-10), packaged and installed as they were. A fictional customer with the Pakistan pack was filled only through the installed program: 9 people signed up from their
e-mails; a role, a list entry, a message text and a letter layout of the customer's own; 12 employees hired with salary, bank account and leave; 61 days of attendance for six of them; leave taken, and one request left waiting; an Urdu letter; two
payroll months calculated, approved by a second person and locked; 24 payslips. *Test-only help:* roles were given in the database, because 1.0 had no other way (CR-210), and three approval settings were switched off to save steps.

**First an upgrade that fails.** Something in the customer's database was put in the way of a late script. The upgrade ran 76 scripts, stopped, and closed the customer. By the runbook the backup was restored and put in service: the old release
served the customer again, with no difference for the people and an unbroken change log. The next upgrade took the customer again.

**Then the upgrade:** about 5 seconds on premises; 20 seconds for one SaaS customer in a fleet run with backup (from the plan to the end, the approval by a second person included). A small customer: the time for a large one is in the load report,
and is measured again by S1.76c.

| Compared before and after | Result |
| --- | --- |
| 249 tables over the columns they had | 229 the same; 20 differ as expected, each named with its reason in `snapshot.py`: they gained rows (permissions, settings, texts, layouts of the new release). The only old rows that differ: six permissions marked retired, and one counter. 0 unexpected |
| What the customer made in those tables (own role and its rights, field rule, list entry, message text, layout) | the same |
| 6 number series | where they stood |
| 19 totals: people, salaries, gross 2,898,750, deductions 54,637, net 2,844,113, leave, attendance minutes, open approvals, change log, files | all the same |
| Fingerprints of the payroll inputs and results | the same |
| 24 payslip PDFs, downloaded again | the same bytes |
| Payslips, leave balance, profile, attendance and letter as people see them | no difference |
| Change log chain | intact |

**Afterwards on the new release:** the waiting leave request was approved, somebody got a raise, a further month was recorded, calculated, approved and locked, payslips made.

**Back, in three ways, each tried in both ways of hosting:**
1. from the failed upgrade (above);
2. after a successful upgrade, under the **old** release: no difference for the people, change log intact, and the next fleet plan takes the customer again;
3. after a successful upgrade while the **new** servers stay: the customer is closed (503), the copy is upgraded by `migrate`, and the people find what they had.

The upgraded customer was also backed up and restored (405 tables the same), and that copy was opened by the program with **copies** of the key store and the file store, the originals out of reach: 36 payslips, the same bytes.

**SaaS order:** one of the customer's people went on reading through the old servers while their database was upgraded: 657 calls, all answered. The rehearsal only reads there; the reviewer also wrote, and locked a payroll month, without an error.
The old background worker ran on the upgraded database for 90 seconds: 6 jobs, none failed. The new server answered a customer that was not upgraded yet with an error (R-2392): so databases first, servers after.

**Does the comparison notice damage?** In every rehearsal 17 kinds of damage are done to a copy, from one payslip changed by 0.01 to a right added to the customer's own role and a number series set back. All 17 were named (R-2405).

## 3. The phone app
| What | Result |
| --- | --- |
| Pinned previous client (the first client of the project), 8 scenarios | passed |
| Frozen calls replayed, with the deliberate breaks that must be noticed | 54 of 54 tests passed |
| App of 2026-12-25 (`e45200f7`): all scenarios of attendance, leave, pay, tasks, profile, learning, requests, exit, workspaces | 56 of 56 passed (the 8 above among them) |
| The same app in the offline matrix | 254 of 327 cases; **the 73 others are the cases that were cured in the app a day later** (customer suspended, locked or read-only, app too old, phone blocked, no licence) |
| Today's app in the offline matrix | runs with every pull request (integration tests, shard 4) |
| A real phone, an emulator | **not run in this round** |

What it means: an old app loses nothing because of the new server, but it keeps its own old fault. After the release, old apps should be asked to update (checklist H9).

## 4. Problems found
| No. | What | State |
| --- | --- | --- |
| R-2396 | **No screen to enter salaries, pay components or one-time payments** | **Built since** (S1.86, S1.87, merged with #454 on the ruling of 2026-12-26), FR-HRM-PAY-02 to -07. The final round checks it (section 7, step 5) |
| R-2392 | New servers cannot serve a customer that is not upgraded; the runbook said they can; `install.sh` upgraded everybody at once | Runbook and `install.sh` corrected; the friendly page instead of an error is product code, reported |
| R-2394, R-2404 | No way to put a restored backup in service; the first script for it left the customer offline after a **failed** upgrade | Repaired and rehearsed; a command with two people is proposed |
| R-2405 | The comparison did not look inside 14 tables, nor at the number series | Repaired; nothing had been lost |
| R-2406 | The installer: settings of running old servers overwritten, administrator passwords handed to the servers, a lost key silently replaced | Repaired |
| R-2408 | The command that copies the change log's seals for every customer finds nobody (the nightly job is not affected) | Fixed after the merge |
| R-2409, R-2500 to R-2502 | Small points of the re-check: a connection lost during the way back, two ways back within a second, an apostrophe in a setting, the settings folder in two documents | Fixed after the merge |
| R-2393 | The backup scripts could not work and were not in the package | Fixed |
| R-2397 | Requirements that are not built and that nobody ruled out | **Ruled on 2026-12-27 (R-2305, R-2503):** two are built now, the others are Release 1.3 |
| R-2400 | The Pakistan pack's rules start on the day of installation | Known (R-962); way round in the checklist |
| R-2401 | The release's own date and notes in the program are old | For the final round |
| R-2395 | The package carried internal papers | Fixed |
| R-2391 | An old release cannot be packaged again without a switch | Runbook |
| R-2402 | The install test could fail by chance | Fixed |
| R-2399 | The pinned previous client is too old to prove much | Replaced after the tag |

## 5. The scope
State on 2026-12-27, after #473 and the rulings of the product owner: the monthly tie-out page (FR-KRN-QAS-02), seven requirements nobody had ruled on and nine ruled out earlier are Release 1.3 (R-2641, R-2305, R-2503). 852 requirements are Release 1. 700 are built and an automated test checks at least part of each; 11 work and are tested on the server, and their web page, or a part of it, is Release 1.3 (R-2308); 1 is built without a test; 116 are partly built;
18 wait for data or a check from outside; 1 is not built, a rule for an AI assistant that has nothing to apply to; 5 can only be done by a person. The list was made by a search, not by trying every function: a gap that nobody wrote down can be missing from it.
Lists: `release-1-missing.md` (plain words), `release-1-requirements.csv` (each with its proof).

## 6. What this round did not do
Container images running as servers, emulator and real phone, the load test (S1.76c), a large customer's upgrade, an upgrade with location data, tasks or recruitment (1.0 had none), a customer with
test copies, going back days after the backup (the daily check of the change log then reports those days: R-2404), a customer whose people write while their database is upgraded (tried by the reviewer, not part of the script).

## 7. For the final round
1. `git clone` the final `main` twice, package both, compare; or start the workflow `release` with the version, which also builds the images and runs the upgrade rehearsal in both profiles.
2. Look at every line `upgrade-test.sh` reports as unexpected: either a fault, or a new line in `EXPECTED` with its reason.
3. `cd mobile && pnpm assurance`, and once with `--client` of the oldest app that may still connect. Then `pnpm contract:record --release 1.1` on the released commit (R-1974), and the tag.
4. Go through `release-1-findings.csv` line by line, run `scope-ledger.py`, then the checklist, part J first.
5. **Give a salary through the web pages only** (S1.86, S1.87): pay components, a structure, an employee's salary, a raise, a one-time payment, then a payroll month with them. In this round `customer.py` entered them through the programming interface, so this round says nothing about the pages.
6. **Walk through the daily tasks of each role** on the pages, with the shipped roles only: `role-walk-1.md`. It comes after the last part is merged and before the load test and the signing.
