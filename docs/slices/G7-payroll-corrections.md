# G7 Corrections in payroll
Status: **APPROVED**: the product owner ruled that all gaps of groups A and B are built in Release 1 (R-3260); the coordinator gave this part out on 2026-12-29. The recommendations below stand as rulings (CR-083). Change request CR-257, numbers R-3760 to R-3769.
Release: 1.        Class: **B** (pay).        Model: **Opus, high effort**; the coordinator starts a fresh review before the merge.
Requirements: FR-HRM-ATT-13, FR-HRM-PAY-01, -06, -10, -16, -17, -20, -26, -38; FR-XM-05, FR-XM-26, FR-XM-27, FR-XM-32.
Lines of `docs/release/release-1-gaps.md`: B25, B34, B38, B39, B40 (in part), B77, B88, B90. One small addition asked for by the coordinator: the reminder of the next pay year.
Builds on: G6 (payroll warnings), S1.29b (penalties), S1.31 (attendance lock and adjustments), S1.34a and b (calendar, salaries), S1.36b (tables), S1.37a and b (contributions, gratuity), S1.39a and b (differences, reversal), S1.38b (close), S1.82a (R-2170).

## Goal (plain language)
A mistake in payroll that was noticed late has a way back on a page, with a second person, and never by changing a month that is closed.

## Rules for the whole part
- A finalized run, a closed attendance month and a posted entry never change. A correction is an adjustment, a reversal or a later entry (FR-XM-05, FR-XM-26).
- Nobody approves their own request (FR-XM-32). No statutory value and no tax method is added.
- Without the new words, settings and steps every figure is the same as before, to the last byte of a snapshot.

## Build
| Line | What is built | What stays as it is |
| --- | --- | --- |
| **B25** (R-3760) | When a correction of a closed month is approved, the lateness of the whole calendar month is counted again with the corrected days. A deduction that is no longer due is given back: **leave** by an entry dated on the first day of the next open month, **money** as a difference in the next open run. The page of the correction says beforehand what would be given back. The employee is told; when leave cannot be given back because its leave year is closed, HR is told instead. | The deduction in the closed month stays as it was. A correction never makes a deduction for lateness larger than it was and never adds a new one. |
| **B25** (R-3761) | A deduction of a closed month can be waived. The request becomes an adjustment (new kind "waiver of a deduction") and goes the way of every adjustment, with the same second person and the same giving back. | An open month: the waiver of today. A waived day still counts among the late days of the month. |
| **B34** (R-3762) | When a payment is taken back and nothing of the run is left to pay, the run counts as paid at once, whatever kind it is (R-2170, until now for early salary only). A run that was already stuck, and a run that has nothing to pay at all, is finished by "Close". A bonus that was taken back and is not to be paid again no longer keeps the month open. | A salary that was taken back still needs its correction run before the month closes. A held salary is never counted as paid. |
| **B38** (R-3763) | "Take away the pay months of a year" on the calendar, for whoever may make them. Only while every month of the year is still to come and nothing uses it: no run, amount, loan instalment, rate, attendance result or adjustment. The refusal says what uses them. With no months left, the rhythm of the pay group can be changed. | Months in use. The way on is a new pay group; the runbook says so. |
| **B39** (R-3764) | The newest version of a tax or rate table can be **corrected from its first day**, or taken away so that the version before goes on. Always with a reason and a second person, and on the exception report. Only while no calculated run reaches its first day. A calculated run that is not final is cancelled first, by reopening its attendance. | A version that a final run may have used: a new version from the first month not calculated. How that works with a table read on the first day of the tax year stands in the runbook. A table of a content pack is corrected, never taken away. |
| **B40** (R-3765) | The gratuity rule may name **reasons for leaving** that earn nothing (for example dismissal for misconduct), beside the kinds of leaving it names today. The company or the professional fills it in; nothing is shipped. | **Left out:** the reliefs for donations and pension savings. The professional must give the rule first (R-473 a; go-live checklist). |
| **B77** (R-3766) | One report for a period of all decisions where a rule was overridden: warnings accepted, runs reopened, payslips taken back, tables corrected. When, what in plain words, who decided, who asked, about what, and the reason. A tab of the audit page for administrators and auditors, with a file; and a page of the payroll reports with the payroll decisions of the runs the reader may see. | The events are the ones recorded today. |
| **B88** (R-3767) | A contribution scheme may say how a pay difference of an earlier month counts in its base: **in the month it is paid**, or **not at all**. | Without the word the person is not calculated, as today. No shipped scheme gets the word: for EOBI and social security the professional decides (checklist B4). |
| **B90** (R-3768) | "Correct the salary in force": the newest salary is replaced **from the same day**; the first salary also from an earlier day, not before joining. Always with a second person. The wrong one stays in the history, marked as replaced. Months already paid give a difference in the next run, by themselves. | A raise is still a new salary from a later day. A salary that has an earlier one before it keeps its first day. |
| Reminder (R-3769) | The people who run payroll are reminded when a pay group's months end within a number of days (setting, 30 to begin with) and no later month exists, and once more when the last one has ended. When the months are made, the attendance days since then are worked out by themselves. | Reminders of the closing day. |

## Rulings
- **R-3760, which months.** Lateness is counted per calendar month (S1.29b). With weekly pay one calendar month touches several pay periods: every final one is looked at again, the open ones are worked out by the engine as usual.
- **R-3760, never more.** As with absent days (S1.54b G1): a correction must not take money or leave for something nobody decided at the time. The minutes of a deduction that stays due may go down, not up. A deduction that one correction took back becomes due again when a later one says that the day was late after all (R-3823): leave and money alike, by a later entry, never more than at first.
- **R-3761, one way.** The waiver after closing uses the adjustment (`hrm.attendance_adjustments`), not a table of its own: list, second person, target month, history and difference exist there.
- **R-3764, no backdating over a final run.** Payslips and certificates of final months rest on the frozen table. The tax of the year still comes right by itself in the months left, because it is worked out for the whole year.
- **R-3768, why the old row is kept.** What was once agreed or typed stays readable (FR-XM-05). The replaced row ends on the day it began, so it is in force on no day; every reader that asks for overlapping rows leaves such rows out.

## Data
- `hrm.attendance_adjustments.kind` gets the value `penalty_waiver`. `hrm.compensation_assignments`: the check of the end allows an end on the first day. `hrm.tg_statutory_table_rows_lock` lets a correction through that names the version in the transaction, while no calculated run reaches it.
- New addresses: `POST /api/hrm/pay-groups/{id}/periods/remove`, `POST /api/hrm/pay/tax/tables/{id}/correct`, `GET /api/hrm/employments/{id}/attendance-penalties/left`, `GET /api/hrm/pay/exceptions`, `GET /api/aud/exceptions`.
- No new table, no new permission. One setting: `hrm.pay.periods_missing_days`.

## Acceptance
Every line has a test that fails without the repair and names its requirement, also for each "stays as it is" that could go wrong. The year simulation gets a story for the lines that change what somebody is paid (B25, B88, B90) and passes with its other figures unchanged. English and Urdu. Pages tested with real answers of the server. No page size allowance is raised.

## Not in this slice
Reliefs for donations and pension savings (professional). Backdating a table over final months. Checks of the bands and rates of a table and of a table that starts inside a calculated month (G24, B96 and B97). Paying a month that was locked before a hire (S1.88). An approved adjustment that changes no money keeps the state "approved" (R-443).

## Fresh review (`docs/reviews/G7-review.md`, R-3817 to R-3826)
| No | What was done |
| --- | --- |
| R-3817 (high) | The lock asks for everybody it pays with a decided correction in the calendar months, whenever it was decided. Eight orders tested with the review's example (before, between and after calculation and lock; a run cancelled and made again), and a month closed by hand in the year simulation. |
| R-3818 (medium) | Leave goes on to the company the leave moved to (`LeaveTransfers.MoveLatenessAsync`); where nothing moves HR and the person are told so. Two more texts for the person, one for HR. |
| R-3819 | Repaired. |
| R-3820 (medium) | A reason that is not on the customer's list is refused, when the rule is saved and when it takes effect. |
| R-3821 (low) | The table correction locks runs without their key; the missing pay period is answered in words. |
| R-3822 (low) | A test for each of the eight breakages. The weekly one found one more gap: a deduction given back in another pay period of the month was not taken again; repaired with R-3823. |
| R-3823 (low) | Leave is taken again as it was given back, once; the page says so first. |
| R-3824 (low) | The reminder cannot be switched off; register and contract corrected, and the name of the parameter in R-3765. |
| R-3825 (low) | An approved or locked company fund year holds its tables (migration `V202612240614__hrm__functions_s1_107_r1.sql`). |
| R-3826 (low) | Loan changes are on the list; anything else is "something else". |
