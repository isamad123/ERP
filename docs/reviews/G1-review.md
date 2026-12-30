# Review of G1: rights of the ready-made roles (pull request #518)

Fresh review, class B, high effort. Reviewed head `db4e6590cd9a4b4e7b7c86294fddb2991b48f8b4` against `claude/pensive-thompson-5rhpe1` (common commit `b0dad199`). Numbers R-3608 to R-3616.
Measured against `docs/slices/G1-role-rights.md`, CR-231, R-3258, R-3261 to R-3269, R-3415, R-3463, FR-XM-32 and GHR-06.
**Run** means tried with the shipped roles through the real API and PostgreSQL 16 with throwaway tests, which are not in the repository. **Read** means from the code alone. No product code was changed.

**The latest verdict is at the end of this page: MERGE `52e49044b3f1c64fe2c7f81476fe1751ed26836a`.**

**Verdict of the first round (`db4e6590`): DO NOT MERGE YET.** High 0, Medium 6, Low 3. R-3608 to R-3612 are new with this part and small to repair. R-3613 needs the product owner's word.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3608** | Medium, run | `baseline-roles.json:325` (`hrm.increment_cycles`: all for the line manager); `IncrementService.cs:783`; the generated `GET /api/hrm/increment-cycles` and `/{id}` | **A line manager still reads why more than the budget was allowed.** R-3261 and the slice (item 10) say that a manager sees neither the budget nor that reason. The page's address `/api/hrm/comp/increment-cycles` hides it. The generated address of the same table answers `"exceptionReason":"Beyond the plan"`, now that the reach is "all". Before this part the reach fitted no row and the answer was empty. The budget itself stays hidden in both. With the role given for all companies, the rounds of every company are listed. The test asks only the page's address. | Give the column a class or `api_withheld` in the data design, or close the generated read. Let the test ask both addresses. |
| **R-3609** | Medium, run | `RequisitionService.PeopleAsync` (`:55`), `GET /api/hrm/recruitment/people` | **Every line manager finds every employee of the company by name or number.** The address asks for `hrm.requisitions.manage` in the company. The line manager holds that right too, with the reach "own". `CoversCompanyAsync` looks at the company and not at that reach. A manager to whom the employee list answered nobody got the name and number of a colleague outside the team. The names of others are personal data, and this role has them only for the direct team. The page does not need it: for a manager the picker uses the employee list, which answers. It also works where the company has switched the staff directory off. | Ask for a reach that covers the company's requisitions (as `AllowsActionAsync` with a requisition of the company that is not the caller's), or for `hrm.job_postings.manage` or `hrm.interviews.manage`, which only the recruiter and HR Admin hold. A test with a line manager. |
| **R-3610** | Medium, run | `MyPayService.cs:278` | **One's own salary history tells the day of a raise that is still to come.** R-3265: "never a raise still to come". The coming row is left out, but the row in force is answered with its end. After a payroll manager approved a raise for 7 February 2027, the employee's answer changed from `"validTo":null` to `"validTo":"2027-02-07"`. The amount stays hidden. The test sets up exactly this and looks only at the number of rows and at the amount. | For whoever holds only the narrow right, answer `validTo` as null when it lies after today. Assert it in the existing test. |
| **R-3611** | Medium, run | `baseline-roles.json` (three field rules of `payroll_officer`); `PayInputService.WaitsAsync` (`:129`); `CompensationService.cs:147`; `AccessSetup` | **Where `hrm.pay.change_approval` is off, the officer sets salaries and one-time amounts alone, and an upgrade brings this about without a word.** With the setting off both entries were in force at once. R-3415 says: the officer enters, a payroll manager approves. A customer who switched the approval off did so when only payroll managers could write amounts. `migrate` now gives the untouched officer role the three field rules (tried) and names nothing. | Hold what somebody without `hrm.pay.change.approve` enters whatever the setting says; the setting then only decides whether a manager needs a second one. Otherwise `migrate` names the companies where the setting is off, and the release notes say so. |
| **R-3612** | Medium, run up to the check of the run; the lock read | `PayRunStageService` (flags), `PayRunFinalizeService.cs:177`, `PayReadiness` | **An amount that waits for the manager is forgotten without a sign.** The officer entered 5,000, the run was calculated and validated: no flag, no readiness item. The lock counts only rows of `hrm.pay_inputs`, and a waiting entry is not one yet. Only the page of one-time inputs says that something waits. Once the run is locked the entry can no longer be approved, only rejected and typed again for a later month. An input entered late sends the run back at the lock; this one does not. | A warning at validation and in the readiness list ("n entries wait for a payroll manager"), and the lock refuses or asks while there are any. `PendingAsync` already gives the number. |
| **R-3613** | Medium, run | | Details with the coordinator (R-2640). | |
| **R-3614** | Low, run | `PayInputApprovalTests`, `ShippedRoleWorkTests`, `NamedPeopleRoleTests`, `HrReportTests`, `BaselineWildcardTests` | **The tests do not notice six of seven faults put into the rules of this part**, see below. The rules themselves are right today: four of the six were tried by hand. Roles: nothing in the unit tests notices when the line manager is given `hrm.application_answers.read` (R-3266: HR Admin and recruiter) or HR Admin `hrm.pay_inputs.create`. | One case for each fault. Put the answers of candidates and the entry and approval of pay on the list of rights with named holders in `BaselineWildcardTests`. |
| **R-3615** | Low, run; named in the hand-over | `AccessSetup.LackingAsync` | **An edited role that lacks only a reach is not named.** With an edited Employee role `migrate` printed no word about `hrm.loan_types` and `hrm.expense_categories`, so these customers keep the page that says "none exist" (A29), and nobody learns of it. The same goes for the officer's field rules. | Compare the reach and the field rules of announced resources too, or put the three lines into the runbook of the upgrade and the release notes, not only into the hand-over. |
| **R-3616** | Low, run | `MyPayService.cs:278` (`reasonCode`) | R-3265 speaks of "amounts and dates". The answer also gives the reason code of every change, for example a correction. | Leave it out for the narrow right, or say in R-3265 that the reason is shown. |

## Faults put in on purpose
| Fault | Tests run against it | Noticed |
|---|---|---|
| Whoever may not see an amount may approve it | `PayInputApprovalTests`, `PayCompensationTests`, `BaselineMaskingTests` | no |
| The amount is shown to an approver whose field rules hide it | the same | no |
| The right to approve in one company frees the entry in another | the same | no |
| Amounts of a file are held instead of refused | `PayInputImportTests` | yes |
| The owner role of another company may close a compliance task | `ComplianceTests`, `ShippedRoleWorkTests` | no |
| A party of a case counts as its owner when people are searched | `NamedPeopleRoleTests`, `CaseScreenTests` | no |
| The report right of another company opens the leavers of this one | `HrReportTests` | no |

The page check was tried too: with one right taken from the recruiter and one from the payroll officer it failed and named page, role and right.

## What was tried and holds
- **Who enters and who approves.** Thirteen other shipped roles (HR Admin, line manager, payroll approver, finance approver, recruiter, executive, auditor, employee, the three new ones, company and tenant administrator) can neither enter a one-time amount or a salary nor approve or reject one, and none of them sees the amount. The officer cannot decide the own entry nor touch the own pay. A manager does not approve an amount for themselves.
- **One company of two.** Somebody who is officer here and payroll manager in another company waits here, and finds no entry of this company to approve. An approver whose field rule masks amounts is refused and sees none.
- **Files.** The writer refuses amounts of somebody who may not approve pay. The officer role cannot import at all.
- **Case roles.** Asked at every list address of the server, the officer and the auditor of cases get their own things, the kinds of case and the case list, and no record of an employee. The recruiter gets no employee records. The account of a check-in screen opens its two pages and nothing else.
- **Compliance.** Whoever holds the owner role for another company is refused, sees neither the files nor the task.
- **Upgrade.** Untouched roles get rights, reach and field rules. An edited role stays as it is.
- There is no ready-made role "HR officer" or "branch officer" in the product: HR Admin was tried.

## Evidence
- Build: no warning. Unit 2883 of 2883, architecture 99 of 99. Generator drift none, licence gate passed. The secret scan was not run: gitleaks is not on this machine.
- Integration, 1086 tests in 22 areas: Access 203, Compliance 23, PayRuns 165, Compensation 34, Recruitment 92, Reports 35, Relations 79, Checklists 11, Sod 13, Expenses 35, SupportAccess 21, PaySetup 45, Notifications 32, SelfService 30, ImportCentre 33, Performance 29, Payslips 18, Loans 32, Talent 9, Texts 19, Devices 57, Employments 71. All passed but one: `PayslipTests.S140b_FR_HRM_PAY_28_the_protected_copy…` needs QPDF, which is missing here.
- Year simulation 98 of 98.
- Tenant isolation of the new and changed addresses: 153 of 153, not the whole suite.
- Web: types, lint and texts clean, 2299 tests passed, size budgets passed. Browser files `shipped-roles` and `first-payroll`: 5 of 5 scenarios.
- Page check: 233 pages, 18 roles, no finding; both self-tests passed.
- Not run: the other integration areas (Attendance, Workflow, Settings, Entitlements and Mobile among them), the other browser files and the rest of the isolation suite. CI of this head was cancelled on purpose, so a full green run is still needed before a merge.
- The branch merges with `main` without a conflict.

## Dispositions (build session, 2026-12-29)
| No | Repair | Test that fails without it |
|---|---|---|
| R-3608 | `api_withheld: [exception_reason]` in the data design: no generated list, record, field catalogue or export answers it | `ShippedRoleWorkTests.FR_HRM_LON_02_EXP_02_CMP_02_…` asks the page's and the generated addresses |
| R-3609 | The right is asked for a requisition of the company that is nobody's own | `ShippedRoleWorkTests.FR_HRM_REC_01_…` (a line manager is refused, HR Admin and recruiter are not) |
| R-3610, R-3616 | `validTo` null while it lies ahead, `reasonCode` null, both for the narrow right only | `MyPayTests.R3265_…` |
| R-3611 | `migrate` prints `REVIEW setting hrm.pay.change_approval is off for company …`; release notes and upgrade runbook | `ShippedRoleWorkTests.R_3611_…` |
| R-3612 | Warning `input_waiting`, readiness item `inputs_decided`, the lock refuses and leaves the run approved | `PayRunLockTests.R_3612_…` (two) |
| R-3613 | done; details with the coordinator | |
| R-3614 | One case for each fault, and the lists of named holders | `PayInputApprovalTests.R_3614_…`, `NamedPeopleRoleTests.FR_HRM_ERL_01_ERL_03_…`, `ShippedRoleWorkTests.FR_HRM_CPL_01_…`, `HrReportTests`, `BaselineWildcardTests` |
| R-3615 | `migrate` also names a missing reach and a missing field rule of the announced resources | `ShippedRoleWorkTests.FR_HRM_ROL_01_ADM_ROL_03_an_upgrade_…` |

## Re-check of `dae7353f121cb4f0c07463e4903467acee43bfdc` (2026-12-29)

**Verdict: DO NOT MERGE YET.** Eight of the nine findings are closed. R-3612 is repaired for an entry that waits, and comes back once the entry is a week old. That is new with this part and small to repair.

| No | State | What was seen |
|---|---|---|
| R-3608 | closed | No generated answer holds the reason any more. HR still reads it on the page of the round, with the budget. |
| R-3609 | closed | A line manager is refused, recruiter and HR Admin are not. |
| R-3610, R-3616 | closed | Neither the day of a coming raise nor a reason for the narrow right. Whoever reads the whole arrangement sees both. |
| R-3611 | closed | `migrate` names the companies where the approval is off, and the release notes and runbooks say what that means. There an officer still sets pay alone: the customer's choice, now announced. |
| **R-3612** | **one medium and one low point left** | See below. |
| R-3613 | closed | Details with the coordinator (R-2640). |
| R-3614 | closed | All six faults are noticed now. |
| R-3615 | closed | A missing reach and a missing field rule are named. |

### Left of R-3612
- **Medium, run: after seven days the entry is gone, nobody is told, and the run locks without the money.** The daily job `kernel.maker_checker_expire` ends every waiting change after `iam.maker_checker.expiry_days` (7 as shipped). `PayInputsHeld` counts only what is `pending`. Tried: the officer entered 5,000, the entry became eight days old and the job ran. The page said 0 requests, the officer had no notice, validation raised no flag, and the run was locked with a gross of 50,000. An officer who enters at the start of the month for a manager who approves at the end meets exactly this.
  Repair: let the two kinds of one-time inputs wait as long as their pay period is open, or treat an expired one as undecided (flag, readiness and lock) until its maker enters it again or takes it back. Tell the maker when one expires. Add a test with the job.
- **Low, run: somebody whose salary is on hold is left out of the lock's question** (`PayRunFinalizeService.cs`, `e.Status != "held"`). Validation warns, the lock goes through, and the entry can then only be rejected (`errors.hrm.pay.input.run_locked`). Ask for held people too: their result is paid unchanged after the release.

### Repairs taken away on purpose
Nineteen trials, each noticed by at least one test: the six faults of the first round that nobody had noticed, and thirteen in which one repair was undone (the withheld reason, the reach in recruitment, the end date, the reason code, the switch, the reach and the field rule named by `migrate`, the lock, the flag, the calculation that leaves an input out, and three about R-3613).

### What the repairs may have broken
- The new state "taken back" of a held change: only the maker, only while it waits, once. An older customer is upgraded (`Fleet`), and the catalogue of the database agrees (`DataDesign`).
- Files: the rows wait in requests of at most 100, a check run asks nobody, and a row that fails leaves the others alone.
- The join of `main`: page check, generator drift and the registers are in order.
- One browser scenario (`salary`) failed when run after `pay-runs`, which leaves a request waiting on purpose. CI runs these files in different shards. Alone, and with `first-payroll` from its own shard, it passes. No fault of this part.

### Evidence
- Build without a warning. Unit 2923, architecture 102, generator drift none. Web types, lint and texts clean; 1454 web tests of the modules touched passed.
- Integration, 1818 tests in 18 areas: Access 214, PayRuns 169, Payslips 18, Payments 10, Settlements 15, ParallelRuns 11, Reports 35, Compliance 23, ImportCentre 33, Relations 79, Journeys 6, Compensation 34, Fleet 12, Api 18, Sod 13, DataDesign 1001, Expenses 35, Recruitment 92. One failed: the payslip test that needs QPDF, which is missing on this machine.
- Year simulation 98 of 98. Tenant isolation of the changed addresses 31 of 31. Page check: 233 pages, 18 roles, no finding.
- Not run: the other integration areas, the rest of the isolation suite, most browser files, the secret scan. The full CI run of the joined pull request is still needed.

## Dispositions of the re-check (build session, 2026-12-29)
| Point | Repair | Test that fails without it |
|---|---|---|
| R-3612, medium | The two kinds wait as long as their pay period is open (kernel contract `IHeldUntilClosed`; the job, the decision, the list and the count all follow it). Once it is closed they end and their maker is told. One that ended all the same is undecided for flag, readiness and lock until its maker enters it again or takes it back | `PayRunLockTests.Undecided.cs`: `…_an_entry_waits_longer_than_a_week_…`, `…_when_the_period_is_closed_…`, `…_what_ended_undecided_…` (the real daily job) |
| R-3612, low | The lock asks about people whose salary is on hold, and an input approved for them after the calculation sends the run back like any other | `PayRunLockTests.Undecided.cs`: `…_the_lock_asks_about_somebody_whose_salary_is_on_hold_too` |

## Second re-check: `52e49044b3f1c64fe2c7f81476fe1751ed26836a` (2026-12-29)

**Verdict: MERGE.** Both points left of R-3612 are repaired, and all nine findings are closed. No new finding. The full CI run of the joined pull request must be green first, as for every merge.

| Point | What was seen |
|---|---|
| R-3612, medium | A one-time input, or the cancellation of one, now waits as long as its pay period is open. The real daily job leaves it alone and still ends a change of another kind of the same age. The list and the count of approvals keep showing it, and it can still be decided. When the period is closed it ends and its maker gets one notice, without a name or an amount. One that ended all the same still holds the lock until its maker enters it again or takes it back. |
| R-3612, low | The lock asks about people whose salary is on hold. |

**Repairs taken away on purpose:** five trials (the longer wait, the notice, the count of ended ones, and the two places where the lock asks about held salaries). Each was noticed by a test.

**What the repair might have broken, tried:** the lock now sends a run back when an input is approved for somebody on hold. Had the recalculation left held people out, such a run could never have been locked. It does not: with 750 approved after the calculation the run went back, was recalculated (gross 50,750, still on hold), approved again and locked. The new test stops at "sent back"; the rest was tried by hand.

### Evidence
- Build without a warning. Unit 2962, architecture 102, generator drift none. Page check: 233 pages, 18 roles, no finding.
- Integration, 1645 tests in 12 areas: Workflow 84, Access 214, Api 18, PayRuns 188, DataDesign 1001, Payments 10, Settlements 17, Jobs 28, Sod 13, Notifications 32, Journeys 6, Compensation 34. Two of Access failed, see below. The import of pay inputs besides: 4 of 4.
- Year simulation 98 of 98. Tenant isolation of the changed addresses 24 of 24.
- Web types, lint and texts clean. Web tests 2365: three ran into the 5-second limit on the crowded machine; their two files passed alone (49 of 49).
- Browser files `first-payroll`, `salary` and `shipped-roles`: six of seven scenarios at the first go. `first-payroll` clicked a list before its choices had loaded, on a page this part does not touch, and passed alone from start to finish.
- The branch merges with `main` without a conflict.
- Not run: the other integration areas and browser files, the rest of the isolation suite, the secret scan. The whole import suite was still running when this was written.

### Not of this part: two tests that fail in the evening
`ClosedVersionTests…R3198…` and `ClosedPagesTests…R3202…` were red here at about 20:00 UTC and green in the morning. They date a restructure by the harness's own day, which is yesterday in Karachi between 19:00 and 24:00 UTC (`errors.hrm.restructure.date_in_past`). Tests and code are the same in `main`. A CI run in these hours will show them red; they should take the company's day.
