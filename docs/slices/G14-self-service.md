# G14 Self-service and engagement (CR-255, Release 1)

Status: **APPROVED** (standing ruling CR-083; part G14 of `docs/slices/release-1-gaps-parts.md`, lines B47, B56, B58, B60, B118, C83). Register numbers R-3690 to R-3699.
Release: 1.        Class: **C**. Files on requests and colleagues' birthdays touch personal data: the pull request says so, for a review.        Model: **Sonnet 5.5**.
Requirements: FR-HRM-WSP-20, FR-HRM-MOB-101, FR-HRM-SSP-02, FR-HRM-ERL-06, FR-HRM-SSP-12, FR-HRM-MOB-62, FR-HRM-SSP-08.

## Goal (plain language)
A person can add a proof to a change of address, family or marital status, and files to an HR request or a helpdesk ticket. A change that was sent back can be corrected
and sent again. HR can correct or delete a draft poll or survey. The team sees birthdays (day and month). A person can switch on Hijri dates on their own pages.

## Build
1. **B58 proof on a change (server, web, phone).** File owner `hrm.change_requests`: the employee and whoever asked add and remove while it waits (a returned one waits);
   read: them, the approver with an open task, and readers of change requests in scope whose role shows the files (class personal, `RecordFileRules`). Always sensitive;
   picture metadata removed. The files are written to `file_ids` at the decision; the HR queue reads the current files while it waits. An approval card lists them.
2. **B60 files on requests and tickets (server, web, phone).** Owner `hrm.service_requests`: the person and HR handling it (action right for that record, never their own as
   handler), while open. Owner `hrm.helpdesk_tickets`: the requester and the agents of its queue, while not closed or merged; a file is seen by both. Always sensitive.
3. **B47 drafts (server, web).** `PUT` and `DELETE /api/hrm/engagement/{polls|surveys}/{id}`, draft only, with `rowVersion`; the same rules and rights as creating.
4. **B118 correct and send again (server, web, phone).** `PUT /api/hrm/me/change-requests/{id}` for the person who asked, only while returned; the same checks as a new
   request; the approval starts again. The kernel's "sent back" notice of this kind leads to My requests (optional `requester_link` of a document type).
5. **B56 birthdays (server, web).** `GET /api/hrm/me/birthdays`: the next 30 days, name, day and month only; own team (same line manager, direct reports) and own unit.
   Company setting `hrm.ssp.birthdays_enabled` (on). A home tile and a section of My team.
6. **C83 Hijri dates (server, web).** Personal setting `hrm.ssp.hijri_dates` (off), switched on My profile; dates of the person's own HR pages show the Hijri date in
   brackets after the ordinary date, with the company's correction and calendar. The phone follows later (R-379).

## Acceptance
- A change of address with a marriage certificate shows "proof attached" in the HR queue, and HR can open the file while deciding.
- A colleague who is not a party cannot open the files of another person's request or ticket.
- A returned change is corrected and sent again, and goes to HR again.
- A draft poll can be corrected and deleted; an open one cannot.
- Birthdays show day and month only; switching the setting off removes them.
- With the Hijri switch off nothing changes.

## Review
`docs/reviews/G14-review.md` (branch `claude/g14-review`): repairs R-3750 to R-3759 are recorded in the risk register; tests in `SelfService/SelfServiceGapTests.Review.cs`.
