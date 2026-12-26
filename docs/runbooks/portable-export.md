# Portable tenant export (FR-ADM-DAT-09)

A copy of one customer's data and configuration, for leaving the product or moving it (slice S1.74b2, R-1518, R-1600 to R-1606 and R-1609).

## How to get one
Screen: **Administration, "Copy of all company data"** (`/admin/portable-export`, S1.74d3). When the licence is locked there is no menu: the locked page has a link to it. The steps are the same through the API:

1. An administrator with `itg.portable_exports.manage`: `POST /api/itg/portable-exports` `{"reason": "..."}`. Answer 202 with `requestId`.
2. A **second** person with the same permission **for all companies**: `POST /api/itg/portable-exports/approvals/{requestId}/approve` `{"reason": "..."}` (it works when the licence is read-only or locked). The waiting request is listed at `GET /api/itg/portable-exports/waiting`.
3. The requester starts it: `POST /api/itg/portable-exports/{id}/start`. The worker then writes the export with **the requester's own rights**. `GET /api/itg/portable-exports` shows `status` (`queued`, `running`, `done`, `failed`, `expired`) and the parts.
4. The requester downloads each part: `GET /api/itg/portable-exports/{id}/parts/{n}`. Nobody else can.

Parts are destroyed after `itg.export.keep_days` days (default 7). One export runs at a time. A failed export leaves no parts; the job centre shows why.

## Checking it
Compare each downloaded part's SHA-256 with `parts[].sha256`, the SHA-256 of `manifest.json` (last part) with `manifestSha256`,
and each file inside with `manifest.files[].sha256`. `files[].rows` is the row count.

## What is inside
`data/<schema>.<table>.NNNN.csv`: UTF-8, every value quoted, an empty unquoted cell is null. Money, dates and times are the database's text.
`configuration/<schema>.<table>.NNNN.json`: settings, option lists, roles, packs.
Encrypted values (bank accounts, identity numbers and the like) are **in clear text**: treat the files as you would the database.
**Do not open the CSV files in a spreadsheet**: a value starting with `=` would be read as a formula.

## What is not inside (also listed in the manifest, with the reason)
The export reads only what the requester may read. **A table they hold no read right for, for all companies, is left out whole** (`not_readable_by_requester`); a tenant administrator alone gets the set-up and access data only.
**For a full exit copy the requester needs the HR and payroll roles as well as tenant administration.** Identity numbers, bank accounts, registration numbers and asset serials also need the matching reveal permission.
**Read what the finished copy lacks before relying on it:** the page shows it by area above the files (API: `leftOut`), the manifest table by table. **Stays out for everybody:** form responses, check-ins, people's saved views and notification preferences, the list of stored files (`doc.files`), attendance site boundaries, referees' contact details, survey answers and poll votes, task history details, deleted custom records and the records of custom objects restricted to certain roles, who answered a survey, voted in a poll or rated an article, the content of webhook deliveries. Helpdesk tickets and messages leave with `hrm.helpdesk.manage`, shared resources and their bookings with `hrm.assets.manage` (R-2574). Some columns leave only if the requester also holds the further permission the screens ask for (rehire notes, offer terms, asset serial and value, application score summaries, headcount budgets).
**Rows left out:** feedback that is private or for the manager only, comments only reviewers may read, scorecards not yet submitted; salary letters without the salary permission; papers of a restricted type without the right to read them.
A reveal or trace permission counts only when held over every record. A table added by a later release stays out until somebody has decided about it (`not_reviewed`). A table no permission opens is in nobody's copy (`no_permission`): it says nothing about the requester's roles.
Also never inside: passwords, sessions, tokens, keys, hashes, registered phones and card references; employee-relations cases and their files; who rated a peer or 360 review; anonymous survey answers and poll votes;
location positions, distances and phone facts of a punch; workflow request values, decision details and comments (`copied_values`); queues, drafts and pending approvals; the audit chain; attached and generated files (documents, payslips, letters).
For a complete copy of everything, use the database backup and file store (`tenant-backup-restore.md`).
