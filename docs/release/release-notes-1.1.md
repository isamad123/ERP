# Release notes 1.1 (in preparation)

## Upgrade notes
- Not applicable to customers: a development or test database migrated from `main` between #316 and the restore of `V202612121411__kernel__design_s1_74b.sql`
  refuses to migrate (`checksum_changed`). Recreate it, or have the operator correct its `meta.schema_history` row (R-1607).
- Early salary release (S1.82a, CR-201): the shipped month-end payslip now shows what was already paid early and what is carried to later months. The upgrade does not change a template that already exists, so for a customer made
  before this version an administrator adds the new shipped text as a new version of the template `payslip` (English and Urdu) before the first early salary run (R-2178; `docs/runbooks/payslips.md`).

## Changes to what the shipped roles see (S1.84a)
Files attached to a record now follow the same field rules as the record. Four roles that hide or mask personal details no longer open such files, and a few copies of the same details are closed too.
HR Admin, Payroll Officer, Payroll Manager, Recruiter and Employee see what they saw. Everybody still opens their own files, and an approver opens the files of what they decide.

| Role | No longer sees | Still sees |
| --- | --- | --- |
| Auditor | attached files about a person: benefit claims, leave, location exceptions, attendance and duty requests, tax declarations and elections, previous-employer certificates, statutory returns, handover evidence, goal evidence, learning certificates, ID cards, photos, a parallel run's payroll file, receipts of expense claims, compliance filings marked sensitive, and on a benefit claim also that a paper is attached; the account title on payment lines and the bank advice; ratings on increment proposals; the metres of a flagged punch (small, medium or large instead); the wording of change requests and location exceptions in the approval monitor; the content of a change held for a second person | the records themselves, amounts, salaries, the pay trace and tax explanation, account numbers by their last four digits, ordinary compliance filings, company fund proofs, policies |
| Line Manager | proof files of a location exception that is not theirs to decide; photo files; the metres of a flagged punch in the queue (size instead) and in the history of a team member's task; the wording of change requests they are no part of | leave files while deciding the request, handover evidence, ratings on increment proposals, proofs of attendance requests, goals, learning, receipts, tasks |
| Payroll Approver, Finance Approver | photo files; the wording of change requests they are no part of | everything else, the pay trace included for the payroll approver |

**Before the upgrade, look at the roles you changed or copied.** `migrate` updates untouched shipped roles only. A changed role that masks or hides personal fields closes these files and copies as well. To give them back, add a field rule to the role:
`hrm.checklists` `class:personal`, `hrm.increment_proposals` `rating` (line manager) and `hrm.pay.trace` `trace` (payroll approver, auditor), each "read only". Leave papers have no such rule: they are for the employee, whoever decides the request and HR.
A person who holds one role for all companies and another for one company no longer uses the second outside its company: no files, no decision or payment mark on benefit claims there.
A role of your own without field rules loses two things: the metres of a flagged punch need the right to read location evidence, and the bank advice shows account titles only with the right to read payment lines.

## Giving and changing roles (S1.84b)
An administrator gives, copies or changes a role only as far as their own roles show the same fields, for the same company and people. What they see of their own record no longer counts for other people's.
No shipped role changes. A tenant administrator still gives the standard roles to other people, a sensitive one with a second person. A change of a role that waits for approval is refused if the person who asked has lost the access meanwhile.
If "You cannot give access that you do not have yourself" appears where it did not before, one of your own roles hides or masks something the role shows: let an administrator who sees it make the change, or set the role's field rules before its permissions.
A role given for one company reads only that company's versions, lines, approval history, import rows, report schedules and fiscal periods, no longer those of other companies, and changes only that company's hierarchy places.
**Approvals:** a right to approve held for one company approves nothing in another. Give approvers their role for every company they decide for.
**Papers:** receipts, medical and leave papers and proofs of corrections always count as sensitive, also those uploaded before; each opening is in the access log. To let auditors see receipts, add to their role the field rule `hrm.expense_claims` `class:personal` "read only".
**Pay:** a line manager no longer opens the total rewards statement of a team member, and a payroll right for one company shows no pay of another.
