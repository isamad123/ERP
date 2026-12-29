# G9 Letters and papers (CR-235, Release 1)

Ruling numbers R-3300 to R-3309. Class B (letters show a salary): fresh Opus review before the merge. Model: Opus 5.6 or newer, high effort.
Mandate: product owner 2026-12-28 (R-3260). Status: APPROVED (decision of the product owner; recommendations by the standing ruling CR-083).
Lines of `docs/release/release-1-gaps.md`: A13, B44, B45, B82. Generator slice code `S1.109` (one new column).

## What was found in the code

- **A13 is right.** No module offers a salary to letters except the final settlement. Two more things stand behind it: the only ready-made role that writes offers, appointments and increments, the HR administrator, may not see salaries,
  so making these letters "salary letters" would take them away from HR; and an employee's request for a salary certificate goes to HR, who could then not see it.
- **B44 is right.** Neither the page nor the server takes a sentence, and a draft cannot be changed.
- **B45 is partly right.** The period of the privacy tools (`hrm.privacy.retention.documents`) does remove papers after somebody has left. The rules on the page "Keeping of files" do not reach them: the files carry no type.
- **B82 is right**, in both languages; the help of the setting that switches location on says the same, and section 4 names the wrong readers for work-time trails.

## Build

1. **Salary fields for letters (A13, FR-HRM-DOC-04, -08; R-3300).** One source `salary.*` for the template designer and the letters: the salary in force on the day of the letter (or the first one to come, for somebody who has not joined),
   its currency, how often it is paid, its parts, and for a raise the new and the old salary. Fixed amounts and percentages of them are added up; a part worked out each month (by hours, days or a formula) is named, never estimated.
   Pay is shown in the currency it is agreed in and never converted; a raise between two currencies states both and no difference.
2. **Three ways a letter type can state the salary (R-3301).** `none`, `optional`, `required`, a choice on the page of letter types. Salary certificate: `required`. Offer, appointment, increment: `optional`: whoever may see the person's salary
   makes it with the salary; whoever may not makes it without, as today, and the page says so.
3. **Who may see it (R-3302).** The right to see salaries, for this very person, **and** the field rules of the salary (`FieldAccessLevels.Shows`) for the maker, the reader, the printer and the approver. The export of all data asks the same. The change log's pages
   never show the values of a letter. The person sees the salary in their own issued letter; on a phone behind the check of pay. Every read that shows it is logged, also one's own.
4. **Approval (R-3303).** A letter that states the salary is an approval type of its own (`hrm.salary_letter`), decided by payroll; its name says that it states the salary, never how much. Every customer gets this route with the release;
   the route of all other letters, also a changed one, stays as it is. Nobody can approve a salary letter they may not read; sending back and rejecting stay possible.
5. **Requests of employees (R-3304).** A salary certificate asked for by the employee is drafted with the salary and told to payroll, not to HR. If a company marks the type as self-service, it is made at once: it is the person's own salary.
6. **The salary may not be stale (R-3305).** A letter is not sent or issued when a salary it prints is no longer what it says: make it again.
7. **Own words (B44; R-3306).** One text of up to 4,000 characters, printed by every shipped letter except the two of the settlement, given with the draft or changed while it is a draft. Warning and show-cause letters are not sent or issued without it.
   When the company's own template has no place for it, the text is refused instead of dropped.
8. **Issued letters stay as they are (R-3307).** The preview of an issued letter is its stored file; it was made again from the template of today.
9. **Shipped texts reach existing customers (R-3308).** `migrate` gives a shipped template nobody changed the new text as its next version, and a shipped choice-list entry nobody changed the attributes it lacks. A changed one is left alone and named for review.
10. **Keeping rules for employees' papers (B45, FR-HRM-DOC-01; R-3309).** A paper's file carries the type of its entry, whatever the uploader sends. Earlier files get it by the daily job. **A rule that was saved before a file got its type never archives or destroys it by itself:**
    the file is listed for review until somebody saves the rule again.
11. **The data protection document (B82, FR-HRM-PRV-09).** Sections 2 and 4 say when positions are taken and who sees them for punches, field tasks and work-time trails; the help of the setting is corrected too.

## After the review (R-3519 to R-3527, 2026-12-29)

Worked out as payroll does (R-3519); the old salary of the day before a raise (R-3520); who cancels (R-3521); the company's own text (R-3522); the page says from when the time counts (R-3527). R-3523 to R-3526: details with the coordinator until the merge (R-2640).

## Not in this part

- The grade as a letter field: a customer may class the grade as pay (R-3197), so it needs its own rules. Not asked for by the requirement's list.
- The list of employees of the draft dialog knows only 200 people: that is A3 (G2).

## Acceptance

Tests that fail without each repair and name the requirement; each letter that states a salary checked as PDF in English and Urdu; both hosts register the handlers; size allowances unchanged (R-1820).
