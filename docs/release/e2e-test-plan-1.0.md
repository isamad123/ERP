# Release 1.0 end-to-end test: plan and running results

Branch `claude/release-1-0-e2e-testing-asq2z9`, commit base `531a519`. Results are added as each phase finishes.

## Phases
0 baseline gates; 1 requirements traceability; 2 install from the release package; 3 cross-module browser journeys (10); 4 cross-cutting checks (isolation, access matrix, immutability, accessibility, 2,000-employee load, resilience); 5 product-owner acceptance script; 6 defects and exit report.

## Phase 0: baseline gates (clean build of `531a519`)
| Gate | Result |
| --- | --- |
| `dotnet build Erp.sln` (warnings are errors) | pass, 0 warnings, 0 errors |
| Generator drift (`CodeGen generate`) | pass, 0 files changed |
| Unit tests | 1,634 passed, 0 failed |
| Architecture tests | 30 passed, 0 failed |
| Licence gate (NuGet, npm) | pass; 75 and 392 packages, 0 refused |
| i18n gate | pass; 15,041 texts, Urdu present for all; 3 glossary warnings (`تنخواہ رن` vs glossary `پے رن`) |
| CI shard-list checks (e2e, integration) | pass |
| Web lint, types, unit (1,359), contrast, `build:e2e` | pass |
| Secret scan (gitleaks) | not run: tool not installed in this container |
| Integration tests (4 shards, 4 PostgreSQL servers, includes invariants 3, 5, 6, 8, 9, 10) | 2,053 run: 179 + 152 + 416 + 1,306; 2,050 passed first time, 3 reruns below all pass |
| Tenant isolation (6 shards) | 1,238 endpoint cases passed (142, 172, 149, 449, 249, 77), 0 failed |
| Browser tests (5 shards, real Chromium, 41 spec files) | all pass; 1 scenario timed out under load and passes alone |
| Performance and load suites | not in this phase (phase 4) |

Reruns, all explained: (1) `WorkflowS110bReviewFixTests.FR_KRN_WFL_07_review_finding_6` hit a real database deadlock under four-way CPU load and passes alone (it tests deadlock retry; load-sensitive). (2) `PayslipTests.S140b_FR_HRM_PAY_28` failed because QPDF was not installed here (`protector_unavailable`; runbook lists QPDF as a required server tool); passes with it installed. (3) `access.spec.ts` "access console in English and Urdu" exceeded its 3-minute limit while four shards shared four cores and passes alone. No product defect found so far.

Integration note: a first single-server serial run reached 1,805 passed. Its failures were environmental: one test server allows at most 160 customer databases per control-plane cluster, so 27 tests failed with "does not accept new databases" after about 1h40m. CI avoids this by giving each shard its own server. Two earlier failures (`PayCompensationTests.FR_HRM_PAY_02_a…`, `LetterTests.S124b_FR_HRM_DOC_05…`) are count assertions on shared state and must be re-checked in a clean sharded run. The run is repeated with four separate PostgreSQL clusters, one per CI shard.

## Phase 1: requirements traceability (first pass)
`docs/registers/requirements.csv` has 368 requirements for release 1.0 and its `tests` column is empty for all of them. A text search of the test code for each requirement id finds a citing test file for 335; 33 have none (`e2e-traceability-1.0.csv` lists every requirement and its files). A citation is not proof of coverage. The 33 are mostly broad or non-functional statements (NFR-03, 05, 06, 08, 18 to 22; notifications NTF-02 to 05, 08, 14, 16; kernel integration INT-01, 05, 09, 12; data DAT-05, 07; privacy PRV-05, 07, 12; documents DOC-04, 08; SSP-09, 14; ADM-INT-07). Each needs a decision: tested under another name, covered by a later phase, or a real gap.

## Phase 2: release package and install from scratch
Built with `build/release/package.sh --version 1.0.0-e2e` (throw-away signing key, so this proves the signed path, not the vendor's real key). Then `build/release/test/install-test.sh` for each profile on a brand-new PostgreSQL 16 server.

| Check | on-premises | SaaS |
| --- | --- | --- |
| Signature of `SHA256SUMS` checked with openssl before unpacking | Verified OK | Verified OK |
| Archive checksum | OK | OK |
| Every file against `release-manifest.json` | 852 files verified | 852 files verified |
| Install, control plane, platform admin activation, invitation e-mail, customer provisioning | pass | pass |
| Smoke suite (health, unknown host 404, console only on console host, CSP, frames refused, API version header, customer branding and sign-in, data needs sign-in) | 13 of 13 ok | 13 of 13 ok |
| Worker runs the customer's first scheduled jobs | 2 jobs ran | 2 jobs ran |
| Install time | 38 s | 57 s |

Two false starts were mistakes in my own set-up and are not product findings: the service user could not read a work folder under the session's private temp directory, and mail catchers left over from the first attempt held the test ports. Not done here: the "package twice and compare bytes" reproducibility check and the container images (the manual `release.yml` workflow does both on a clean runner).

Observation to rule on (not a defect found by a failing test): `PlatformMailer.SendAsync` returns false without writing any log line when the relay is unset or unreachable (`PlatformMailer.cs` lines 33 to 48). The caller records "link not sent" in the platform audit, so an operator can find it, but a failed relay leaves nothing in the host log.

## Phase 3: cross-module journeys (in progress)
**Journey 2+4 (hire to payroll to journal to exit and settlement), done:** `tests/Erp.IntegrationTests/Journeys/HireToRetireJourneyTests.cs`, runs in integration shard 4 (1 min 15 s). On one customer, through the real API, worker jobs and PostgreSQL:
1. Two employees hired with pay and salary accounts.
2. A regular monthly run is created and calculated by the worker job; the attendance period locks at calculation (FR-XM-26); net pay equals the fixed basics (110,000, 2 results).
3. Validate, send for review, approval by a second person, go-live, lock (FR-XM-32); a locked run refuses recalculation (409) and the database refuses edits to its results (FR-XM-05).
4. The run's accounting event reaches the journal queue as one summarized event of the company (FR-XM-27).
5. One employee leaves; the final settlement is opened, calculated, its own run calculated, sent by the maker, refused to the maker as approver, approved by another person, and its run locked.
6. The settlement run holds the leaver and not the stayer.
7. A second customer (database of its own) gets 404 for the first customer's run (D-02).

Shortcuts, stated plainly: the resignation record is written by the test rig (SQL), not through the separation screens (those are covered by `SeparationTests`); there is no tax or contribution rule loaded in this customer, so net pay equals basic; attendance, leave, payslip PDF and bank-file steps are covered by their own slice rigs (`PayslipTests`, `PaymentTests`, `AttendanceEngineTests`, `LeaveRequestTests`) and are not yet chained into this customer.
My own mistakes while writing it (not product findings): the rig's lock helper declares go-live each time (409 on the second run), and `AccessHarness.ForAsync` returns the same customer every time, so a first draft of the isolation step asked one customer about its own run until it used `ForTenantAsync`.

**Journey 2 chained (attendance, leave, payslip, bank file), done:** `tests/Erp.IntegrationTests/Journeys/PayrollMonthJourneyTests.cs` (54 s). One customer, real API, worker jobs, a real PDF printer:
1. A line manager and two employees are hired with pay. An attendance policy, an unpaid leave type with its leave policy and a shift are set up.
2. Employee A is rostered on five weekdays, punches in and out, and the days are processed: 5 present days.
3. Employee B asks for 2 unpaid working days; B cannot approve their own request; the manager approves (FR-XM-32).
4. The month's run is calculated by the job; attendance locks (FR-XM-26). Net pay is checked against figures worked out by hand: the manager 80,000, A 50,000, B 40,000 x 29/31 = 37,419.3548 (the unpaid days really reach pay; the database keeps four decimals).
5. Review, second-person approval, lock. Payslips are made by the real printing job; each employee opens their own PDF and finds their net on it; another employee's payslip answers "not found".
6. A bank file (TEST layout) is made for the run: three payment lines whose amounts equal the three nets, the batch total equals the run's net, and the downloaded file's detail lines equal the nets in minor units with a trailer count of 3.
Mistakes of mine while writing it, not product findings: wrong column name (`result` not `status` on attendance days), expected figure rounded to 2 places when the product stores 4, and PostgreSQL stopped by an environment restart.
Not chained yet: absence deduction rules, overtime and lateness, tax and contributions (no value is loaded in this customer), the bank's reply file, and the payslip e-mail.

**Journey 3 corrections, done:** `tests/Erp.IntegrationTests/Journeys/CorrectionsJourneyTests.cs` (54 s). One customer, real API and worker jobs. Checked by hand, and a deliberate wrong expected figure was confirmed to make the test fail:
1. Month 1 (100,000 and 60,000) is calculated, approved by a second person and locked; its stored results are fingerprinted.
2. A raise to 110,000 dated from month 1 writes one pending arrears row of 10,000 against that run; the locked run's results are byte-for-byte unchanged (FR-XM-05, PAY-33).
3. Month 2 pays 110,000 + 10,000 arrears = 120,000, and the arrears line names month 1 as its period; the other employee is paid 60,000.
4. A salary hold on the second employee: the person who holds it cannot release it (403), the person who asked cannot approve their own request, a third person releases it.
5. A bonus batch of 50% of basic (55,000 and 30,000 by hand) is asked by one person and cannot be approved by the same person; a second person releases it; it makes a bonus run of its own and the open regular run is unchanged.
6. The regular run is locked: the arrears are applied once; the held employee is marked held, with the full 60,000 still worked out.
7. The run is reopened (the asker cannot approve; a different person does): the arrears go back to pending, the run is recalculated (120,000 again) and locked again. In all there is exactly one arrears line for the raised employee, and month 1's results are still as they were.
Not chained: a payment batch showing the held employee left out (covered by `OffCycleTests`), a reversal of a paid result, the retro preview screen, advances, loan recovery in the same run.

**Browser smoke journeys, done:** `web/apps/web/e2e/journeys.spec.ts` (5 scenarios, shard 6 in `ci.yml`, about 4 minutes; all pass). Four people (employee, line manager, HR administrator, payroll officer), each given exactly the permissions of their shipped role, open every entry of their own menu (48, 41, 84 and 43 entries). None may lead to "you cannot open this page", "not available yet", "page not found", a generic error or an unreachable server, and each last screen passes the accessibility scan. A fifth scenario runs the payroll maker and checker in two browsers: the officer validates and sends the run for review, sees no decision button on the run page or on their own approvals screen, a different person with the payroll approver role opens the task on the approvals screen and approves it with a note, and the officer then sees the run as approved (FR-XM-32). The menu of each role is written to `test-results/role-menu-<role>.json`.

Findings from this step (none blocks release; the product owner is asked to rule on them):
- **E2E-F1, dead menu entry:** the "Attendance" entry (`/time/attendance`) is shown to every role that holds the permission but opens "This screen is not available yet" (the menu declaration in `modules/hrm.ts` still says `comesWith: 'S1.29'`). The scenarios record it as a known placeholder and fail if it disappears without the list being updated. Plain consequence: a person clicks a menu item that goes nowhere. The attendance data itself is reachable through the dashboard, requests and reports.
- **E2E-F2, menu entry a role cannot open:** `/payroll/allowances` is in the HR administrator's and the payroll officer's menu, but the report needs the salary class and answers 403. The screen does say "You do not have access to this report", so the state is correct; the entry should either be hidden or the role given the salary class on that report. A ruling on which is intended is needed (field access of a role is a product decision).
- **E2E-F3, empty state drawn as an error:** on a customer without a pay group, "Off-cycle pay" shows "There is no active pay group yet." inside the error panel whose title reads "Something went wrong". Nothing is wrong; the title is misleading for a new customer.
Mistakes of mine while writing it, not product findings: the approver was first created with permissions only and so was not a holder of the role the route names (the control server's `/roles` now takes an optional shipped role code, test support only); the decision sits in a task panel opened from the list, not on the list.

**Journeys 5 to 10, done (executed 2026-12-08):**
- **5 Portals** (`Journeys/PeopleJourneysTests.cs`, passes): an employee has a profile but no team; their own change request waits and they cannot approve it; a manager sees exactly their team (a stranger is 404), asks for a change for a team member, which always waits and which the manager cannot approve, HR's approver does and the employee's profile shows it; a service request made by the manager is in HR's queue and the person's own list and not in a stranger's; the HR workspace is closed to an employee and the payroll workspace to a manager; another customer sees none of it. Browser: `portal`, `manager-portal` specs pass.
- **6 Performance review** (same file, passes): three peers answer, the manager and employee answer, the manager asks for sign-off, HR's approver approves (the manager and the employee cannot); every answer locks; the employee reads the results and no peer's id appears anywhere in them; only the employee can acknowledge; the signed-off rating cannot be changed even by SQL (FR-XM-05); another customer cannot open the review.
- **7 Learning, compliance and reports:** run as the existing chained suites, 100 of 100 pass (`Learning`, `Compliance`, `Reports`, `Privacy`, `Documents` namespaces: enrolment and waitlist, mandatory training, bonds, compliance tasks and registers, returns, the HR dashboard counts equal their lists, the 10 report exports). Browser: `learning`, `compliance`, `hr-dashboard` pass.
- **8 Privacy:** the existing chained tests (`Privacy/PrivacyTests.cs`, in the 100): a person's copy holds every module's records and nobody else's, an erasure of a person with payroll history anonymises what is allowed and keeps pay and refuses the rest with the reason, retention runs wait for approval and a legal hold stops them.
- **9 Platform console** (`Journeys/PlatformJourneyTests.cs`, passes): two customers are created through the console; each first administrator activates from their own e-mailed link and signs in on their own host; a token of one customer is refused by the other; the console answers only on its own host and customer data not there; the licensing role cannot create a customer. Browser: `platform-console`, `platform-customers` pass.
- **10 Urdu and right to left:** Urdu PDFs and e-mails (`Documents` namespace, in the 100), `languages` spec, and the right-to-left sweep of every menu screen in the pseudo-locale and in Urdu at 360, 768 and 1280 px passes **when run alone** (9.5 minutes).
Observations, not findings: (a) the sweep reports 101 findings when other specs ran first in the same database (leave types, pay calendars and dates they created appear as untranslated data text, and one 30 px horizontal overflow at 360 px on `/time/periods` in Urdu with their data); it passes alone, which is how CI runs it (own shard), so this is test isolation, but the 30 px overflow with real-looking data deserves a look by the front-end owner; (b) in the platform journey the first sign-in of a just-created customer was refused for a few seconds until the host's caches refreshed (the real install test passed); worth one line in the go-live checklist: "wait a minute after creating a customer before the first administrator signs in" or confirm the delay is test-host only.

**Still to do in phase 3:** journey 1 (set-up through the browser), 3 (retroactive and off-cycle corrections chained), 5 to 10 as browser or API journeys, and chaining attendance, leave, payslip and bank file into journey 2.

## Phase 4: cross-cutting checks (executed 2026-12-08)
- **Front-end and gates:** lint, types, 116 unit files, colour contrast (114 pairs in 3 themes), production build within budget (shell 277.2 KB of 300), npm licence gate (392 packages, 0 refused), .NET licence gate (75 packages, 0 refused), Urdu completeness gate (15,041 of 15,041 texts), `pnpm audit` and `dotnet list package --vulnerable`: no known vulnerabilities. The secret scan (gitleaks) is not installed in this container; CI runs it.
- **Tenant isolation (invariant 10):** all six CI shards pass, no failures (shards of 142, 172, 149, 449, 249 and 77 cases).
- **Invariants 3, 5, 6, 8, 9:** 34, 20, 2, 1 and 1 tests pass. **Access control:** 36 of 36. **Restore drill (normal size):** passes.
- **Load, 2,000 employees, 24 months at rest** (reference machine, default PostgreSQL settings): every target met except the HR dashboard (p95 7.1 s against 2 s), which is the registered risk R-571. Punch peak 3.1 s, payroll of 2,000 employees through every stage 20.3 s, the neighbour customer's p95 during payroll 652 ms (within 1.5 times its quiet 624 ms), 0 of 85 cross-customer probes crossed.
- **Defect found, E2E-DEF-1:** partitions made by the monthly job were unreadable by the backup login, so the customer backup would have failed from about October 2027 (migrations pre-create months to December 2027). Reproduced with `pg_dump` as the backup login. Main had already fixed it the same day as **R-594** (migration `V202611151520__kernel__functions_s1_53b_r1.sql`, test `PartitionGrantTests`); this branch was merged with main and `PartitionGrantTests` passes on it, so no second change was raised.
- **Resilience (re-run, passed):** job runner, event dispatcher, notifications and connector resilience: 56 of 56 pass. Targeted failure tests: 9 of 9 pass (payroll killed worker resumes from checkpoints with identical hashes, interrupted attendance run, 50,000-row job resumes on another worker, event dispatch killed mid-way, suspended customer locked and resumes, second pay run waits for the first, failed step shows which step, run that lost its lock, only the recording lane continues).
- **Accessibility (evidence assembled 2026-12-08):** 370 automated axe checks sit in the 42 browser specs (each opens a screen, waits for its data, then fails on any serious or critical finding); all pass in their CI shards, including the five journey scenarios. Colour contrast: 114 token pairs in 3 themes pass. Keyboard, focus and accessible names are asserted by the same specs. Right to left: every menu screen at 360, 768 and 1280 px in Urdu and the pseudo-locale passes when the sweep runs alone (its own CI shard). Open item: one 30 px horizontal overflow at 360 px on `/time/periods` in Urdu with real data (finding E2E-F5). Not covered by automation: screen-reader listening and real-device checks; the acceptance script asks a person to do a short keyboard-only pass.

## Phase 5: product-owner acceptance script
Separate file for the product owner: `docs/release/acceptance-script-1.0.md` (plain language, about 90 minutes, on a fresh install of the release package).

## Phase 6: exit report
Separate file: `docs/release/e2e-exit-report-1.0.md`.

## Fixes after the exit report (2026-12-08, product owner ruling "fix items 2 to 5 as recommended")
- E2E-F1: Attendance placeholder removed from the menu (`modules/hrm.ts`); the menu test and the role walk updated to match.
- E2E-F2: `hrm.comp.allowances.read` removed from the `hr_admin` baseline role (it lacks the salary class the report needs); payroll roles keep it.
- E2E-F3: Off-cycle pay with no pay group shows an empty-state message, not an error panel.
- E2E-F4: traceability re-run with short-form citations; `Requirement` traits added; `ProviderAdapterTests` (FR-HRM-NTF-08). 5 requirements stay without an automated test (see exit report).
- Evidence: web lint, types, 1,359 unit tests, Urdu gate pass; journeys browser spec passes (4 min 17 s); architecture 32/32; unit 1,634/1,634; access 36/36; journal and ledger tests pass.

- R-571 (HR dashboard speed): the product owner's acceptance was not needed: main already carries the fix (R-584, R-585), merged into this branch on 2026-12-08. The 2,000-employee load run above predates it and was not repeated.

## Fixes F5 to F7 (2026-12-08, product owner: "fix F5 to F7 now")
- F5: `.erp-scroll-region { position: relative }` in `web/packages/ui/src/styles/base.css`; reproduced first by the new `e2e/periods-width.spec.ts` (failed at 360 px, 185 px too wide, even in English), passes after; CI shard 6.
- F6: root cause found by reading the 401's `WWW-Authenticate` ("token is not valid before", test clock 8 s ahead of the wall clock): a test-harness artifact, no product change.
- F7: `PlatformMailer` logs the reason; `PlatformMailerLoggingTests` (4).
