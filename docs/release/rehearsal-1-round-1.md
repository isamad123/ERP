# Release rehearsal of Release 1: round 1 (2026-12-26, slice S1.76d)

**This round does not say that Release 1 is ready. It is not:** parts are still being built. It proves the tools and finds problems early. The final round runs all of it again on the finished code and writes its own report.

## The answer in short
| Question | Answer in this round |
| --- | --- |
| Does the package build the same twice? | **Yes**, two builds from two copies of the code are the same, byte for byte |
| Does it install on an empty server? | **Yes**, on-premises and SaaS |
| Does a customer survive the upgrade with all data? | **Yes**: every table, 19 totals and all 24 payslips are the same afterwards, and the customer can go on working |
| Can we go back? | **Yes**: the backup taken before the upgrade was restored and put in service under the old release |
| Does an installed phone app go on working? | **Yes** for every function; the app of 2026-12-25 keeps faults that were cured in it a day later |
| Can a customer start with it? | **No.** There is no screen for salaries yet (R-2396; being built as S1.86), statutory values are unchecked, and the outside steps of `go-live-checklist-1.md` are open |

## 1. Package and install
Code: `64522fb3` (branch of this slice on `main` of 2026-12-26, `c0526711`); version name `1.0.0-rehearsal.1`. By hand on one Linux machine with a new PostgreSQL 16 server for each run.
| Check | Result |
| --- | --- |
| Two packages from two clones | identical; SHA-256 `8efd8b38…1ee18` |
| Install test on-premises (test licence key) | passed, 15 smoke checks, `0 check(s) failed` |
| Install test SaaS (signature made with a throw-away key) | passed, `0 check(s) failed` |
| Container images, and the same steps on GitHub's machines | **not run**: the workflow `release` is started by the coordinator |

## 2. Upgrade with data
**The old side:** the files of 1.0 (commit `6d591913`, 2026-12-10), packaged and installed as they were. A fictional customer with the Pakistan pack was filled only through the installed program: 9 people signed up from their
e-mails; 12 employees hired with salary, bank account and leave; 61 days of attendance for six of them; leave taken, and one request left waiting; an Urdu letter; two payroll months calculated, approved by a second person
and locked; 24 payslips. *Test-only help:* roles were given in the database, because 1.0 had no other way (CR-210), and three approval settings were switched off to save steps.

**The upgrade:** 75 database scripts; about 6 seconds on premises; about 35 seconds for two SaaS customers in a fleet run with backups (canary first, start approved by a second person). A small customer: the time for a large one
is in the load report, and is measured again by S1.76c.

| Compared before and after | Result |
| --- | --- |
| 249 tables over the columns they had | 229 the same; 20 differ as expected, each named with its reason in `snapshot.py` (new permissions, settings, texts, layouts); 0 unexpected |
| 19 totals: people, salaries, gross 2,898,750, deductions 54,637, net 2,844,113, leave, attendance minutes, open approvals, change log, files | all the same |
| Fingerprints of the payroll inputs and results | the same |
| 24 payslip PDFs, downloaded again | the same bytes |
| Payslips, leave balance, profile, attendance and letter as people see them | no difference |
| Change log chain | intact |

**Afterwards on the new release:** the waiting leave request was approved, somebody got a raise, a further month was recorded, calculated, approved and locked, payslips made.

**Back:** the backup taken before the upgrade was restored (249 tables match, and match what was written down); the upgraded customer was backed up and restored (403 tables). Then the first copy was put in service and **the old
release ran on it**, with no difference for the people.

**SaaS order:** the old servers served the customers before, during and after the run without a difference. The new server answered a customer that was not upgraded yet with an error (R-2392): so databases first, servers after.
The old background worker also ran on the upgraded database for 90 seconds: 8 jobs, none failed.

**Does the comparison notice damage?** Tried on a copy: one payslip result changed by 0.01, one leave entry removed, one old setting changed. Each was reported by name and stopped the check.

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
| R-2396 | **No screen to enter salaries, pay components or one-time payments** | **Open.** The product owner ruled on 2026-12-26 that they are built for Release 1: slice S1.86, FR-HRM-PAY-02 to -07. The final round checks it (section 7, step 5) |
| R-2392 | New servers cannot serve a customer that is not upgraded; the runbook said they can; `install.sh` upgraded everybody at once | Runbook and `install.sh` corrected; the friendly page instead of an error is product code, reported |
| R-2394 | No way to put a restored backup in service | Script and runbook added; a command with two people is proposed |
| R-2393 | The backup scripts could not work and were not in the package | Fixed |
| R-2397 | Requirements that are not built and that nobody ruled out | List for the product owner |
| R-2400 | The Pakistan pack's rules start on the day of installation | Known (R-962); way round in the checklist |
| R-2401 | The release's own date and notes in the program are old | For the final round |
| R-2395 | The package carried internal papers | Fixed |
| R-2391 | An old release cannot be packaged again without a switch | Runbook |
| R-2402 | The install test could fail by chance | Fixed |
| R-2399 | The pinned previous client is too old to prove much | Replaced after the tag |

## 5. The scope
869 requirements are Release 1. 670 are built and an automated test checks at least part of each; 1 is built without a test; 142 are partly built; 18 wait for data or a check from outside; 13 are in open pull requests; 20 are
not built; 5 can only be done by a person. The list was made by a search, not by trying every function: a gap that nobody wrote down can be missing from it.
Lists: `release-1-missing.md` (plain words), `release-1-requirements.csv` (each with its proof).

## 6. What this round did not do
GitHub's machines, container images, emulator and real phone, the load test (S1.76c), the security review (S1.76b), a large customer's upgrade, an upgrade with location data, tasks or recruitment (1.0 had none), a customer with
test copies, going back after the customer had worked for days on the new release.

## 7. For the final round
1. `git clone` the final `main` twice, package both, compare; or start the workflow `release` with the version, which also builds the images and runs the upgrade rehearsal in both profiles.
2. Look at every line `upgrade-test.sh` reports as unexpected: either a fault, or a new line in `EXPECTED` with its reason.
3. `cd mobile && pnpm assurance`, and once with `--client` of the oldest app that may still connect. Then `pnpm contract:record --release 1.1` on the released commit (R-1974), and the tag.
4. Go through `release-1-findings.csv` line by line, run `scope-ledger.py`, then the checklist, part J first.
5. **Give a salary through the web pages only** (S1.86): pay components, a structure, an employee's salary, a raise, a one-time payment, then a payroll month with them. In this round `customer.py` entered them through the programming interface, so this round says nothing about the pages.
