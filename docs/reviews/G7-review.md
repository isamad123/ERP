# Review of G7: corrections in payroll (pull request #534)

Fresh review, class B, Opus, high effort. Reviewed head `a162ca2c42c3ed81e8839bee20f3c4801575ca42` against its merge base with `main`, `32c6e2ef`.
Measured against `docs/slices/G7-payroll-corrections.md`, lines B25, B34, B38, B39, B40, B77, B88 and B90 of `docs/release/release-1-gaps.md`, rulings R-3760 to R-3769, FR-XM-05, -26, -27, -32.
**Run** means reproduced with throwaway tests on the real API host, the real worker and PostgreSQL 16. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository. Trial repairs were made in a separate copy only.

**Verdict (`a162ca2c`): DO NOT MERGE YET.** High 1, Medium 2, Low 6, and one point whose details are with the coordinator.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **H1** (R-3817) | High, run | `RetroLocking.TrueUpAtLockAsync` (`a.UpdatedAt > taken`); `RetroCauseConsumer` | **Money that was promised back never comes when attendance was closed by hand before payroll was calculated.** HR closes the month, a deduction is waived (or a day corrected) and approved, then payroll is calculated and locked. Three late days, one free, 300 each: payroll took 600, and no difference was written, at the approval or at the lock. Due was 300 back. The event of the approval finds no finished run and leaves the month to the lock; the lock only looks at corrections approved **after** the run read its data; and the run reads the deduction as it was closed. The page and the notice told the employee "Money comes with your next salary". A month closed by hand is never opened again, so the adjustment is the only way HR has. A run cancelled and made again after the approval has the same gap (read). The gap is older for the day itself: a day corrected to absent in the same order was still paid (100 for the day). With G7 it also reaches lateness and waivers, which are promised here. | At the lock, ask for everybody the run pays who has a decided adjustment in the calendar months, whenever it was decided: the comparison writes only what is still owed. Tried by leaving out `a.UpdatedAt > taken`: the waiver gave 300 back, the corrected day gave 300 back and took the 100. A test for each order. |
| **M1** (R-3818) | Medium, run | `AttendanceAdjustmentHandler.LatenessAsync`; `LeaveTransfers.AfterLastDayAsync` | **Leave given back to somebody who has moved to another company reaches nobody.** Ten days, one taken for lateness, nine moved along. The late day was then corrected: the day came back on the old, ended employment. The new company still has nine, the page of the transfer says "posted" and lists nothing left behind (it leaves reversals out), the nightly job does nothing, and the employee was told "Leave is back on your balance". After a final settlement that has paid the leave the entry is made in the same way, and nothing pays it (read); that money for a settled leaver needs a hand is known (R-462). | When the employment has ended and its leave was moved or settled: do not tell the employee that it is back; tell HR, as for a closed leave year (`penalty_leave_kept`), and show such an entry in the list of what stayed behind. Moving it along by itself would be better still, but needs a ruling. |
| **M2** (R-3820) | Medium, run (accepted), read (paid) | `GratuityCheck`; `GratuityExitReason.Of` | **A reason for leaving typed wrong in the gratuity rule pays the gratuity without a word.** A rule with `excludedExitReasons: ["misconduct_typed_wrong"]`, a code that is on no list, was accepted and put in force. The comparison is exact, so somebody dismissed with the code `misconduct` "earns", and the settlement pays in full. A paid settlement is never changed. The kinds of leaving beside it are a closed list, so the same slip is refused there. | Refuse a code that is not on the customer's list `hrm.exit_reasons` when the version is activated, or warn there and mark the step in the settlement. |
| **R-3819** | – | – | Details with the coordinator. | – |
| **L1** (R-3821) | Low, run | `TableCorrections.ApplyAsync` (`for update of r`); `PayInputService` | **Two people at the same moment get a bare error instead of an answer.** (1) Approving a corrected table while a run of its months starts to calculate: a deadlock in 3 of 9 rounds, the approval failed with a server error. Nothing was wrong afterwards: the run used the old table, the table was unchanged, the request still waited. (2) An amount entered for a year that is being taken away: a server error in 3 of 8 rounds; the period was gone and no amount was left. | (1) `for no key update of r`: tried, 9 of 9 rounds went through. (2) Answer the missing period in words. |
| **L2** (R-3822) | Low, run | tests | **Eight of thirteen deliberate breakages went unnoticed.** Not noticed: deductions given back in **another** pay period of the calendar month when both are finished; the same when the other run is locked later; a bonus taken back for good still blocking its month; corrected tables of a company shown to payroll of another company; the runs not held while a table is corrected; a waiver whose leave year closes while it waits; what earlier corrections gave back counted as given back again in the notice; a run opened again no longer counted as a finished one for a table. The first four work (tried here, or read for the tables), but nothing would tell. Noticed: a held salary counted as paid, a salary corrected without a second person, overrides of runs out of scope shown, the wrong word for what uses a year. The thirteenth, replaced salaries counted as in force, was hidden behind another breakage. | A case for each, first those with money: weekly pay across two weeks, and the bonus. |
| **L3** (R-3823) | Low, run | `RetroTrueUp`; `LatenessAsync` | **Leave and money behave differently when a day is corrected back to late.** Money given back is taken from the next salary again (600 back became 300 back); leave given back stays. R-3760 says that a correction never adds a deduction; the slice does not say which of the two is meant here. | A ruling, then one behaviour for both. The page should say before sending that money would be taken again. |
| **L4** (R-3824) | Low, read | R-3769, `contracts.md`; `PayCutoffReminderJob.PeriodsMissingAsync`; R-3765 | **The register and the program say different things.** Register and contract: 0 switches the reminder of the next pay year off. The program, and the help of the setting: 0 reminds on the last day and after it. There is no way to switch it off. R-3765 also names the parameter `service.excludedExitReasons`; it is `entitlement.excludedExitReasons`. | Decide which is meant and make both the same; correct the name. |
| **L5** (R-3825) | Low, read | `hrm.statutory_table_correction_refusal` | **A locked company fund does not hold its table.** The question looks at pay runs only. A fund year (`hrm.company_contributions`) that was worked out with a rate table and locked, in a company whose finished payrolls all lie before the first day of that version or which has none yet, does not stop the table from being corrected or taken away. The amounts of the fund are stored and do not move; the table they were worked out with is gone. | Count an approved or locked fund year whose table day is not before the first day of the version. |
| **L6** (R-3826) | Low, read | `RemoveAsync`; `PayCalendarService.UsesAsync` | A loan change that names one of the periods (`hrm.loan_adjustments`) and other uses not on the list are refused by the database, with an empty list of uses: "something already uses them", and the page cannot say what. | Add the loan changes to the list; for the rest say that it is something else. |

## What was tried and holds

- **Once and only once.** Two corrections of two days approved at the same moment, four rounds: each deduction came back once. Waived and then corrected, corrected while a waiver waits, every day corrected, the last late day before the first: always right, never twice.
- **Money by hand, monthly pay.** Four late days, one free: 900 taken. The fourth waived: 300 back. The same day corrected too: still 300. The first corrected: 600. The run opened again, calculated afresh and locked: 900 taken again, still 600 owed, nothing doubled. The next month paid the 600.
- **Weekly pay.** Late on Monday and Tuesday of one week and on Monday of the next: 300 in each week. Monday corrected: 300 back in the first week. Tuesday corrected as well: 300 back in the second week, both when its run was finished and when it was only calculated and locked later.
- **Contributions by hand** (TEST figures): 6% of 40,000 and 10,000 of an earlier month under a ceiling of 45,000 gives 2,700 with `this_month` and 2,400 with `not_counted`; without the word the person is not calculated and the stored data has no trace of the new word.
- **Closed months.** The deductions, days, results and runs of closed months kept their rows in every case. What comes back is dated in the next open month.
- **B34.** A bonus taken back: its run is paid at once and closes. The month does not close while the bonus still waits, closes after it is cancelled, and a salary taken back still needs its correction run. Advances, expense payments, held releases and settlements cannot be taken back at all, so none of them can be called paid without money (read).
- **B38.** Every record that names a pay period is held by a foreign key (the lines of a result through their result), so nothing can be left without its period, also at the same moment: in eight rounds either the amount stayed and the year was refused, or the year went and no amount was kept.
- **B39.** Off-cycle, early-salary, correction and settlement runs all count, whatever their kind. A person left incomplete always gets fresh data, so no old table comes back through stored data (read). The database refuses a version that a run rests on even when the transaction names it.
- **B90.** Every reader of salaries was looked at. Those that ask for a day never find a replaced salary; those that ask for a span leave it out. A correction that became stale while it waited is refused. Always a second person, who must be able to see the amounts.
- **The two reports.** Administrators and auditors with the right for all companies; payroll only the runs in scope and tables of its companies; an employee outside the reader's scope is not numbered. No amount is taken from the record (a reason is free text). No case, file or relations event is of this kind. The file is made with the same right, and a file exchange cannot send it, because the audit lists stay inside.
- **No statutory value** is in the code.

## Run here

Solution build. Unit 2,974, architecture 102, year simulation 98 of 98, payroll runs 185, attendance and pay set-up 160, payments with settlements and payslips 43 of 44 (the one needs a PDF tool this machine lacks), tenant isolation of the addresses touched 51, web 412: all passed but for the one named. Leave, compensation and audit 444 passed. Of loans and phones 88 cases had passed and none had failed when this was written; that run was not finished.
With the trial repairs of H1 and L1 (1) in a copy, the differences, the tables and the locks of runs (26) and the year simulation (98) pass as well.
Not run: the browser files, the full integration and isolation suites, the secret scan.

## Notes, not findings

- **No CI has run on this head.** The next push needs a full run.
- A waiver asked for in an open month that still waits when the month is closed cannot be approved any more, as before. It has to be rejected or withdrawn and asked for again; only then does it become an adjustment.
- The days of the report are days of UTC, as on the other tabs of the audit page: a decision before five in the morning in Pakistan stands under the day before.

# Re-check of the repairs, 2026-12-30

Head `9d2a1debd97a254b82642207db43e19216ed8152`. Read: the repair commit, and how the joined branch (`8cab4040`) was put together in payroll, salary and attendance. The other parts that came with that join have their own reviews and were not reviewed again. The throwaway tests of the first review were repeated on the real API host, the real worker and PostgreSQL 16, and new ones were added for what the repairs touch.

**Verdict (`9d2a1deb`): MERGE.** High and Medium are closed. One new Low, for later.

## The findings

| No | Now |
|---|---|
| H1 (R-3817) | **Closed, run.** Attendance closed by hand, put right, then calculated and locked: 600 taken, 300 owed, for a waiver and for a corrected day (there also the 100 of a day not worked). The next month pays it once. The year simulation closes one month by hand. |
| M1 (R-3818) | **Closed, run.** One day back after a move: 9 became 10 in the new company, 0 left in the old one. The same with a move after the first day of the next open month (the entry then stands on the first day after the last one) and with a correction approved **before** a move that takes effect later. The event sent again and the nightly job add nothing. |
| R-3819 | Details with the coordinator. |
| M2 (R-3820) | **Closed, run.** Refused with its field when it is saved; asked again when it takes effect. |
| L1 (R-3821) | **Closed, run.** Table corrected while a run is calculated: 9 of 9 rounds went through, tax right each time. Amount entered for a year that is being taken away: 8 rounds, never a server error; the three that came too late were refused in words. |
| L2 (R-3822) | **Closed, by the builder's tests.** Two of the eight were broken on purpose again (the runs held during a correction, the leave year that closes while a waiver waits), both noticed. |
| L3 (R-3823) | **Closed, run.** Both days late after all: 9 again, as at first. Two such corrections approved at the same moment, three rounds: taken once each. The impact and the page say so before sending. |
| L4 (R-3824) | **Closed, read.** Register, contract and program say the same. |
| L5 (R-3825) | **Closed, by the builder's test**, which fails without the rule. |
| L6 (R-3826) | **Closed, by the builder's test**, which fails without the line. |

## New finding, for later

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **L7** (number from the coordinator) | Low, run | tests | **Several lines of the repairs have no test.** 20 breakages in two copies; 10 were noticed, among them those of the High finding, the table lock, the company fund and the weekly pay. Not noticed: the entry put on the first day after the last one when the move came later (works, run here); the leave year in the new company is closed; the person has left the new company as well; leave of another leave year; leave that lapsed since; money of somebody who has left told to HR; what is said to be taken again when nothing was given back. All of them read right. Three more are with the coordinator. | A test for each, or one table of cases on `MoveLatenessAsync`. |

## What was tried and holds

- **Once and only once, again.** Two corrections at the same moment (four rounds), a waiver with a correction beside it, every day corrected, weekly pay in both orders, a run opened again and locked again: the same right figures as before the repairs.
- **The entry never disturbs the move.** Its pairs carry a reason of their own and stand after the last day, so the reckoning up to the last day does not see them; each has a source of its own, so the ledger takes it once.
- **Joined salaries.** A salary that was replaced by a correction is also left out of the letter's previous salary and of the check for a later salary of an offer.

## Run here on `9d2a1deb`

Solution build without errors; generator without differences; merged migrations unchanged; text gate 0 failures; licence self-test, shard and scope checks. Unit 3,081, architecture 102, year simulation 98 of 98, attendance with pay set-up and letters 212, leave with company moves 80, payroll runs 204, payments with settlements, company funds and rules 50, compensation 34, offers 28, tenant isolation of the addresses touched 51, 24 web tests of the pages touched. All passed.
Not run: the full integration and isolation suites, the browser files, the secret scan.

## Notes, not findings

- **No CI has run on this head.** It needs one full run before the merge.
- **The order of merging matters:** the head holds the joint branch with parts that are not in `main` yet. Merging this pull request brings them along.
- Leave of a closed month that is *cancelled* by an adjustment after a move still comes back in the old company, and the list of what stayed behind does not show it. The builder says so in the handoff note; it is older than this part.
