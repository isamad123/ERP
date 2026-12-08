# Release 1.0 end-to-end test: exit report (2026-12-08)

Branch `claude/release-1-0-e2e-testing-asq2z9`. Detail in `e2e-test-plan-1.0.md`; traceability in `e2e-traceability-1.0.csv`.

## Verdict
No blocking defect remains. The one real defect found (backup would fail from about October 2027) was already fixed on main as R-594 and verified. Release is ready for your acceptance run, subject to your rulings below and to the items not tested.

## What was proven (with evidence)
| Area | Result |
|---|---|
| Build, lint, unit, architecture, licences, vulnerabilities, Urdu completeness | clean |
| Install from the release package | passes |
| Journeys: hire to pay to journal to exit; attendance, leave, payslip and bank file chain; corrections (arrears, hold, bonus, reopen); portals; performance review; platform console | pass |
| Learning, compliance, reports, privacy, documents, Urdu PDFs | 100 of 100 |
| Browser: 4 role walks (216 menu entries), maker-checker, 370 accessibility checks, contrast 114 pairs | pass |
| Tenant isolation (6 shards, 989 cases), invariants 3, 5, 6, 8, 9, access matrix 36/36 | pass |
| Resilience: 56/56 plus 9/9 killed-worker and interruption tests | pass |
| Load, 2,000 employees: payroll 20.3 s, punch peak 3.1 s, neighbour customer unaffected | pass; dashboard miss since fixed on main (R-584) |
| Restore drill | passes |

## Findings for your ruling
| ID | Finding | Severity | Recommendation |
|---|---|---|---|
| E2E-DEF-1 | Monthly partitions unreadable by backup login | was high | fixed (R-594), verified |
| R-571 | HR dashboard p95 7.1 s at 2,000 employees (target 2 s) | medium | **already fixed on main** (R-584, R-585: the leave tile shows units only; p95 132 ms at 2,000 and 178 ms at 5,000 employees per `docs/performance/R-571-hr-dashboard-leave-tile.md`; not re-measured in this test run) |
| E2E-F1 | Attendance menu entry opens "not available yet" | low | **fixed**: out of the menu until built |
| E2E-F2 | Allowances entry shown but needs salary class (403) | low | **fixed**: HR administrator no longer holds the allowances permission (payroll roles keep it and have the salary class) |
| E2E-F3 | Empty state shown inside "Something went wrong" panel | low | **fixed**: now an empty-state message |
| E2E-F4 | 33 of 368 requirements had no test citing their id | medium | **mostly fixed**: 17 were already cited in short form (e.g. KRN_NTF_07); 11 now carry a `Requirement` trait on the tests that cover them, one new architecture test added (FR-HRM-NTF-08); 5 remain without an automated test: FR-HRM-SSP-09 and SSP-14 (mobile clients, Release 1.1) and NFR-20, 21, 22 (portability, on-premise, SaaS readiness: proven by the install test script `build/release/test/install-test.sh`, which CI runs only in the manual release workflow) |
| E2E-F5 | 30 px overflow at 360 px on Periods in Urdu with real data | low | **fixed**: the cause was the table's visually hidden header text escaping its scroll region (any table with such a column on a narrow screen); the region is now its own positioning context (`base.css`); new browser test `periods-width.spec.ts` (English and Urdu, 360/768/1280 px) |
| E2E-F6 | First sign-in of a brand-new customer can fail for a few seconds (cache refresh) | low | **not a product defect**: traced to the test harness (its clock runs ahead of the wall clock the API checks a token's start time against: "not valid before"); production has one clock. Test comment corrected |
| E2E-F7 | Customer-activation e-mail failure could be silent in `PlatformMailer` (observation, not reproduced) | low | **fixed**: the mailer still answers "not sent" (shown in the audit and the smoke test) and now logs why (no relay set, relay refused with its reason, relay unreachable), never the address or the link; 4 unit tests |

## Not tested
- Statutory tax and contribution results (values need a payroll and tax professional; mechanisms tested with fictional values).
- 50,000-employee run (manual workflow); secret scan (CI only); screen reader and real devices.
- Journey 1 (set-up through the browser, covered in pieces by the acceptance script).
- Absence rules, overtime and lateness, bank reply file and payslip e-mail in one chain (each covered by slice tests).

## Decisions needed from you
1. Run `acceptance-script-1.0.md`; tell me Pass/Fail per step.
