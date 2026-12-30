# X3 Rules around personal details and one's own records (CR-263, Release 1)
Status: **APPROVED** (standing ruling CR-083; assignment of the coordinator of 2026-12-30). Register numbers R-3346 to R-3355.
Release: 1.        Class: **B** (personal data, pay, approvals). A fresh review before the merge.        Model: **Opus, high effort**. Key of the generated files: `S1.141`.
Requirements: GHR-05, GHR-06, GHR-09, FR-XM-32, FR-KRN-IAM-13, FR-KRN-DOC-01, FR-KRN-TEN-05, FR-KRN-AUD-02, FR-ADM-DAT-04, FR-HRM-PRV-04, BR-12, FR-HRM-EMP-03, FR-HRM-ATT-01, FR-HRM-ATT-02, FR-HRM-ATT-03, FR-HRM-ATT-19,
FR-HRM-ATT-39, FR-HRM-ATT-57, FR-HRM-LVE-10, FR-HRM-LVE-16, FR-HRM-EXP-02, FR-HRM-EXP-03, FR-HRM-EXP-04, FR-HRM-EXP-05, FR-HRM-CMP-05, FR-HRM-PRF-04, FR-HRM-ONB-03, FR-HRM-ONB-13, FR-HRM-ERL-06, FR-HRM-DOC-05, FR-HRM-DOC-08.
Builds on: S1.53a and S1.66c (erasure), S1.63b (test copies), S1.84 (field rules and files), S1.93 (amounts), CR-230 (`OwnEmployment`), G9 (letters), G30 (`OwnRows.OfPerson`), G33 (reviews).

## Goal (plain language)
Personal details are shown, kept and removed by one rule wherever they stand, and nobody decides alone about a fact, a payment or a day of their own.

## Build
1. **Erasure takes the copies along** (R-3346). A kernel contract (`IRequestErasure`, additive) removes from approval requests the values their type classes as personal, in the request and in its history, and empties the content of held changes about the person's
   records; a held change that still waits ends. Who asked, who decided, when and with what result stays. HR calls it when the requests of a person are erased (their changes and service requests) and when the identity is (every record of the person); recruitment when a
   candidate is erased, together with the free text of the stage history. The database allows exactly this, inside an erasure, and nothing else.
2. **Masking** (R-3347). A masked value shows its last four characters only when it is a long number or code that finds an account, an identifier or a telephone again: at least eight characters with five digits, no words, no date. Dates, choices, names, sentences, short
   values and codes of the product read `****`. It holds for every role, the customer's own included, in lists, records, exports, history and the phone.
3. **Never one's own** (R-3348), judged by the person, so every employment counts:
   a change of one's own employment (kind of employee, first day of service, acting charge, grade, unit, manager and every other fact) and a transfer of oneself wait for a second person whatever the company's list of kinds says, as does the choice of one's main employment; a hire or rehire of oneself, one's own exit other than a resignation, one's own contracts, probation and
   statutory registrations are entered by somebody else; nobody gives themselves a badge or device number, ends or confirms one, or throws away an unmatched punch of a number that was theirs; who fetched the code of a gate does not check in with that code;
   nobody enters or ends field duty for any employment of their own, nor decides a location exception of one.
4. **Money** (R-3349). The approved amounts of a claim are set by whoever the running step asks, and by nobody else. Somebody else enters, changes and ends the enrolment of a person in a benefit plan. Who approved a trip, or set its advance, does not record its payout.
5. **Names in the attendance and leave reports** (R-3350) follow the field rules of the person's record row by row, on the page, in the search and in the file; the columns are personal, so a file asks for the reason and the approval a company switched on; page and file stand in the access
   log by the rule for lists of names. The helper is the one of the HR reports (`Reports/NamedRows.cs`).
6. **Peer and 360 comments** (R-3351): the combined result is the same whatever order the answers came in; comments carry no number and no position of an answer.
7. **A resignation** (R-3352): the note and the reason are read by HR (`hrm.separations.exit_data`) and by the person; the form says so. The line manager reads the dates and decides on them.
8. **Surveys and polls** (R-3351): the smallest group in force at the close is kept with the survey or poll; the results use it or today's, whichever is larger.
9. **Letters** (R-3353): a kind of letter says who handles it (`handledBy`: `hr` or `hr_and_payroll`). `LetterAccess` stays the one answer. Warning and show-cause letters ship as HR's; a kind of HR's own states no salary. A kind that says nothing keeps the rule of R-3526.
10. **Exit facts** (R-3352): list, page, history, exit data, letters, clearance and withdrawal judge "one's own" by the person (`OwnRows.OfPerson`).
11. **Files of a request** (R-3354): one helper (`Documents/RequestFiles.cs`) for duty requests, attendance corrections, leave, expense claims and benefit claims: the person it is for reads their files; whoever made it for somebody else has them while the request waits and while they could still make it;
    a file is removed, replaced or restored only by the person who added it (`IOwnFileChangesOwner`, the kernel contract of G14).
12. **Test copies** (R-3354): documents and messages of the customer's own wording go back to the shipped text; a template of the customer's own, which has no shipped text, keeps its place with a neutral text.
13. **Claims a pay run leaves out** (R-3349): a benefit claim is named to whoever may read the claims of that person; the others are counted.
14. **An expense claim whose salary does not come** (R-3355) is moved to the next open month or to a payment run, with a reason, while no run has it: `POST /api/hrm/expense-claims/{id}/payment`, the rule of R-3539.
15. **Shared check-in screens** (R-3348, R-3269): the kiosk and the gate code are the work of the role `attendance_screen`; HR Admin does not hold them. `migrate` takes them from an untouched role and names an edited or copied one.
16. **One's own pay** (point 3): holding, releasing, reversing or deferring a salary, a payment run and the waiver of a deduction judge "one's own" by every sign-in of the person.
17. **Files at an erasure** (point 1): every photo the person added and the papers of requests about attendance, duty and leave go with the identity, unless a file is on hold; receipts of expense claims stay with the claim, and the plan says so.
18. **What a person is not told of yet** (R-3352, with R-1748, R-1751, R-1754): the plain lists, records, histories and exports of the approval engine and the change log follow the rule of the request's page (`ConfidentialRequests.UntoldTypes`, `IRecordValueGate.UntoldAsync`); the log of sent
    messages shows that such a notice went out, never its subject or text (`NotificationCatalog.WithheldFrom`).

## Data design (D-35, expand only, key S1.141)
`hrm.surveys.min_group`, `hrm.polls.min_group` (int, empty until closed); `hrm.application_stage_history.reason`, `wf.workflow_history.details` may be cleared inside an erasure only (rules `hrm.tg_application_stage_history_erasure`, `wf.tg_workflow_history_erasure`);
`hrm.expense_claims.payment_moved_at|payment_moved_by|payment_move_reason`; `hrm.travel_requests.advance_decided_by` (who set the advance, key S1.75d-r1 because that table is a file of S1.75d);
`hrm.separations.reason_note` and `exit_reason_code` are restricted and never answered by the pages of the change log; `hrm.employment_events.notes` is of the class restricted (class only, no migration).

## Rulings (recommendations, CR-083)
- **R-3346** What approvers wrote (comments, reasons of a decision) is the record of the decision and stays, as do payments that were made (`hrm.payment_lines`) and what an approved bank file held: the lawyer's answer decides (go-live checklist D2).
- **R-3347** Eight characters is the shortest a masked value keeps its end for: a Pakistani mobile number has eleven, a CNIC thirteen, an IBAN twenty-four; dates, choices and names are never recognised by their end.
- **R-3348** "Alone" means with a second person: HR may still ask for a change of their own record; somebody else approves it. Where no approval route exists (a hire, a contract, a registration), somebody else enters it. The gate's code is bound to whoever fetched it by a keyed mark inside the code; nothing is stored.
- **R-3349** A person with the right to decide claims reads a claim in their reach as before; setting the amounts needs the open task. The line manager who approved a trip may not pay its advance either.
- **R-3350** Counts and sums of a report never change with the names; a search by name finds a row only where its name may be read.
- **R-3351** A survey closed before this release keeps today's number as its floor from its first reading on (nothing older is known).
- **R-3352** A payroll or audit role that reads separations reads kind, dates and state, not the words.
- **R-3353** `handledBy` is the customer's to set for their own kinds; the page of letter types shows it.
- **R-3354** Whoever may enter requests for others within their reach adds files as before.
- **R-3355** as the brief; the claim keeps its amount, the waiting payroll input is cancelled and written anew, never edited.

## Acceptance
Each point has a test that names its requirement, with the shipped roles, a second employment and a second company where it matters; English and Urdu; pages with answers of the server (R-3441); isolation cases of the addresses touched; the year simulation (money is touched).

## Not in this part
Paid payment records, receipts of expense claims and the change log: go-live checklist D2.

## After the fresh review (`docs/reviews/X3-review.md`)
R-3900: the test of the words of a resignation reads the changes with a role that may. R-3902: the files of schedules and file exchanges leave the names out by themselves, and `migrate` names those that were set up with them. R-3906: a trip made for somebody else. R-3907: dates however they are written. R-3908: the reason of a held change. The people lists of the attendance dashboard follow R-3350. One's own employment in the other flows is part X4 (CR-264). R-3903: a change or transfer of one's own that nobody else may decide is refused and says so. R-3904: a claim only
moves on to a later month. R-3905: one case more for the transfer of oneself, the approver of a main employment, a location exception decided through its task, the confirmed removal of a device number, the muster roll as a file and the access log of two pages. R-3909: the release notes.
