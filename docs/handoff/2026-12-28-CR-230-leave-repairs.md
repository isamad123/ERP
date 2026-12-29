# 2026-12-28 CR-230 leave repairs (R-3230 to R-3241, R-3430 to R-3438; class B)
## Built
- **Year end, grants, expiry**: HR Admin starts them on their pages with its leave rights (`Leave/LeaveRunService.cs`, `modules/hrm/leave-run.tsx`); the page follows the job and shows its end. The job centre and the roles are unchanged.
- **Changing approved leave**: the preview is told which leave it changes; the figure after a change that starts earlier is right (`LeaveRequestPlanner`: days given back count from the day they were taken on).
- **Returned requests** on My leave and the phone: the approver's words, correct and send again, or withdraw; a returned cancellation too.
- **Balance**: "approved, still to come" and what is left after it (`LeaveAhead.cs`), on My leave, the phone and the ledger.
- **Hours** as hours in titles (`title_when` in `workflow.json`) and in the report of waiting requests.
- **Company move and late leaving**: `LeaveLots.Project` (an entry that takes a grant back uses leave without a last day first) and `LeaveExpiries.TakeBackAsync`.
- **Entries by hand** in the leave ledger: for others only (`Employments/OwnEmployment.cs`); the pages say so before anything is typed.
- **Punches and rosters** (R-3239): the same rule and check. The roster page says when the planner was left out.
- **Leave that has begun** (R-3240) is cancelled only with an approval, on the web and the phone.
- **Small ones**: the reason of a blackout and the days of notice needed in a refusal; words instead of codes on Leave rules; the reason in the approval task; employees chosen by name; no leave type whose rule is for somebody else (another gender); tentative holidays marked; month names; "Save as draft"; the restriction form names the two dates; the closing day of optional holidays in the company's time.
## After the review
- `LeaveReversals.CountsFrom`: **whoever cuts a list of ledger entries at a day asks it**; `LeaveBalances.LinesAsync` already does. New reversals of a change stand on the day of the leave they take back.
- `LeaveRequestPlanner` asks `LeaveCancellation.RefusalAsync` for the leave a change replaces, and counts notice to the first new day; `LeavePlan.Returned` is the line "given back".
- `LeaveYearEndPlanner.ConfirmationWaitsAsync` guards the preview; `EmploymentService` refuses to link, change or remove the user of one's own employment.
- Joined with #501 (R-3433): a new figure worked out from leave goes into `LeaveNames`; `title_when` and `closed_title` stand side by side, and the closed title wins while a customer classed one of the fields; `OwnLeaveRequest` judges a preview by the request it names.
- A grant HR takes back by hand counts like the correction of a leaver (R-3233): an old account in which that happened may get a lapse in the first night after the update. Right by the rule.
## Server
Four addresses (`docs/registers/contracts.md`), no table, migration, permission, setting or role change. Kernel, additive: `WorkflowTitleWhen`, `JobRunState.CompanyId`.
## Tests
Cases named `CR_230` in `LeaveRequestTests.Repairs.cs`, `HolidayTests`, `RosterTests`, `AttendanceCaptureTests`, `SettlementTests`, `LeaveRequestUnitTests`, `WorkflowStartupCheckTests`; web `leave*.test.tsx`, `rosters.test.tsx`, `leave-restrictions.test.tsx`; phone `leave/screens.test.tsx`.
## Not built
D6, D8, D16, D22: reasons in `docs/slices/CR-230-leave-repairs.md`.
## Open
- A cancellation that was sent back is asked again or taken back on the web; the phone offers nothing for it yet.
- Titles of requests in hours made before this change keep their old title.
- Urdu texts to review (R-062).
