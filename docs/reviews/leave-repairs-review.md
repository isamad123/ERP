# Review of the leave repairs (CR-230, pull request #506)

Fresh review, class B, high effort. Reviewed head `6d3444e68321c69ca09e57ad2b1efa4d52b5591a` against `origin/main` `6d8228df` (90 files). Numbers R-3430 to R-3438.
Measured against `docs/slices/CR-230-leave-repairs.md`, R-3230 to R-3238, FR-HRM-LVE-03 to -06, -09 to -11, FR-XM-05, -06, -26, -29, -30, -32.
**Run** means reproduced with throwaway tests on the real API host, worker and PostgreSQL 16 (and Chromium where it says so), with the shipped roles. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository.

**Verdict: DO NOT MERGE YET.** High 1, Medium 3, Low 5. R-3430 and R-3431 are to be repaired first; R-3432 and R-3433 are small and belong in the same round.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3430** | **High**, run; the cause is older (S1.32b) | `Leave/LeaveRequestHandlers.cs:128` with `LeaveRequestStore.cs` `LeaveUsage.ReversalAsync`; seen through `LeaveAhead.cs`, `LeaveLedgerService.ViewAsync`, `MyLeaveService`, `LeaveRequestPlanner.cs:300`, `LeaveTransfers.UpTo` | **Leave moved to an earlier day gives its days back too early, and between the new and the old days the account holds days that do not exist.** The reversal of the old leave is dated on the first day of the new one, the old usage stays on its later day. 10 days granted, 3 approved days moved two weeks earlier to 2 days: in the weeks between, My leave says balance **11**, "3 approved and still to come", 8 after that. Right is 8 and nothing to come. The preview of another leave says 11 before and 10 after, right is 8 and 7. **It also moves days that nobody has:** with a move to another company in that time the new company receives **11** days and the old account ends at **-3** (right: 8 and 0), against R-3234 and "never below zero". R-3232 repaired the preview of the change itself, not what its approval writes. | Date the reversal of a change on the day of the usage it takes back, always (pass no date). Tried here: with that one change both cases give the right figures, and all existing `FR_HRM_LVE_06` cases, the new one included, still pass. For entries already written, leave out a usage and its reversal together before cutting a list of entries at a day (`UpTo`, the preview's balance, `ViewAsync`, `LeaveAhead`). Tests: the balance on a day between the two leaves after the approval, and the company move. |
| **R-3431** | Medium, run | `LeaveRequestService.PreviewAsync`, `SaveNewAsync`, `SubmitAsync`; the check stands only in `LeaveRequestHandler` (`LeaveCancellation.RefusalAsync` of the old leave) | **A change that can never be approved is allowed and sent.** Four approved days, the first two in an attendance period payroll has locked. A change to the open days only: the preview says it can be sent, it is accepted and waits, and every approval is refused with "period locked". The employee can only withdraw, and meanwhile cannot cancel either. The same holds for a closed leave year. A change over the locked days themselves is refused at once, rightly. The preview also allows a second change while one is open, which saving refuses. | Ask the old leave the same question (`RefusalAsync`) in the preview, at saving and at sending, with the day and the way out (the attendance adjustment); in the preview also the open change. A test with a partly locked leave. |
| **R-3432** | Medium, run; older than this change | | Details with the coordinator (R-2640). | |
| **R-3433** | Medium, run on the join of #501 and #506 | | Where this change and #501 meet, see below. Details with the coordinator (R-2640). | |
| **R-3434** | Low, run; new | `Leave/LeaveExpiries.cs:20` called by `LeaveTransfers.PostAsync` | **A lapse is taken back that has nothing to do with the move.** Every lapse after the last day is reversed, also of leave that came into the old account only after that day. 10 days on the last day, 4 more dated ten days later and lapsed since, then the move is recorded: 10 are paid, the lapse of the 4 is taken back as well, and the old account stays at **4** for good (the nightly job does not let a piece of leave lapse twice). | Take back only lapses of leave that was there on the last day (the entry named by the lapse is dated on or before it). |
| **R-3435** | Low, run; reachable by HR since this change | `Leave/LeaveRunService.PrepareYearEndAsync`, `LeaveYearEndJob` | **A preview prepared again drops a confirmation that waits.** One HR Admin confirms, a second prepares once more: the first preview is rolled back without a word, and the approval is then refused with "not a preview" while the request stays in the list. The next round works. | Refuse with the existing `errors.hrm.leave.year_end.pending` while a confirmation waits. |
| **R-3436** | Low, read and run | | Details with the coordinator (R-2640). | |
| **R-3437** | Low, run; ruled 2026-12-28 | `LeaveRequestPlanner.PlanAsync` (notice) | **Inside the notice period approved leave cannot be made shorter, only cancelled whole.** With 60 days of notice an employee who wants to come back two days earlier is told that the type "requires more notice". HR can do it for them. | Recommendation: notice only counts for days the approved leave does not already hold. **Ruling of the product owner, 2026-12-28: "allow shortening approved leave".** Shortening needs no notice; days the approved leave did not hold still need it, as recommended. The reviewer's proposal for the build, not part of the ruling: a day counts as held only when the leave type stays the same. |
| **R-3438** | Low, run in the browser | `leave-parts.tsx` `LeaveSum` on the change page and the approval card | **The figures of a change do not add up for the reader.** Opened unchanged, the page says: this leave 2 days, balance before 10 days, balance after 10 days. The figures are right, but no line says that 2 days of the old leave come back. | A line "Given back from the approved leave". |

Nits, not numbered: (a) HR's ledger: once somebody is chosen the company cannot be changed, the page goes back to the person of the address (read; older). (b) Two files of the same name share one reason of refusal (`proof-files.tsx`). (c) A cancellation that was sent back can be asked again or taken back on the web only; the phone offers nothing for it. (d) R-3233 also counts for what HR takes back by hand: an old account in which a grant was reversed may get a lapse in the first night after the update. Right by the rule, worth a line in the hand-over.

## Would the tests notice?

- The new unit test of "leave to come" and the page tests use made-up entries in which the reversal stands on the same day as the usage. The approval of a change to an earlier day writes it on another day, so they pass although the page is wrong. The new integration test of an earlier leave stops at the preview, sends the change back and never approves it.
- The other made-up answers of the page tests were compared with the server (own requests that were sent back, the steps with their words, the refusal of a file, the run of the year end): they match.

## What was tried and holds

- **Whose leave.** Making, reversing and mapping entries of one's own employment is refused with 403 on both sides of a company move, also for an employment without a sign-in when another one of the same person has it. The page says so before anything is typed and shows no button (browser, shipped HR Admin). The grants, the expiry and the year end take a company and a year, never a person or a figure.
- **Year end with the shipped role, for one company only:** prepare, worker, preview, confirm, second person approves, 5 of 10 days carried over, the old year at zero. In the browser: prepare, follow, "the preview is ready", the run in the list; and "Post grants and accruals" to its end. Another company's run is "not found", an employee gets 403.
- **Longer and shorter:** approved by the manager, the old usage reversed, the new one posted, the balance right (moves to the same or a later day). Two changes at the same moment: one is accepted, the other told that a change is open. Another leave asked meanwhile counts the waiting change.
- **Balance and limit:** in the case of R-3430 the check of the lowest balance is right, so nobody can book more than they have; only what is shown and what a move takes along is wrong.
- **Returned requests:** the approver's words are read with the reader's own rights; only the sender can send again (kernel rule).
- **FR-XM rules:** entries are only added and each lapse is taken back once (FR-XM-06); a locked day of the new leave is refused (FR-XM-26); nobody decides their own request (FR-XM-32). Against FR-XM-30: R-3430.
- **Texts:** gate 0 failures; the new Urdu texts were read, no wrong meaning found (the language review R-062 stays open).

## Where this change and #501 meet

- `LeaveReportService.cs`, `PlainFigureTests.cs` and the register: git joins them without a conflict (tried with #501 `94564b57`); the joined solution builds and its 99 architecture tests pass. The report of waiting requests stays covered by #501, because hours are shown in the same column.
- One list of #501 has to be extended by this change (R-3433). **After #501 is merged: join `main`, extend it and add a case.** No test of either branch notices it.

## What was run

Solution build (0 warnings); unit 2,886; architecture 99; integration: leave 72, settlements and rosters 39, phone contract, pay gate and masking 27; isolation of the leave addresses 36; year simulation 98; web leave, rosters and requests 163; phone leave 43; browser `leave-screens`, `leave-admin` and a scenario of my own; text gate. My own cases: 8 (one of them twice, with the repair of R-3430 tried).

## What could not be checked

- A final settlement and the monthly amount set aside in the case of R-3430: read only. Both cut the entries at a day in the same way (`LeaveValuationRules.cs:97`, `LeaveLiabilityCalculator.cs:36`), so a leaver would be paid the days too; worth a case.
- The phone on a device; the other isolation shards, the right-to-left sweep and the other browser scenarios: left to CI, whose run of this head was cancelled. **A green CI run is needed before the merge.**
- Whether the Urdu reads naturally (R-062).

---

# Re-check of the second round (2026-12-29)

Head `8c5147cf9d6e48e271924afdb1f3ec63da18d7d0`, same reviewer. **Verdict: merge**, once CI is green on the head that is merged. High 0, Medium 0 open in this head; R-3433 waits on purpose for #501 and has grown (below).

| No. | Now | Checked how |
|---|---|---|
| R-3430 (High) | Repaired | The reversal stands on the day of the leave it takes back, and every reader that adds entries up to a day was followed: balances, own leave, preview, move between companies, expiry, year end, final settlement, amount set aside. The builder's case passes with new and with older entries. Own case: leave moved to before the expiry of part of the days, approved, expiry run: 11, 10 and 10 days on the three days asked, 10 in the ledger. |
| R-3431 (Medium) | Repaired | Preview, saving and sending refuse; the closed leave year is refused the same way (read). |
| R-3432 (Medium) | Repaired | Read, and the new case run. Details with the coordinator. |
| R-3433 (Medium) | Open on purpose | See "Where #501 and #506 meet now". |
| R-3434 (Low) | Repaired | New case run. |
| R-3435 (Low) | Repaired | Refused at the address and again in the job; new case run. |
| R-3436 (Low) | Repaired | New case run. |
| R-3437 (Low) | Built as ruled | Own case with half days and 90 days of notice: a day made shorter needs none, a half day made whole does, a new request does. |
| R-3438 (Low) | Repaired | Web and phone show what comes back. |
| R-3460 / R-3240 (new) | Holds | Own case: HR who is also the line manager cannot approve the cancellation they asked for, a second HR person can; HR's own leave that has begun waits too; the ledger refuses to reverse such leave by hand. Nothing comes back before the decision. |
| R-3239 (new) | Holds | Punches and roster days of one's own are refused, a group leaves the planner out and says so, also in a copy and at publishing. No other way in was found (read). |

Nit: in `docs/registers/contracts.md` the note on R-3239 was put into the middle of the permission name `hrm.shifts.create|update` (line of the shift and roster API).

## Where #501 and #506 meet now

At the first review Git joined the two without a conflict. With #501 at `9e71fde8` it no longer does: `workflow.json` (leave request and cancellation), `WorkflowContracts.cs`, `WorkflowCatalog.cs` and `WorkflowEngine.cs`. Both changed how the title of a request is made, so this is a decision about the code and not only about lines. Whichever is merged second carries R-3433, and **the joined head needs a short look before it is merged**. The points to carry over are with the coordinator.

## What was run

- Build of the solution: 0 warnings, 0 errors. Unit 2,887, architecture 99, all passed.
- Integration on PostgreSQL 16: leave 81; settlements, rosters and employments 111; compensation 34; leave contract, pay gate and baseline masking 27; year simulation 98; tenant isolation of the leave, roster, punch and user-link addresses 48: all passed. Own cases 3, all passed (not kept).
- Attendance: 97 passed, **1 failed, not because of this change**: `AttendanceConsequenceTests.review_3_FR_HRM_ATT_12_…` plans overtime for today + 2 and today + 3. On 29 December these are 31 December and 1 January, two months, so the monthly cap is not reached. This pull request changes neither the test nor the overtime code, and `claude/new-year-dates` does not change the test either. It fails for every branch on the 29th and 30th.
- Web: types, lint, 2,304 tests. Browser: `leave-screens`, `leave-admin`. Phone: types, lint, 769 tests, size budget. (In a first run two phone tests failed while the machine was overloaded, one of them seen to be a time limit; the whole suite passed when repeated alone.) Text gate: 0 failures.

Not checked: that the new cases fail on the code before the repair (the builder reports 7 failing); a phone; the other isolation shards and browser scenarios; how natural the new Urdu texts read. The CI run of this head was cancelled.

---

# The join (2026-12-29)

Head `a79b6498c8e5fb3e7007e892c83fbe1d4303ef77`, joined with #501, #502, #505 (`1be72610`), #508 and #511. Looked at: what was decided by hand in the two joins, not the other pull requests themselves. **Verdict: do not merge yet.** High 0, Medium 1, Low 0.

- **J1 (Medium, run, new in the join; the coordinator gives it a number):** one condition in `LeaveOwnAndAmounts.cs`. Details with the coordinator. The repair is one condition; it was tried together with a new case and the class of tests passes (4 of 4).
- **R-3433 is done otherwise.** The three figures are on the list; `hours` follow the same rule as `days`; of the three titles of a request the closed one wins; the check at start-up looks at all of them.
- The rest of the two joins keeps both sides (roster tests and texts, registers).

Run on this head: build without warnings; unit 2,927; architecture 102; integration: leave 79, rosters and settlements 40, classed pages, approvals and gates 31 of 32; web types and 194 tests of leave, rosters and requests; text gate 0 failures. The one failure is `PayGateTests` for the addresses of #511, known and not of this part. Not run: isolation, browser, phone, year simulation (they passed on `8c5147cf`).

## J1 after its repair (2026-12-29)

**Verdict: merge `a79b6498c8e5fb3e7007e892c83fbe1d4303ef77` together with the repair of J1 that stands in the coordinator's joined branch.** That branch is not pushed yet, so the repair was judged from its text and tried on this head: 17 combinations of what a request may name, on both addresses, also for a caller with two employments. The answer is right in each. No case is left open. The code that is merged needs to be the same condition as this text.
