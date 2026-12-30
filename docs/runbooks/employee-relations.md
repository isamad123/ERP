# Employee relations: running cases, discipline and anonymous reports

For customer administrators and operators. Slices S1.72a (case engine) and S1.72b (discipline, sensitive cases, anonymous reports, retention, exports). Licence key
`hrm.relations`. Rulings R-1190 to R-1209 and R-1290 to R-1309; threat model `docs/security/employee-relations-threat-model.md`. The screens (S1.72e, R-1680 to R-1690):

| Screen | Address | Who |
|---|---|---|
| Grievances and cases: raise a grievance, follow it, go on to the case work list | `/me/cases` (menu, People) | whoever holds `hrm.cases.raise`, `hrm.cases.create` or `hrm.cases.audit` |
| Cases I work on: invitations to declare, my cases, my direct reports' standard cases, audited companies, "Open a case" | `/cases` | everybody; the server lists only what the person may read |
| One case: notes, team and history, decision and actions, files, safekeeping and export | `/cases/<id>` | its members; anybody else, the parties included, sees "Page not found" |
| Kinds of case: the editor | `/people/case-types` (menu, People) | `hrm.case_types.manage` |
| The decision itself | `/approvals` | the named decider |
| Report a concern: the public anonymous page | `/report` on the customer's own address | anybody, without a sign-in |

The API calls named below do the same as the screens.

## Starting (G1, R-3258, R-3268)
Two ready-made roles, given to **named people** under Users and never part of HR Admin or another role:

| Role | What it does |
|---|---|
| Employee-relations Officer | sets up the kinds of case and opens cases; finds the people to name by name or number, without the employee records |
| Employee-relations Auditor | reads every case of its companies with a purpose, each look recorded; changes nothing |

1. An administrator gives the role; a second administrator approves it (both roles are sensitive). Neither administrator needs a right for cases. Whoever runs or audits cases is also an employee with a sign-in.
2. The officer makes a kind of case (section 2), with the people who take cases in, and opens the first case. For anonymous reports: section 5.
3. Give the two roles to different people. The suggestion "Run employee-relations cases and audit them" under Segregation of duties refuses both in one person once it is added.

Holding a role opens no case: only the team of the case does. The officer who opens a case for somebody else does not see it afterwards.

## 1. Who can see a case
Only the case's live members who declared no conflict, a designated auditor (`hrm.cases.audit`, read only, a purpose on every read) and, for a standard type with
`lineManagerSees`, the complainant's line manager. HR administrators, tenant administrators and support sessions see nothing (404). Every read is in the access log, whose
case entries (like the change log's) are listed only to `hrm.cases.audit` holders. A party to a case never sees it, whichever account they use.

## 2. Setting up a disciplinary type
A case type of kind `disciplinary` lists its stages in order. Typical: `allegation`, `show_cause` (with `deadlineDays` and `deadlineBasis` for the reply), `hearing`,
`decision` (`"decision": true`), `appeal` (`"appeal": true`, at most one, never first). **No deadline has a default and none is a legal timeline: the customer's own
procedure and lawyer decide the numbers.** The hourly job `hrm.case_deadlines` only warns when a stage's date passes.
- `templates`: for each stage, the template codes a document may be made from, e.g. `{"show_cause": ["case_show_cause", "case_hearing_notice"], "decision": ["case_outcome_letter"]}`.
  The three samples ship in English and Urdu; copy and edit them in the template editor (entity `hrm.case_notes`; fields under `matter.*`, `note.*`, `respondent.*`,
  `complainant.*`, `outcome.*`, `company.name`).
- `outcomes`: each may name the action it proposes: `warning`, `suspension`, `termination` or `other`. **Nothing is applied**: see section 4.
- `routing.intake`: the people who take new cases in (the first one free of conflict becomes the owner); `routing.committee`: people invited to every case of the type
  (they must declare no conflict before they see it).
- `confidentiality`: `standard`, `restricted` or `sensitive`. A `harassment` type must be `sensitive`.
- With `hrm.erl.case_types_need_approval` on, every new type, version or retirement waits for a second holder of `hrm.case_types.manage` (Approvals inbox).

## 3. Running a disciplinary case
1. The owner opens the case (or it arrives from an employee or an anonymous report) and adds the team (`POST /cases/{id}/members`); each member declares no conflict.
   On a sensitive case a party's line manager, and anyone who declared a conflict before, is refused.
2. Notices: `POST /cases/{id}/records` `{kind: "notice", to: "respondent", text, template: "case_show_cause", language: "en"|"ur"}` (owners only). The PDF is kept on
   the case under legal hold. If the PDF could not be made, the note stays and `POST /cases/{id}/notes/{noteId}/documents` makes it again.
3. Replies and hearings: `{kind: "reply", from: "respondent", text}` and `{kind: "hearing", text, heldAt, place}` (any writing member). The respondent does not use the
   system for this; the team records what it received.
4. Decision: `POST /cases/{id}/decision` to the named decider(s) (S1.72a). On approval the outcome's action is recorded as **proposed**.
5. Appeal (once): `POST /cases/{id}/appeal` `{text}` reopens a decided case in the appeal stage; its decider must be someone who did not decide before.

## 4. Proposed actions
`GET /cases/{id}/actions` lists them. HR starts the real step in its own screen (a letter, a separation, an employment event), then the owner records it:
`POST /cases/{id}/actions/{actionId}/resolve` `{status: "started", kind: "letter"|"separation"|"employment_event"|"other", ref: <that record's id>, note}`, or
`{status: "dismissed", note}`. The record named must exist. Each action is resolved once.

## 5. Anonymous reports
Off by default. To open the page, set all five (Settings, area "Employee relations"):
`hrm.erl.anonymous_reporting_enabled` = on, `hrm.erl.anonymous_notice_en` (and `_ur`): tell reporters what happens and that **what they write may identify them**,
`hrm.erl.anonymous_address_rate_per_minute` (1 to 1,000; many people behind one office address share it), `hrm.erl.anonymous_rate_per_minute` (1 to 10,000, whole customer).
Then mark the types that take reports with `anonymousAllowed` (kinds complaint, harassment, incident, other) and give them an intake.
- The reporter receives a code once. With it they read the status and the team's messages and answer. Nobody, including the vendor, can recover a lost code or find out
  who reported: no address, browser or account is stored.
- **Times:** a report and each reply keep only their day (UTC), and the team hears of them from the daily job `hrm.case_anonymous_notices` (07:10), not at once,
  so a notice never shows when someone wrote. Still tell reporters, in the notice, to write from a personal device and network, never the office's.
- **Offer at least one anonymous type whose intake and committee are independent** (for example an ethics committee outside HR) and say so in the type's name,
  which the page shows: a report about an intake or committee member otherwise reaches that person (R-1309). A member concerned by a report declares a conflict
  on the case and leaves its team; the owner hands the case on.
- The team writes to the reporter with `POST /cases/{id}/reporter-messages` `{text}`; the reporter's answers arrive as replies in the case.
- **The page is `https://<the customer's address>/report`.** Put it on notice boards and in the policy as a plain address or a printed QR code of exactly that address, never a link with
  anything added to it (a tracking link would tell who opened it). Do not link it from an e-mail to one person. It opens in the browser's language (English or Urdu).
- **Operators:** do not log client addresses of `/report` and `/api/public/relations` at a reverse proxy or load balancer; the product records none, but a proxy log would.
- Abuse: answers 429 when a limit is reached. Switch the page off at once with `hrm.erl.anonymous_reporting_enabled` = off (the page answers 404).

## 6. Exports, legal hold and retention
- Export: a member who may export asks `POST /cases/{id}/exports` `{reason}`; another owner, a designated auditor or the team's auditor decides
  (`POST /cases/{id}/exports/{exportId}/decide` `{approve, note}`); the asker downloads the CSV (watermarked) until `hrm.erl.case_export_days` pass.
- Legal hold: `POST /cases/{id}/legal-hold` `{hold: true, reason}` by an owner or a designated auditor (with `purpose`). A held case is never purged.
  Lifting it takes two people (review S1.72 part b M5): one asks `{hold: false, reason}` (answer 202; the hold stays), and **another** owner or designated auditor
  sends `{hold: false, reason}` to lift it; asking `{hold: true, reason}` again withdraws the request. Every step is a note of the case's chain.
- Retention: `hrm.erl.closed_case_retention_months` (no default; 0 keeps closed cases). The daily job `hrm.case_retention` (03:40) empties a closed case's content after that
  many months: files destroyed, texts removed, the number, dates and statuses kept; the reporter's code stops working. It cannot be undone. Check the job centre's runs.

## 7. If something looks wrong
- `GET /cases/{id}/verify` and the daily job `hrm.case_chain_verify`: a changed, removed or inserted note raises the critical security event `hrm.case.chain_broken`.
- A purged case: `summary` is empty and `purgedAt` is set; that is expected.
- "errors.hrm.relations.unavailable" from the public page: nobody of the type's intake can take the report in (no current employment, or conflicted). Fix the type's intake.

## Anonymous surveys and polls: what a database owner can and cannot still see (S1.72c instalment 2, R-1550, R-1566)

Through the product nobody can tell who gave which answer: answers hold no person, user, token or time of day, results appear only after the survey or poll closes, and only for groups of at least the minimum group (`hrm.erl.survey_min_group`; 10 overall when it is not set, no breakdown when it is not set; one breakdown key per survey).

**What is removed by design.** A finished sheet and an anonymous vote wait in `hrm.survey_holds` / `hrm.poll_holds` while the survey or poll is open. The person's completion (`hrm.survey_invites`, `hrm.poll_receipts`) carries only the day. At the close, the held rows are shuffled and written into `hrm.survey_responses` / `hrm.poll_votes` in **one** transaction with new random ids, the system as author, the start of the day and the close day as the only date, and the holds are deleted. The held rows are sealed with the customer's data key at one fixed length per survey or poll (R-1570), and their own dates are constants; the day or time of answering is kept nowhere. After the close the answer tables show no order of arrival, no time finer than a day, no id that orders them and no transaction number that any person's completion shares.

**What a database owner (or anyone with a read login, a backup or, on premises, the customer's own administrator) can still see.** While a survey or an anonymous poll is **open**: the holding rows can be paired with invitations by transaction number and by order of arrival, but each held answer is sealed, so only someone who holds the database **and** the customer's field key can tell who gave which answer. The write-ahead log and backups taken while it was open keep that pairing until they are recycled or deleted. After the close the tables no longer show it, and the deleted holding rows hold only sealed text, which needs the customer's field key to read; run `vacuum hrm.survey_holds, hrm.poll_holds` after a close if the dead rows must go from the files sooner. Physical backups and standbys made while the survey was open still hold the pairing by transaction number, but only as sealed answers. Customers who cannot accept this must not use anonymous surveys on a database whose owner they do not trust; the screens say that results come only after the close.

**Remaining residual, stated plainly (R-1570, second re-check S2).** While a survey or poll is open its held answers are sealed at one length, so a length says nothing, and their own dates are constants. What is left is a person who holds the database **and** the customer's field key (the database owner together with the secret store, WAL and backups included): they can open a held row and pair it with an invitation by transaction number. Nobody holding only the database, a backup or the write-ahead log can read an answer. After the close no pairing remains in the live tables, but someone with the key can still pair from the dead rows (until vacuumed), the write-ahead log and any WAL archive, and backups or standbys made while the survey was open. **Who holds both the database and the key:** on SaaS, the vendor's operators; on premises, the customer's administrator. **Operator step:** after every close of an anonymous survey or poll, run `vacuum hrm.survey_holds, hrm.poll_holds`; backups and WAL taken while it was open stay under the retention rules and are not cleaned by it.

**Sizing while a survey is open (R-1688, slice S1.72e).** Every held sheet of a survey has the same, largest possible size, because a shorter one would tell how much that person wrote. Count about **12 KB for each free-text question and person** (rating and choice questions are tiny). Three free-text questions and 10,000 people: about 360 MB until the close. The largest survey the product allows, 50 free-text questions, holds about 600 KB for each answer: do not send such a survey to thousands of people. The close empties the holds; the vacuum described above gives the space back.
