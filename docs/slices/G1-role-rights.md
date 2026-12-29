# G1 Rights of the ready-made roles (CR-231; rulings R-3261 to R-3269)
Class: B. Model: Opus 5.5 or newer, high effort. A fresh Opus review before the merge. Release 1.
Status: APPROVED by the standing ruling (CR-083); line A14 ruled by the product owner (R-3258).
Lines of the gap list: A1, A14, B4, B35, B54, B33, B65, B8 (`docs/slices/release-1-gaps-parts.md`, part G1), and a ready-made role for shared check-in screens (coordinator, 2026-12-28).
Second instalment (coordinator, the same day): A17, A24, A25, A29, A30, B89 (decided by the product owner, R-3415), B98, B119 and the test R-3463 recommends.
Requirements: FR-HRM-ROL-01, FR-KRN-NTF-01, FR-HRM-ONB-01, FR-HRM-CPL-01, FR-HRM-PAY-04, FR-HRM-PAY-08, FR-HRM-WFP-02, FR-HRM-MOB-80, FR-HRM-RPT-02, FR-HRM-EMP-11, FR-HRM-ERL-01 to -03, FR-HRM-ATT-01, FR-HRM-REC-06, FR-ADM-ROL-03, FR-KRN-IAM-15; second instalment: FR-HRM-PAY-06, -07, FR-XM-32, FR-HRM-LON-02, FR-HRM-EXP-02, FR-HRM-CMP-02, -06, FR-HRM-REC-01, -02, -04, -06, FR-HRM-WSP-22.
Not here: the right HR needs for the year-end preview of leave (session of the leave repairs); who sees the maps of the whole company (`hrm.location_map.executive`, `hrm.tasks.map_executive`: ruled in R-3476, a role of its own, part G35).

## Build
1. **Every ready-made role works alone (A1, B35).** Notices and their settings, saving lists as files, the names of the organisation, grades, policies, substitutes and one's own requests, for the roles whose pages use them. No role gets a wider right than its page needs.
2. **Answers that carry the names (B4, B54, A14).** The list of checklist templates and of compliance obligations brings the names of the roles that can be chosen; the succession answer brings the readiness ratings; whoever runs cases finds people by name through an answer of its own.
3. **Reports of a manager (B65)**, **own salary history (B33)**, **the History tab for HR (B8)**: the page and the server ask for the same right.
4. **Three roles for named people (A14 and the check-in screen):** `case_officer`, `case_auditor`, `attendance_screen`.
5. **The page check for roles:** for every page, what it asks of the server against what each ready-made role that opens it holds; it fails in CI with the page, the role and the right; reviewed exceptions in `build/role-pages-reviewed.txt`.
6. **Existing customers:** `migrate` gives the missing rights to roles nobody changed and names every edited or copied one that lacks them.

7. **The payroll officer enters, a payroll manager approves (B89, R-3415).** Salaries: the officer may write the amounts; the change waits as every change of pay does. One-time inputs wait in the same way, as sealed requests; how is described in `docs/runbooks/salary-setup.md`.
8. **Whoever is asked closes a compliance task (B98):** the person it was given to, or a holder of the owner role; the proof file with it. The answer says `mayAct` and the page follows it.
9. **Recruiter (A24, A25):** colleagues for a panel or a hiring manager by an answer of recruitment itself; the candidates' answers through a right that now exists (`hrm.application_answers.read`).
10. **Reach (A29, A30):** loan types, expense categories and raise rounds are read by everybody who holds the right; a manager sees of a round neither the budget nor why more was allowed, and counts only the own team.
11. **HR Admin reads phones (B119)** for the support page and changes none.
12. **The test R-3463 recommends** (`BaselineReachTests`): every reading right of every ready-made role reaches some row, and no value is judged by a right nobody holds; each with a reviewed list.

13. **Review round (2026-12-29, `docs/reviews/G1-review.md`):** R-3608 to R-3612 and R-3614 to R-3616 repaired as the review recommends, each with a test; R-3613 done; details with the coordinator. **Re-check:** what was left of R-3612 is repaired: a one-time input waits as long as its pay period is open, its maker is told when it ends, one that ended undecided still keeps the run from the lock, and people on hold are asked about too.

## Rulings (recommendations, CR-083)
- **R-3261 What the roles get.** Notices and their e-mail choices: every ready-made role, own rows only (not the account of a check-in screen). Files of lists: HR Admin and the two payroll roles, as the matrix of spec 06a section 28.1 says; not employees, managers, the recruiter or the approvers.
  Companies, branches, locations and departments: the roles whose pages name them. Grades and policies: the payroll roles, read only. Leave types and review cycles: managers, read only. Naming a substitute: whoever approves. One's own requests: the roles that send some, own rows only.
- **R-3262 Names instead of the right to read roles.** `GET /api/hrm/checklist-setup/templates` and `GET /api/hrm/compliance/obligations` answer `roles` (id, code, name) to whoever may create or change them there. HR still cannot read what a role may do. A template can also be limited by unit, location, branch and grade, as the server's rule already could; not by job, which the rule does not know. A task of the compliance calendar is closed by whoever it asks, with the right to read tasks alone; an auditor who reads the same tasks closes none.
- **R-3263 Readiness ratings come with the succession plan.** While the customer has none, the page says who makes them and offers no form that cannot be sent. The product ships no ratings: they are the customer's words.
- **R-3264 A manager's reports.** "Joiners and leavers" follows the right to read the employments of the team and includes who reported to the manager on their last day; the reason of a leaving stays hidden without the right to read employment events. "Document expiry" is not offered to somebody who may read only their own papers.
- **R-3265 One's own salary history** has a right of its own (`hrm.pay.salary_history.read_own`, role Employee). It shows amounts and dates that have begun; not the arrangement behind them and not a raise that is still to come.
- **R-3266 A colleague is found in the staff directory** by whoever may not read employee records (recruiter's panel, whoever raises a matter). A person's record is never picked from it.
  Amended in the second instalment: the recruiter's two pages ask recruitment itself (`GET /api/hrm/recruitment/people`: name and number of current employees of a company whose requisitions or interviews the person manages; two characters, fifteen people, logged), because the directory needs another licence and an own employment. A candidate's answers are personal data: the new right is sensitive, held by HR Admin and the recruiter, never by the auditor's pattern.
- **R-3267 The check of pages and roles** (`docs/runbooks/endpoint-pages.md`). A line on the reviewed list names a page, a right and the roles, under the reason. A role that gets the right must leave the line, so the list cannot rot.
- **R-3268 The two roles for cases.** *Employee-relations Officer*: kinds of case and opening cases. *Employee-relations Auditor*: reads cases with a purpose. Both are sensitive, so a second administrator approves each (CR-210); neither is part of another role; the team of a case stays the only way into it.
  Both in one person is offered as a separation-of-duties rule that refuses (`hrm.case_open_audit`). The officer finds people for a case through `GET /api/hrm/case-people`: name and employee number only, from two characters, at most fifteen, in the companies of the right, logged where only the cases' auditor sees it; the owner of a running case finds its team the same way.
  In place of the last part of R-1683, the editor of a kind of case shows the names of the people who take cases in to whoever sets it up: that person chose them by name.
- **R-3269 The account of a check-in screen.** The role *Check-in screen* holds the kiosk and the gate code, and one new right, `iam.self.shared_screen`, which only starts the program: without it no account gets past the first page, and the right all others use for this also opens the pages of the account itself. The gate screen reads the names of its places from an answer of its own.
  The two pages say which account a tablet is signed in with; HR Admin keeps its rights.

## Acceptance
Each repair has a test that fails without it and names its requirement; each role is tried alone through the real server, and in the browser without Business User beside it (`shipped-roles.spec.ts`); the tenant isolation suite covers the new addresses; an upgrade gives the rights to untouched roles and names the others.
