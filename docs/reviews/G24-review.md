# Review of G24: tax tables and the leaver's settlement (pull request #540)

Fresh review, class B, Opus, high effort. Reviewed head `597c1813ac4e40dec8d254807ec62b131858b1d8`. Read was the difference that is G24: 168 files against `9d2a1deb` (G7, #534) with `main` (#532) joined.
Measured against `docs/slices/G24-tax-tables-settlement.md`, lines B96, B97, B99, B100 and B101 of `docs/release/release-1-gaps.md`, the rulings R-3857 to R-3866, FR-XM-05, FR-XM-26, FR-XM-32. Numbers R-3910 to R-3919.
**Run** means reproduced with throwaway tests on the real API, the real worker and PostgreSQL 16, or on the pure rules. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository.

**The latest verdict is in the re-check at the end of this page: MERGE for `3f1d414876a25b9f69d4fe27db432feacbaa11db`.**

**Verdict of the first round (`597c1813`): DO NOT MERGE YET.** High 0, Medium 4, Low 1, and one entry with the coordinator. The heart of the part holds: the days are closed for the leaver only, nobody was paid twice or left out, and the limited sign-in opens nothing but the reviewed list. What has to change are two steps that say "done" or "asked" and lead nowhere, one case in which a leaver gets less than the company set, and a gap in the check of the tables.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3910** | Medium, run | `AttendanceAdjustmentHandler.OnOutcomeAsync` (`period.Status != "locked"`), `Attendance/Locking/AttendanceAdjustments.cs` | **A correction of a leaver's closed day can be asked for, but nobody can approve it while the month of the others is open.** The request is accepted (202) and stands with the approver. The approval answers 400 `errors.hrm.attendance.adjustment.period_not_locked`, although the day is closed. The request, the plan and the database rule know the closing of one person; the approval still asks only for the status of the month. The same handler ends the waiver of a lateness deduction (read). The request stays "submitted" until the month is locked or somebody rejects it. After "cancel and open the attendance again" it still stands. | Ask at the approval as at the request: closed for this person (`AdjustmentPlanner.LockedPeriodOfAsync` for the first and last day, under the lock of the period). Then "open the attendance again" must refuse while a correction of these days waits or is approved, as the reopening of a month does (S1.31, finding 2); otherwise a day would count directly and once more as a difference. If corrections are not wanted for settled people, refuse them when they are asked for, with that reason. |
| **R-3911** | Medium, run | `SettlementService.CancelAsync` with `openAttendance`; `canOpenAttendance` in `SettlementService.Documents.cs` | **"Also open the attendance again" answers "done" and opens nothing when the month itself is locked.** Settlement calculated, then the regular run of the month calculated, which locks the month: the page offers the box, the answer is 200 with `runCancelled: true`, the settlement and its run are cancelled with their numbers, and every day is still locked. The help text promises that the days "can be corrected again". Whoever settles after the month was closed, an ordinary case, meets it. | Look at the month first. Is it locked, refuse with a reason of its own that says what is possible (the reopening of the month while its run is not final), cancel nothing, and do not offer the box (`canOpenAttendance` false). A test with the month locked. |
| **R-3912** | Medium, run | `SeparationCompletionJob.DisableAsync` (the second pass) | **Somebody who leaves two jobs can lose the sign-in the company gives, seconds after getting it.** Two companies of one customer, the first without days, the second with 60. After the first exit the account rightly stays whole. After the second the account is limited, and in the same run of the job the second pass takes up the older exit, finds 0 days and disables the account: `disabled`, `leaver`, with the later day still in the row. The same follows (read) with one company, when the days of the older exit are over and its turn comes first, because the later one waited for open approvals. HR cannot give the sign-in back. Only customers with concurrent employments are concerned. | One decision per account, not per exit: the latest of "last working day plus days" over all exits of the person. At least: an exit with no days, or days that are over, never disables an account whose limited sign-in is open (`ILeaverAccess.StateAsync`), and only marks itself as done. |
| **R-3913** | Medium, run | `StatutoryTableChecks.Overlap` and `Warnings` (grouped by currency) | **Two lines for one amount pass when one of them has no currency, and a right table is warned about.** The currency of a line is optional and empty in a new line of the page. The first band of a tax table (nothing to pay) is easily left without one. (a) `[0, 600)` without currency and `[500, 1,200)` in PKR: no refusal. The calculation does not look at the currency of single lines, takes the first that fits, and so the overlap decides by chance, which is just what B96 is to stop. (b) `[0, 600)` without currency and `[600, …)` in PKR is right and gets two warnings, "no row for amounts from 600" and "below 600". People learn to press "Save anyway". (c) A real gap between two such lines is named as two other things. | Compare lines of the same key whatever their currency, as the engine reads them. Treat a missing currency as the table's one. Two different currencies in one slab table are a mistake too: the engine refuses such a table at the calculation. The unit test that expects `AAA` beside `BBB` to pass changes with it. |
| **R-3914** | Low, run | tests | **Seven of nine faults put in on purpose went unnoticed** (list below). | A test for each with the repairs, first the three about money and attendance. |
| **R-3915** | - | - | Details with the coordinator (R-2640). | - |

## What was tried and holds

- **Closed for one person.** The leaver's days up to the last one are closed for the engine, for the application's login and for the owner of the database; the day after and the colleague stay open. The closing is taken under the lock of the month, and the guards ask after they waited for it (read).
- **Not before the exit took effect:** refused on the last working day and before the night run, with the day.
- **Paid once.** The regular run leaves the settled person out. After "cancel and open again" without a new settlement the regular run takes the person in, with 9 of 31 days (17,419.35 of 60,000), and a new settlement is then refused because of that run. Made anew before that, the settlement gets a new run and number.
- **The others.** Their month locks later without asking about the leaver again, and opens again for a correction although the leaver is settled; the leaver's days do not move.
- **Who opens.** The maker cannot. Somebody with the right to approve who made this settlement cannot either; another payroll manager can. Nothing opens while the run is in approval or final.
- **The limited sign-in.** Every address of the host was asked by the builder's test, run here: only the 17 of the list answer. Another person's letters and payslips are "not found" although the account still holds payroll roles. The end counts from the next request with an old token. The app's sign-in is refused, the phone is told to erase. The limit cannot be written through the address of users. Roles given later add nothing (read): the rights are cut at every load.
- **Tables.** An overlap in one currency is refused on entry, in a correction and in a pack, also when "accepted" is sent. Warnings come before a request exists, and the second person reads them with every line. A month calculated meanwhile is named to the second person. The first possible day is right. No shipped table is touched, no statutory value is in the code.
- **Finance approver** reads the settlement of the request and is refused every step.
- **Database.** Columns are only added; the four replaced functions keep the text they had but for the closing (compared with S1.31).
- **English and Urdu:** the text gate has 0 failures; the new Urdu texts say the same (read; no native reader has seen them).

## Faults put in on purpose

Nine faults, against the tests of the settlement within the month, the leaver's sign-in and, for the first six, the attendance lock and the leaver's phone.
**Noticed:** the end of the sign-in ignored by the gate; a finished settlement stopping the others' month from being opened again.
**Not noticed:**
1. Closed days counted again as unfinished when the month of the others is locked.
2. "Open the attendance again" allowed to somebody who worked on this settlement but may approve.
3. A settlement calculated without the days being closed (the last check in `PayCalculator`).
4. The closed day no longer called locked where a correction is planned (this is why R-3910 was not seen).
5. Remembered browsers not ended when the limit begins.
6. The limited last administrator still counted as an administrator (a comment in the test promises it, no line asks it).
7. The rights of a leaver no longer cut to the own records (the permissions alone still hold today's addresses).

## Run here, on the head as it is

- Solution build. Unit 3,088, architecture 103, all passed.
- Integration, all passed: settlements 25; separations, exit review, table corrections and table packs 32; the ten `G24` cases, that of the phone included.
- Year simulation 98 of 98, with the leaver of 12 November settled on the 17th.
- Tenant isolation of the addresses touched (settlements, separations, tables, own account and menu): 26 passed.
- Not run here: web unit and browser tests, the whole of `Devices`, the attendance lock on the unchanged head (its tests passed with the first six faults in place), other integration groups. The head carries `[skip ci]`: no check of GitHub has run on it.

## Notes, not findings

- Somebody hired again while the sign-in is limited keeps the limit until an administrator acts. The runbook says so; nothing tells HR at the hiring.
- Every request now reads the account once more (R-3866, with #528).

# Re-check of `3f1d414876a25b9f69d4fe27db432feacbaa11db`

One pass over the repairs (`8a6330de`, `c902e79b`) and the hand-made parts of the last join. **Verdict: MERGE.** The four medium findings and the low one are closed. One new low finding for later.

| No | State | How it was checked |
|---|---|---|
| R-3910 | Repaired | The approval now asks whether the days are closed, for everybody or for this person, under the lock of the month. Run: approved while the month of the others is open. "Open the attendance again" is refused while a correction waits or was approved, and works after a rejection. |
| R-3911 | Repaired | Refused before anything is cancelled, with the reason; the page does not offer it. Run with the month locked: settlement and run stand as before. |
| R-3912 | Repaired | One decision per account, the latest day of all exits. Run with three pairs of jobs over two nights: the sign-in stays until the right day, and ends where no exit gives a day still to come. |
| R-3913 | Repaired | Lines of one key are compared whatever their currency; a second currency is refused on entry, in a correction (the same check) and in a pack. Run: the overlap beside a line without a currency is refused. |
| R-3914 | Repaired | Each of the seven faults has a test that asks for the thing itself (read). The builder put the faults in again; that was not repeated. |
| R-3915 | Repaired | Details with the coordinator. |

## New, low, for a follow-up number

**R-3916, run.** `AttendancePeriodLocks.ReopenRefusalAsync`. **An approved correction of a settled leaver keeps the month of the others from being opened again, for good.** A month is not opened while a correction of its days waits or was approved and not yet paid. The correction of somebody who has left is never paid by a run (the runbook says: by hand), so it stays "approved". Tried: leaver settled, a day corrected and approved, the regular run calculated, then the month to be opened again: refused with `errors.hrm.attendance.lock.adjustments_open`. R-3859 says that an error in the month of the others can still be corrected after somebody was settled. Nothing is paid wrongly, the answer names the reason, and single corrections remain possible. Repair: leave out corrections whose days a final settlement has closed for that person; those days stay closed anyway, so nothing can count twice. With a test.

## Run on this head

Solution build. `MidMonthSettlementTests` and `LeaverAccessTests` (9, the question to every address included), `TableCorrectionTests` and `StatutoryTablePackTests` (12): all passed; the only red line was the question for R-3916, put at the end of one test for this purpose and not in the repository. Not repeated: what the builder ran (unit, architecture, the other integration groups, year simulation, isolation, web, browser). No check of GitHub has run on this head: it needs one full run before the merge.
