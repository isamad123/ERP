# Review of G1: rights of the ready-made roles (pull request #518)

Fresh review, class B, high effort. Reviewed head `db4e6590cd9a4b4e7b7c86294fddb2991b48f8b4` against `claude/pensive-thompson-5rhpe1` (common commit `b0dad199`). Numbers R-3608 to R-3616.
Measured against `docs/slices/G1-role-rights.md`, CR-231, R-3258, R-3261 to R-3269, R-3415, R-3463, FR-XM-32 and GHR-06.
**Run** means tried with the shipped roles through the real API and PostgreSQL 16 with throwaway tests, which are not in the repository. **Read** means from the code alone. No product code was changed.

**Verdict: DO NOT MERGE YET.** High 0, Medium 6, Low 3. R-3608 to R-3612 are new with this part and small to repair. R-3613 needs the product owner's word.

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
