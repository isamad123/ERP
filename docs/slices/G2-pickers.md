# G2. Choosing people and records on the forms

Gap part G2 of Release 1 (R-3260); CR-232, R-3270 to R-3279. Model: Sonnet, class C. Lines A3, A5, B12, A10, A11, A4, A6, B32, B10, B55 of `docs/release/release-1-gaps.md`.

## Checked in the code before building
All ten lines are real on this base. `claude/leave-repairs` does not exist on the server, so A5 is built here. `claude/g1-role-rights` does not exist yet either: no role is changed here.

## Build
1. **One employee picker** (`EmployeePicker`): searches `GET /api/hrm/employee-list` (the caller's data scope), with the company of the form; shows name and number only. Every place that read the first 200
   employments takes it over. Fields where many numbers are typed at once (documents, field journeys) keep typing and look each number up exactly on the server.
2. **One picker for a linked record** (`RecordPicker`): a normal list while short, a searching list when long; used by the shared form (`FormPage` editors) and by the pages that choose departments, branches, locations and other records.
3. **Every page of a list:** `everyPage` follows the server's cursor; choosing lists use it. A test fails on a new fixed first page or a new form field nobody can fill.
4. **Names without new rights (R-2944):** small read addresses that give only names, each asking the right that the form itself needs:
   loan types (deduction pay parts, loan policies); expense categories (pay parts); company bank accounts and bank file layouts (bank, title, currency; no account number); tax rule versions for the tax preview.
5. **Colleague for feedback (B55):** `GET /api/hrm/feedback/colleagues` under `hrm.performance`: name and number only, from the staff directory's own rule (own company, the company's directory switch, two characters at least).

## Recommendations (pre-approved, CR-083)
- R-3270: the colleague lookup follows the staff directory's rule and its on/off switch, so a company that switched the directory off shows no names here either.
- R-3271: company bank accounts are shown by bank, account title and currency, never by account number.
- R-3272: an employee choice shows name and number only; the job title that the older picker showed is left out.

## Not in scope
Role rights (G1). Names of linked records in list columns. Any new table or setting.
