# Review of G6: payroll says when something is missing (pull request #507)

Fresh review, class B, Opus, high effort. Reviewed head `058d5d29ae63206875f8171445d6df0860e8f0aa` (since `1445f9b7` only documents changed) against `main` `6d8228df`. The gap-list documents of the coordinator and `ci.yml` of R-3207 on the same branch were not reviewed.
Measured against `docs/slices/G6-payroll-warnings.md`, lines A7, A8, A9, A16, B23, B26 to B31, B37, B43 and B120 of `docs/release/release-1-gaps.md`, rulings R-3280 to R-3289, FR-HRM-PAY-01, -02, -05, -07, -11, -38, FR-HRM-ATT-17, FR-HRM-CPL-03 and FR-XM-05, -26, -29, -30, -32.
**Run** means reproduced with throwaway tests on the real API host, the real worker and PostgreSQL 16, with the shipped roles. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository.

**Verdict (`058d5d29`): DO NOT MERGE YET.** High 0, Medium 4, Low 5. No security or access finding.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **M1** (R-3490) | Medium, run | `PayRunStageService.Setup.cs` `SetupFlagsAsync` (`frozen.Values.All(f => f is null)`) | **The warning "income tax applies, but is not in the salary" disappears for everybody else as soon as one person is calculated afresh.** A company with a tax rule and no income tax part: all three employees were named. Payroll made the income tax part (the first step of the repair) and calculated one person again with fresh data. After the next validation only that person was named; the other two, who still have no income tax in their salary, had no warning. The policy is asked only when **nobody** in the run has tax data; one person with it switches the question off for all who were calculated before. An employee who could not be calculated is always worked out afresh, so this happens without choosing it. The run can then be approved with no tax for the rest and no word. | Ask the policy for each person whose frozen data holds no tax, whatever the others have. Test: the steps above. |
| **M2** (R-3491) | Medium, run | `PaySetupChecks.UnreadQuantities` (`UnpaidAbsentDays`) | **A false alarm, every month, for people paid by the days or hours they worked.** A salary "by attendance" of 30,000 with one day present and one unpaid absent day gave 1,000, an hourly salary paid the 8 hours worked, and both were told "Unpaid absent days that nothing in the salary deducts". The absent day was never paid. For unpaid leave the same rule is right (`FollowsDays` knows days and hours worked). In the same way approved overtime of an hourly salary is called "that nothing in the salary pays", although its hours are in the hours worked and only the extra rate is missing (read). | Count unpaid absence as read when the salary follows the days or hours **worked** (by attendance, by the hour, `$worked_days`, `$worked_hours`; not days paid, which keep absent days). Then ask for no approval of a deduction either: nothing is deducted. Say of overtime in an hourly salary that no extra rate is paid, or leave it out. |
| **M3** (R-3492) | Medium, run | `ComplianceRiskRules.Validated`; `ComplianceRiskService` (`Flagged`) | **The risk page still says "Nothing found" for a run nobody validated**, which is what B43 was to end. A run was calculated and not validated: "not checked", as it should be. One employee was then taken out of the run: the page said that all is checked and nothing was found. The page takes any mark on any employee as proof of a validation; "excluded", "not eligible" and "incomplete" are written by the calculation or by an exclusion. The mark of an excluded person also stays through a recalculation. | Take the stage log: validated is when `validated` or `validation_failed` is later than the last calculation. Or count only marks a validation writes, on people still in the run. |
| **M4** (R-3493) | Medium, run | `OutsidePayGroups.AllAsync`; `PaySetupChecks.HasDaysWithoutSalary` | **Days on which somebody is employed and in no pay group are not paid and nobody is told, once the person is in a pay group on a single day of the month.** Employed all month, in the pay group from the 20th: 11,000 of 30,000 was paid; check list "passed", no warning, report "0 in no pay group". B27 is silent by its own words (some day of the period), and B30 looks only at the days inside the pay group. It is the usual way out of a forgotten pay group: HR adds it from today, the warning ends, and the days before are lost. B30 calls the same loss a typing mistake worth a warning. | Name such days too: a warning on the person's row when days of the employment in this company and period lie in no pay group. Days in another pay group are no gap. If it is to stay silent, that needs a ruling that says so. |
| **L1** (R-3494) | Low, run (the zero), read (the waiver) | `AttendancePeriodQueries.WaitingAsync`; `AttendancePeriodLocks.LockAsync` (`AlreadyLocked`) | (1) A request to waive a lateness penalty that waits for its approver is not counted when a month is closed. After the lock its approval is refused as well, and the deduction stays: the loss B29 is about. (2) When the month was already closed (by HR, or by an earlier calculation), the answer of the calculation gives `waitingRequests: 0` while the request still waits; days and exceptions beside it show the accepted numbers. | (1) Count penalties with a waiver under way, or name the exception in R-3286. (2) Count again for a closed month, as the page of attendance periods does, or answer nothing instead of zero. |
| **L2** (R-3495) | Low, run | `PaySetupChecks.UnreadQuantities` (the pro-rata test of unpaid leave) | **A part that never gets smaller silences the warning about unpaid leave.** Ten days of unpaid leave, a fixed salary paid in full: with nothing else the person is named; with an income tax part, or a part "entered for each period", that carries the rule "calendar days", nobody is named and the full 30,000 is paid. The engine applies no such rule to a part worked out by law, and has nothing to make smaller in an empty one. An allowance of 1 that follows the days silences it too; that is the slice's ruling, but it means that one small allowance hides a basic salary paid in full. | Leave out parts worked out by law, and parts whose amount is zero. Consider naming the leave when the largest earning does not follow the days. |
| **L3** (R-3496) | Low, run | `OutsidePayGroups.AllAsync` (`a.valid_from > x.until`) | "Not named again until they have been in a pay group" fails for a group entered back into the accepted month: accepted for November, in the group from 30 November to 31 December, out again, and never named afterwards. | Compare the end of the time in the group with the accepted period (`valid_to` is empty or after it), not its start. |
| **L4** (R-3497) | Low, run | tests | **Four of six deliberate breakages went unnoticed.** Noticed: the tax policy asked the wrong way round, and people accepted once never named again. **Not noticed** by the tests of G6 and the classes around them (42 cases, 40 passed): leave and the cancellation of leave no longer counted at the closing of a month (the test sends overtime, a correction and a duty request only); the calculation always answering 0 waiting requests; the approval "deduction to approve" asked for although nothing in the salary deducts the days (R-3281); the pay switches of a kind of leave open again while requests were sent and no ledger entry exists (R-3289). The rules themselves are well covered by unit tests, but M1 to M4 have no case either. | A case for each. |
| **L5** (R-3498) | Low, read | `ComplianceRiskService` (`wageOn |=`) | When no single company is chosen the page asks for all together. With the minimum wage check on in one company and off in another, it says nothing about the second: "Nothing found" covers people nobody looked at. Tax numbers are done the other way round and are right. | Say "not set up" for the companies where it is off, or name them. |

## What was tried and holds

- **A8, the stop.** A weekly pay group with a contribution from a monthly amount is stopped, by its base and by its ceiling, for the employee's and the employer's share, and nobody can accept it. A monthly group is never asked (the frequency of the pay group decides; it cannot change once the group has periods). A scheme by rate only and a person not registered are left alone. The limit table of a share is a rate, not an amount, so leaving it out is right (read).
- **Approved runs.** A weekly run that was approved before the check knew better goes back to "calculated" at the lock (409, the flag named, amounts unchanged). A monthly run whose approved overtime nothing pays, with none of the new marks on it, was locked (200): a new warning sends nothing back.
- **No amount changes.** The engine, the snapshot and the calculators are not in the diff and the engine version is the same; results, snapshots and traces keep their hashes through validation and acceptance. The year simulation passes with its book unchanged; four of its pay parts now say "not taxed", which changes no figure.
- **Who sees what.** With the shipped roles, the people in no pay group are shown to payroll officer, payroll manager, payroll approver and auditor; HR administrator, line manager, employee, finance approver and tenant administrator are refused (403) as before. Only the payroll manager may accept, and only with a reason. A person with rights over runs and none over people gets the number and no name, and cannot accept. No answer holds an amount; the settlement names the fund and no balance.
- **Unpaid leave taken twice (B120)** compares with what the engine does: a formula reads the full amount of a part, so a deduction built on a part that got smaller does take the days twice. No false alarm was found; a deduction built on a percentage of a part that reads `$paid_days` is missed (read, rare). Unpaid absence is left out, as the handoff says.
- **Waiting requests:** leave that begins before the month or ends after it is counted, also its cancellation; drafts and requests of another month are not.
- **Kinds of leave (B23):** a sent request or a ledger entry fixes both switches, for a person and for a pack; the whole upgrade is refused with the reason. A draft is planned again when it is sent, so changing a kind that only has drafts is safe (read).
- **Field tasks (B26):** a task handed in, closed or shared with a colleague holds nothing up. Provident fund (B31): a reminder, no open item.
- **The check list (A16)** knows every word of the server, and one it does not know is shown as it is. The texts removed for size are used nowhere.
- **No statutory value** is in the code. English and Urdu are complete (text gate: 0 failures).
- **Speed, 10,000 people** with a tax rule, where everybody got a warning (4 processors, other tests running beside it): validation 6.9 s, list of warnings 0.3 s, the same with 2,000 people in no pay group 0.4 s, check list 0.2 s, lock 6.8 s. The number of queries does not grow with the people: the lines of a run are read once instead of twice, and the tax policy is read per last day, not per person (read).

## Run here

Solution build (0 warnings). Unit 2,908, architecture 99, payroll runs 173, leave 65, separations with settlements, pay set-up and compliance 107, attendance lock and consequences with packs and claims 73, year simulation 98 of 98: all passed. 128 web tests of the pages touched. Not run: the full integration suite, the tenant-isolation suite and the browser files.

## Notes, not findings

- **No CI has run on this head.** The next push needs a full run.
- In a pay group that is not monthly everybody gets "minimum wage not checked" in every run while that check is on. That is true, and it is one more line for each person each week; it ends with the professional's answer (checklist B13).
- After the update a company with a tax rule may see "nobody said whether it is taxed" for everybody at once, when a common pay part has no word. One new version of that part ends it. The list shows the first 2,000 people; the choice by flag still reaches a stop among them. The release notes should say it.

# Re-check of the repairs, 2026-12-29

Head `03d573cb44cc00263662e31b27459f8afba7a0cc`. Every step of the first review was repeated on the real API host, the real worker and PostgreSQL 16, and everything that changed since `058d5d29` was read. The gap-list documents that came with the join were not reviewed.

**Verdict (`03d573cb`): DO NOT MERGE YET.** All nine findings are repaired. One new Medium finding, in the rule that came with the repair of M2 and L2. No security or access finding.

## The nine findings

| No | Now |
|---|---|
| M1 (R-3490) | **Closed, run.** One of three calculated afresh after the first tax part: all three are still named. |
| M2 (R-3491) | **Closed for a salary by days or hours worked, run.** No warning and no approval; a deduction that reads the absent days still asks for its approval. Pay typed for the month: M5 below. |
| M3 (R-3492) | **Closed, run.** Not checked while created, calculating, calculated, after an exclusion and after a recalculation; checked after a validation. |
| M4 (R-3493) | **Closed, run.** In the group from the 20th: named on the row and in the check list. A leaver taken out of the group the day after the last day, and somebody who joins on the 20th, are not named. |
| L1 (R-3494) | **Closed.** A month closed before answers 1, not 0 (run); the waiver of a penalty is counted (the builder's test, which fails without it). |
| L2 (R-3495) | **Closed, run.** A tax part, an empty part and an allowance of 1 silence nothing. |
| L3 (R-3496) | **Closed, run.** Named again. Somebody who was in a group only before the accepted month stays accepted. |
| L4 (R-3497) | **Closed, run.** 13 different breakages on purpose, in three broken copies so that none hides another, the four of the first review among them: each one was noticed. |
| L5 (R-3498) | **Closed, run.** The companies without the check are counted and named. |

## New finding

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **M5** (number from the coordinator; the open rest of R-3491 and R-3495) | Medium, run | `PaySetupChecks.LargestFollows` | **"The main pay is paid in full" is said of people for whom it is not true, because the largest amount of *this month* decides.** (1) **Pay typed for the month** (piece work, commission, a bonus) counts as pay in full. Piece work of 25,000 as the only pay: named for one unpaid absent day, and for two days of unpaid leave. 20,000 by attendance and 25,000 commission: named for both, although the 20,000 had already become 10,000. 30,000 by calendar days, rightly cut to 25,000 for five days of leave, and a bonus of 60,000: named. Pay for overtime does the same (10,000 basic cut to 8,333, overtime 12,000). For piece workers and sales staff that is every month with a day away. (2) **A whole month of unpaid leave** with a basic salary worked out by a formula or a percentage (60% of the gross) and a telephone allowance of 3,000: the basic was 0, only the 3,000 was paid, and the person was named, in each month of a long leave. Who believes the warning deducts by hand what was already left out. Before the repair unpaid leave beside a part that follows the days was silent (read), so most of this is new; the thought of the largest earning came from this review (L2), which did not think of typed pay. The other way round, a typed amount whose part carries "calendar days" and is larger than a fixed basic silences a right warning (read). | Compare only the standing parts of the salary: leave out parts "entered for each period" and parts that read a quantity of the month such as overtime. Without any standing part, say nothing. For a month wholly away treat a formula or percentage part that follows the days like the pay for each day (`per_day`), which is right already. Tests: the cases above. |

## Run here on `03d573cb`

- Solution build (0 warnings); unit 2,913; architecture 99; payroll runs 178; leave 66; separations, settlements, pay set-up and compliance 108; year simulation 98 of 98; 52 web tests of the pages touched; text gate 0 failures; `scope-ledger.py --check`. All passed.
- Attendance lock and consequences, packs, claims: 73 of 74. **The one that failed is not from this part:** `AttendanceConsequenceTests.review_3_FR_HRM_ATT_12_…` takes "today + 2" and "today + 3" and expects both in one month. On 29 December they are 31 December and 1 January. It fails on every branch whenever the day after tomorrow is the last of a month; pull request #505 does not cover it. It passed the day before.
- Speed, 10,000 people, a fifth on unpaid leave and a tenth partly without a pay group: validation 5.0 s, check list 0.1 s, list of warnings 0.2 s, lock 4.9 s.
- Held again: an approved weekly run goes back at the lock (409, amounts unchanged) and an approved monthly run with only new warnings is locked (200); the shipped roles see and may accept the same as before.
- Not run: the full integration suite, the tenant-isolation suite, the browser files. **No CI has run on this head** (the runs were cancelled).

## Notes, not findings

- The check list keeps naming somebody whose missing days were accepted in the run (the builder says so). It stops nothing and ends with the month.
- The four raised size allowances in `web/apps/web/budget.json` are the product owner's decision R-3538 and came with the join.

# Second re-check, 2026-12-29: the repair of M5

Head `746ae18df19061f3b1f5cd2fb3f6e2032bb8b784`. Since `03d573cb` only the rule of the main pay, its tests and its texts changed; all of it was read.

**Verdict (`746ae18d`): MERGE**, once the required checks of CI are green on it. High 0, Medium 0, one new Low finding that need not hold up the merge. No security or access finding.

**M5 (R-3495a): closed, run.** The check asks the calculation engine what each pay part gives in a whole month worked in full, and compares those amounts instead of this month's. That is better than what this review proposed. On the real API host, worker and PostgreSQL 16:

| Case | Now |
|---|---|
| Piece work of 25,000 as the only pay; an absent day, or two days of unpaid leave | silent |
| 20,000 by attendance and 25,000 commission; the same two | silent |
| 30,000 by calendar days and a bonus of 60,000; 10,000 by calendar days and overtime of 12,000; five days of leave | silent |
| A whole month of unpaid leave, basic by formula or percentage, telephone allowance of 3,000 | silent |
| 20,000 by calendar days and 25,000 commission, one absent day | named, and right: calendar days pay the absent day |
| 30,000 paid in full beside 60,000 typed on a part with "calendar days", five days of leave | named; silent before |
| Fixed salary in full with a tax part, an empty part or an allowance of 1 | named, as before |

The other findings were repeated on this head as well (M1 to M4, the zero of L1, L2, L3, the lock of runs approved before): nothing went back.

## New finding

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **L6** (number from the coordinator) | Low, run | `PaySetupChecks.Standing` | The whole month is worked out with every quantity at zero, also `$absent_day_divisor`, which is a ratio and no quantity. A main pay whose formula divides by it without a guard (`X - X / $absent_day_divisor * $unpaid_absent_days`) then gives nothing, no part stands, and unpaid leave paid in full is not named. With the guard the runbook asks for it is named. Such a formula stops the calculation in every month without an absent day, so hardly anybody can have it. | Keep the divisor's own value in the whole month. |

## Run here on `746ae18d`

- Solution build (0 warnings); unit 2,914; architecture 99; payroll runs 179; compliance, settlements and pay set-up 86; attendance lock and kinds of leave 27; year simulation 98 of 98; text gate 0 failures; `scope-ledger.py --check`. All passed.
- Six deliberate breakages of the new rule: five noticed. The sixth (two pay parts of exactly the same size, one following the days) changes nothing that matters.
- 10,000 people, a fifth on unpaid leave: validation 4.9 s, list of warnings 0.4 s.
- Not run: the full integration suite, the tenant-isolation suite, the browser files. **No CI has run on this head.** On 29 December one test fails on every branch because of the date (see the first re-check).
