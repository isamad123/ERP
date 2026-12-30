# G24 Tax tables and the leaver's settlement
Status: **APPROVED**: the product owner ruled that all gaps of groups A and B are built in Release 1 (R-3260); the coordinator gave this part out on 2026-12-30. The recommendations below stand as rulings (CR-083). Change request CR-261, numbers R-3857 to R-3866.
Release: 1.        Class: **B** (pay, attendance lock, final settlement, sign-in).        Model: **Opus, high effort**; the coordinator starts a fresh review before the merge.
Requirements: FR-HRM-PAY-17, -21, -26, -27; FR-HRM-ONB-17; FR-HRM-ATT-17; FR-KRN-IAM-04; FR-XM-05, FR-XM-26, FR-XM-29, FR-XM-32; GHR-06.
Lines of `docs/release/release-1-gaps.md`: B96, B97, B99, B100, B101.
Builds on: G6 and G7 (pull request #534), S1.36b (tables), S1.31 (attendance lock), S1.39b (off-cycle runs), S1.43 (settlement), S1.25b (leaving), S1.94b (last day of an account), S1.23b (packs).

## Goal (plain language)
A wrong tax table is noticed before it is used, and somebody who leaves in the middle of a month can be settled at once, sees the own settlement and nothing else, and the person who approves it can open it.

## Rules for the whole part
- No tax value stands in code and no shipped table is changed. A warning never judges whether a rate is right.
- What a payroll run read of somebody's attendance is never changed afterwards (FR-XM-26). Nobody is paid twice for a day.
- The limited sign-in is closed by default: an address is open to it only when it says so itself.
- Without the new setting everything about sign-ins stays as it is today.

## Build
| Line | What is built | What stays as it is |
| --- | --- | --- |
| **B96** (R-3857) | Two lines of a table that cover the same amounts (or the same key) are **refused**: on the page, in the interface and in a pack. A **gap** between two bands, amounts below the first or above the last band without a line, and a **rate above 1** are **warnings**: the page shows them and saves only after "Save anyway"; the second person reads them, and now also the lines themselves, on the approval page; the preview and the approval of a pack name them for each table. | Values are not judged. A table that is already in the database stays. A pack is not stopped by a warning. |
| **B97** (R-3858) | A new version that starts inside a month already calculated is refused **when it is entered**, with the first day that is possible. When the month was calculated while the request waited, the second person reads the same reason instead of an error without text. | The rule itself, and the database's own check. |
| **B99** (R-3859) | A final settlement is worked out **once the last working day is over** and the exit has taken effect (the night after it). Attendance is finished and closed **for that person only, up to that day**: unfinished days, open exceptions and waiting requests of this person are asked about, nobody else's. The closed days stay closed, whatever happens to the month of the others. When the month is closed later, the leaver's days are not asked about again. | The regular run leaves the leaver out, as before. The month of the others is no longer closed by a settlement. |
| **B99** (R-3860) | A settlement that was worked out with wrong attendance: "Cancel and open the attendance again", by somebody who may approve settlements and did not work on this one, with a reason, while its run is neither in approval nor final. The run is cancelled with its number, the days open again and are worked out again. | A final run never opens anything (FR-XM-05). |
| **B100** (R-3861 to R-3864) | A setting: for how many days after the last working day somebody who left may still sign in (0, the start value: not at all, as today). In that time the sign-in opens **only** the own settlement with its two letters, the own payslips and the own tax certificates, on the web page. HR sees the day at the exit and can end it at once. After the day the account is disabled like today. | `hrm.user_link.disable_on_separation` decides as before whether the exit touches the sign-in at all. Open approvals are handed over first. Somebody with another current job keeps the full sign-in. |
| **B101** (R-3865) | Whoever may read settlements opens the page: the finance approver opens the settlement of the request for reading. Buttons are shown only to whoever may use them. Amounts follow the salary class of the reader's role. | The rights of the roles. |

## Rulings
- **R-3857, warning or refusal.** Two lines for one amount can never be right: which one counts would be chance. A gap or a rate above 1 can be meant (a table of weeks of wages for gratuity has rates above 1).
- **R-3859, one kind of closing.** Every settlement run closes the person, never the month, also when the closing day is over. So an error in the month of the others can still be corrected after somebody was settled.
- **R-3859, not before the exit took effect.** Until the exit is recorded the employment has no end, and the run would pay the whole month.
- **R-3860, who opens.** Closed attendance is opened by two people today (S1.31). The same rule as for an approved settlement: a checker who did not shape it: neither the settlement nor its run. Refused, before anything is cancelled, when the whole month is locked (R-3911) or a correction of these days waits or was approved (R-3910).
- **R-3861, how the sign-in is limited.** `iam.users.access_limit` says so; the last day is the existing `access_valid_to` (S1.94b), so every place that knows the last day knows this one. All sessions and phones end when it begins. Every request asks the account. The person's rights shrink to the few that are open, always for the own records only, never more than the roles gave. Wherever an active account is asked for (approver, holder of a role, owner of a scheduled job, recipient), a limited one does not count.
- **R-3862, the web page only.** A phone app cannot be registered with a limited sign-in; the pages open in the browser of a phone. The app could show nearly nothing, and it may not grow.
- **R-3863, days after the last working day**, because this is the one day everybody knows from the start. 0 to 1,100, so that a company can reach the certificate of the tax year. More days wait for a second administrator, fewer apply at once (R-1251). Of several exits of one person the latest day counts (R-3912).
- **R-3864, who ends it.** Whoever may record exits for this person's company. It cannot be prolonged here; an administrator can move the last day in the account, not clear it, and the account stays limited. Switching the user off and on again gives the whole account back (somebody who came back).

## Data
- `hrm.pay_run_employees`: `attendance_closed_through`, `attendance_closed_at`, `attendance_closed_by` (a settlement run only; set once with the calculation, only forward; ends with the cancellation of the run). The guards of the attendance lock read it.
- `iam.users`: `access_limit` (empty, or `leaver`), written by the kernel only; `hrm.separations`: `access_limited_at` (when the exit gave the person the limited sign-in).
- Setting `hrm.sep.leaver_access_days`. No new table, no new permission.
- New addresses: `POST /api/hrm/separations/{id}/end-sign-in`, `GET /api/hrm/me/settlement/{id}/documents/{letterId}`.

## Acceptance
Every line has a test that fails without the repair and names its requirement. **Every address of the program is asked with a limited sign-in**: only the list in the test answers. The year simulation gets a leaver in the middle of a month whose settlement is paid before the month ends, and passes with its other figures unchanged. English and Urdu. Pages tested with real answers of the server (R-3441). No size allowance is raised.

## Not in this slice
Whether a value is right (payroll and tax professional). Correcting a settlement that was paid (FR-XM-27: later payment by hand). The phone app for people who left.
