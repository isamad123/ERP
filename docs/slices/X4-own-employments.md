# X4 One's own employment is asked of the person (CR-264, Release 1)
Status: **APPROVED** (standing ruling CR-083; assignment of the coordinator of 2026-12-30). Register numbers R-3890 to R-3899.
Release: 1.        Class: **B** (approvals, pay). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: FR-XM-32, FR-XM-28, FR-HRM-EMP-13, FR-KRN-WFL-03, FR-KRN-IAM-14, FR-HRM-ROL-04.
Builds on: S1.10 (approval engine), S1.20a (held changes), CR-230 (`OwnEmployment`), G7 (R-3819), G30 (`OwnRows`); beside X3 (CR-263, R-3348).

## Goal (plain language)
Nobody approves, decides or enters something about themselves. A person may have several employments, and only one of them carries the sign-in. The rule asks the person: every employment and every account of theirs counts as their own.

## Build
1. **The approval engine asks who is one person** (R-3890). Additive kernel contract `IPersonAccounts` (Kernel.Contracts/Access): the accounts of the people behind some users, and those of the people a document is about. HR answers it (`Employments/HrmPersonAccounts.cs`). The engine asks at the
   start of a request, at every decision, claim, reassignment, escalation and cancellation, and for the inbox and its counts. A step left with the person alone goes on as before: a level up, the fallback, else an administrator. It never approves itself.
2. **Held changes** (R-3890): whoever asked does not decide by another account of theirs, neither way.
3. **Whose document it is** (R-3891): one line for each approval type of HR in `HrmPersonAccounts.Documents`, or a reason in `AboutNobody`. A new type without either fails a test.
4. **What HR refuses itself** (R-3892) asks `OwnEmployment`: papers, checklists, overtime minutes, attendance requests, loans, salary holds and reversals, deferred differences, bonuses, payment runs, flags of a run, settlements, increments, provident fund, tax declarations, elections and earlier
   employers, card statements, bonds, training items, reviews and calibration, improvement plans, offers, tasks and their reviewer, HR requests, the manager's team, field journeys and work-time trails (whoever made or approved an assignment is not covered by it by any employment).
5. **A check for new code** (R-3893): the architecture test `OwnEmploymentTests` finds a comparison of one employment's sign-in with a user; every place that stays stands on its list with a reason. A second one refuses a request that names only the sign-in of one employment (R-3895).

## Rulings (recommendations, CR-083)
- **R-3890** The answer only ever keeps somebody from deciding. It gives no right and is shown to nobody. At the start the accounts of the people a request is about are kept with it, so notices about it reach the person at each of them.
- **R-3892** What a person opens for themselves (their pages, requests, files) still follows their sign-in. One exception: a person reads and acknowledges the settlement of any employment of theirs on their own page, because HR's pages never show it to them.
- **R-3894** An earlier employer's income of one's own: with approval on, the person may ask and somebody else decides; with approval off, somebody else enters it.

- **R-3953, R-3954, R-3959** (after the review `docs/reviews/X4-review.md`): the people of a request keep the module's order; two accounts of one person are one approver where each approval counts; who applied for a posting does nothing as staff on its applications. All routes under recruitment were gone through one by one.

## Data, permissions, addresses
None new. `subjectUserIds` of a request names each person once (R-3957).

## Acceptance
Each kind has a case for a person with two employments, the second without a sign-in or with another one; every approval type is asked with a row of its table; an ordinary person with one employment sees no difference (the existing tests pass unchanged in what they expect).
