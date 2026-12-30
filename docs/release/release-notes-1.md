# Release notes, Release 1

**Draft of the first rehearsal round, 2026-12-26. Release 1 is not finished and not ready.** Parts of it are still being built (section "Still being built"). These notes are made final with the last round.

There is one Release 1 (R-1990). It holds everything that was planned under the names 1.0, 1.1 and 1.2, and these are its only notes. What must happen before anybody uses it for real: `go-live-checklist-1.md`. Every requirement with its state and proof: `release-1-requirements.csv`; what is missing: `release-1-missing.md` (both kept by the vendor, not in the package).

## What the product does
An HR and payroll system for companies in Pakistan, in English and Urdu, on the web and as an Android app. It is run by us for many customers, or by a customer on its own servers. Every customer has its own database.

| Area | In plain words |
| --- | --- |
| **People** | Employee records with their history, positions and planned staff numbers, documents with expiry reminders, letters, policies that people accept, joining and leaving with checklists, ID cards, bulk changes and reorganisations |
| **Time** | Check-in by web, QR code, kiosk (with a PIN if the company wants one), fingerprint device and phone; shifts, rosters, holidays and Ramzan times; lateness, overtime, corrections; the month is locked when payroll is calculated |
| **Location** (off until switched on) | Sites with boundaries, punches judged against them, a map of punches, journeys of field staff; work-time trails only for chosen people who agreed |
| **Leave** | Types and balances, requests and approvals, the year end, blackout days, what the company owes in leave |
| **Payroll** | Pay components, salary structures and salaries on their own pages; monthly runs from calculation to lock with two people, income tax and contributions from tables, gratuity, arrears, bonuses, salary holds, a salary paid early in the month, corrections, final settlement, loans, expense claims, travel advances and company cards, bank files, payslips, a journal file for the accounts, comparison with the old system, "what if" calculations, several companies and currencies |
| **Pay and benefits** | Pay ranges, increment rounds, benefits, provident fund, a statement of everything a person gets |
| **Performance and learning** | Goals, reviews with anonymous colleagues' answers, calibration, talent grid, improvement plans, courses, compulsory training, training bonds |
| **Recruitment** | Requests to hire, a public careers page, interviews with score cards, offers accepted online, reports |
| **Employee relations** | Confidential cases, anonymous reports, a helpdesk, company assets (partly without screens), announcements, polls and surveys |
| **Field work** | Tasks with photographs, signature and place, reviewed by a supervisor |
| **For everyone** | A page of one's own, a manager's page, workspaces for HR and payroll, a dashboard for directors that hides small groups |
| **Android app** | Attendance, work-time trails for those who agreed, leave, payslips, documents, tasks, requests, learning, reviews, approvals, resignation and own grievances; it works without a connection and sends later |
| **Safety** | Roles, record and field rules, a second person for sensitive changes, conflict-of-duty rules, a change log that cannot be altered unseen, privacy tools, encrypted backups |
| **For the operator** | A console for customers and licences, upgrades in steps with test customers first, test copies with masked data, support access only with the customer's consent |

## Known limits
**Nobody qualified has checked the Pakistan tax and contribution values yet.** They are drafts. No official bank file, tax return or tax certificate layout is included; each is loaded when a professional or the bank supplies it. Retention periods are empty until the customer's lawyer gives them.

What a customer will notice first (the full list is `release-1-missing.md`):
- **Somebody hired, or put into a pay group, after a month was locked is not paid for that month by itself** (R-2421). Payroll names the person and the month in every run, and HR pays it with a one-time input. Paying it automatically waits for the payroll and tax professional (S1.88).
- **Works, but has no page until Release 1.3** (R-2308; a programmer can use it through the programming interface): sending events to other programs, record types of your own, printers and the print queue, sending and signing documents, status models, trying out approval routes, policies and location rules, booking desks or lockers, uniforms and consumables, importing assets, extra reporting lines between units, reversing one journal entry, a page behind the QR code of an ID card.
- No page yet for the security overview and alerts (being built, S1.95 to S1.98). A report schedule can be seen on a page but not made there.
- No page shows payroll and finance each month whether the totals agree (payslips, bank file, journal, loans, tax). The product owner left it out of Release 1 for now (R-2641); the payroll reports, the bank file and the journal file hold the figures to compare.
- No iPhone app (1.3), no Arabic, no SMS, no direct link to banks or tax offices.
- **Not in Release 1, marked for Release 1.3 without a date** (R-2305, R-2503): expense claims and loan requests from the phone, accounts in other systems made by themselves, union records, links to learning platforms, a skills list, government hiring and confidential reports, asking to swap a shift, street addresses for positions, an assistant in the phone app and written summaries by it, a check that the phone app is the genuine one, sign-in through the company's identity provider, WhatsApp.
- Pay in another currency cannot be calculated when it counts for tax or contributions (the person is stopped, never guessed).
- Wrong sign-ins are limited per account and per network address (60 a minute, R-1801). While somebody behind an address goes on failing on purpose, a **new** phone or browser there has to wait; one the person has used before gets in (R-2321).
- At 50,000 people some screens are slower than two seconds, and a large payroll slows a neighbour customer on the same machine.
- The phone app checks the server's certificate as Android does, against the authorities Android trusts. It cannot be tied to one certificate ("pinning"); the product owner accepted this for Release 1 (R-2313).
- **An old part inside the phone app** (R-1804): one library the app brings in is no longer maintained. Its published warnings are about functions the app does not use, and there is no newer version to take yet. The other old parts are raised.
- Phone: a wrong phone clock shifts the counted time (flagged); a photograph taken before a permission was lost stays on the phone; a firewall that answers "forbidden" in the server's place makes a waiting action final (R-1798, R-1981).

## Still being built on 2026-12-27
The pages for functions that have none yet (S1.95 to S1.98); the last parts on access rules and shown amounts (S1.93, S1.94); the load test on the final code. The outside security test has not been ordered yet.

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

## The ready-made roles (G1)
Each ready-made role now does the work of its pages alone; there are three new ones for named people or accounts (two for employee-relations cases, one for a check-in screen). `migrate` updates the roles nobody changed and names every changed or copied one that `lacks` a right, a reach or a field rule: its administrator adds it, or leaves it out on purpose.
**The Payroll Officer enters salaries and one-time inputs, a payroll manager approves them.** Look at the setting "Approval of salary structure and compensation changes" (`hrm.pay.change_approval`) before the upgrade: where a company switched it off, what the officer enters is in force at once.
The upgrade names such companies (`REVIEW setting`); switch the approval on, or copy the role with the three pay fields read only. A company whose payroll managers enter one-time inputs themselves needs a second payroll manager to approve them. A run is not locked while such an input waits, and such an input does not expire while its pay period is open; when the period is closed first, the person who sent it is told.

## Rights and companies (S1.84c)
A right counts for the companies and people its role was given for, in every action and on every page. With one company, or the same roles for every company, nothing changes. Otherwise look at these before the upgrade:
- Who works for several companies needs the role in each of them, or for all companies. This now holds for company assets, resources and bookings, the helpdesk, the knowledge base and the set-up checklist too: with a role for one company they show that company only. One's own assets, bookings and tickets, and articles for everybody, stay as they were.
- Who holds different roles in different companies uses each role where it was given, also when another role shows them more: payroll, payments, loans, settlements, letters, recruitment, planning and employee records.
- A document made on request asks its right, and the right for salaries, for the company of the record it is about (S1.94).
- A candidate who applied to several companies is erased by somebody who holds the right in all of them.
- Report schedules, imported files, notification rules, findings, waiting changes and the HR workspace show the companies the role was given for, and what counts for all companies.
- "Team" pages show the people of the role that gives the team right.
- What the whole customer shares is changed only with a role for all companies (S1.94): wording, option lists, custom fields, packs, roles and groups, notice texts, webhooks and API clients, banks, calendars, kinds of units, hierarchies, kinds of documents and letters, letting the vendor's support in, the licence file, and list views shared with a role. A Company Admin of one company no longer adds hierarchies or kinds of units; an HR Admin of one company no longer changes the kinds of documents and letters. Roles for all companies, and a customer with one company: nothing changes.
- **Before a second company is added, somebody needs the Tenant Admin role for all companies.** Until then a role for the only company covers everything; afterwards it covers that company, also when the others are archived later. The page says so when nobody has the role yet. An upgrade names a customer with several companies whose administrators are all of one company (`REVIEW administrators`).
- **Two administrators for all companies.** The last one can no longer be disabled or lose the role, and a change nobody else could approve is refused at once with what to do, instead of waiting until it expires. The set-up checklist asks for the second one.
- **The account rule.** Changing the e-mail address or the name to sign in with, resetting the second step, changing the status (disabling, locking) and sending a password link or an invitation need the right for every company in which the person has a role that gives more than the roles for ordinary people: administrators, HR, payroll, line managers, executives, auditors, and roles of your own. Somebody with such a role for all companies is looked after by an administrator for all companies. Ordinary people (Employee, Business User, Approver) are looked after as before, whatever company their role was given for, and everybody who may unlock accounts still unlocks any.
- **"Access ends on" now ends the access.** Until now the date in a person's account was only shown. From the day after it the person cannot sign in or go on working in an open session. Their account is disabled by a daily run, or before it at the first contact of their phone; the phone erases the company's data at its first contact after that day. **Look at the dates before the upgrade:** `migrate` names every open account whose date has passed (`REVIEW account`), and they are disabled as just said; it also names a customer whose tenant administrators all have an end date (`REVIEW administrators`); give a later date to whoever still needs the account. The date is set by whoever may change the account (the account rule above); a day in the past ends the account at once, a later one opens it again as long as it has not been disabled (after that an administrator also activates it, and the phone is signed in anew); nobody postpones or removes their own; the last administrator gets none.
- The Tenant Admin role always keeps the permissions to approve waiting changes and to change settings, as it already does for managing and assigning roles. An upgrade names a customer whose role lacks one; `tenant admin-role-repair` adds it back.
- Reports and dashboards show the rows a person may read, as before.

## Letters and employees' papers (G9)
- **Letters can state the salary.** The salary certificate always does; offer, appointment and increment letters do when the person who makes them may see that salary, otherwise they are made without the amount, as before. **Letters, Letter types** decides it for each kind. The amount is the pay agreed, in its own currency; parts worked out each month are named without a figure. A certificate is refused when your own text of it prints no salary.
- **Payroll makes and approves letters with a salary**, because the HR administrator may not see salaries. An employee's request for a certificate now reaches payroll. Payroll managers cancel such letters (not those of a final settlement the leaver has accepted); HR may cancel a draft that is no longer true without seeing the amount. Payroll sees only the kinds of letters that can state a salary (field `hr_letters` in the role's field rules), and nobody makes, sends, issues or cancels a letter about themselves. A company may let employees get the certificate at once (self-service).
- **HR's own words** stand in every letter except the two of the final settlement. A warning and a show-cause letter cannot be sent or issued without them.
- **Rules for how long files are kept now reach employees' papers.** A rule you saved before this version destroys none of them by itself: they appear under "Due for review" until you save the rule again. The time counts from the day a file was stored, also for people who still work with you. "Due for review" lists files of records the reader may read; the HR administrator now has this page.
- **An upgrade brings the texts of the shipped letters up to date** where you never changed them. Texts you changed stay; `migrate` names those that lack the new fields (`REVIEW document template`). To add them by hand: `salary.gross`, `salary.currency`, `letter.text`.
- The data protection document now names all three ways a position can be taken (punch, field task, work-time trail). Look at the copy your lawyer has already filled in.

## Personal details and one's own records (X3)
- **A second person for everything of one's own.** HR administrators ask for a change of their own employment as before; a colleague approves it. The person who approves a travel advance does not record its payout: a company with one person in finance gives a second one that right.
- **A shared check-in screen needs an account with the role "Check-in screen".** HR Admin no longer opens the kiosk and the gate code. `migrate` changes an untouched HR Admin and names one you changed (`REVIEW role`).
- **A hidden value reads `****`.** Only long numbers (an account, an identity card, a telephone) still show their last four characters.
- **Names in the attendance and leave reports** follow the rules for personal details: a file that holds them asks for a reason. A report sent by a schedule or a file exchange leaves the name columns out.
- **The words of a resignation are read by HR and the person**, not by the line manager, and the form says so. **A letter type says who handles it**; warning and show-cause letters are HR's.
- **An erasure also takes** the copies in approval requests, every photo and the papers handed in with requests about attendance, duty and leave. Receipts of expense claims and payments that were made stay until the accountant and the lawyer have answered.
- **A survey or poll keeps the smallest group of the day it closed.** One closed before this version gets the number in force when the nightly job first runs.
- **An approved expense claim whose salary does not come** can be moved to the next month or to a payment run ("Pay another way").

## For operators
- **First installation:** `docs/runbooks/release-and-install.md`. No customer uses an earlier version, so there is nothing to upgrade on day one.
- **Upgrades from now on: databases first, servers after.** The old servers work on an upgraded database; the new servers do not work on one that is not upgraded (R-2392). `docs/runbooks/fleet-releases.md` gives the order; `install.sh --control-plane-only yes` prepares it.
- **Going back to a backup:** `docs/runbooks/tenant-backup-restore.md`, with `deploy/put-in-service.sh`. It works after an upgrade that failed and after one that succeeded, and the next upgrade takes the customer again (R-2404).
- **Backups of an installation on one server, two steps once** (`docs/runbooks/single-server-ubuntu.md`, step 8):
  - Wherever a trial restore has already run with an earlier version, the storage gets a new login and a new password, with new places for the backups; then the vault again.
  - Every installation has a storage login and a password of its own. Where production and test share one today, the daily backup stops with that sentence after the update, until step 8 is done.
- **The Pakistan pack's rules start on the day it is installed.** For a month before that day, copy the tax rule into a policy of the company (R-2400).
- **The staff directory** is off for a customer whose database is older than the directory; new customers start with it on (R-1651).
- **Wrong sign-ins per address** (R-1801, R-2311, R-2320): name every proxy or load balancer on another machine in `ERP_TRUSTED_PROXIES`; the one on the same machine is trusted by itself. The outermost one must write `X-Forwarded-For` itself, else everybody shares one address (`docs/runbooks/release-and-install.md`). Host settings `SignIn__FailuresPerAddressPerMinute` (60) and `SignIn__PasswordLinksPerAddressPerMinute` (20); 0 only when the proxy limits instead. Browsers keep the cookie `__Secure-erp_kb` for this.
- **Own pay on a phone** (R-2318): everything that shows a salary asks for the password first, letters included. Browsers and other systems notice nothing.
- **New warnings of payroll (G6):** the validation of a run now names set-ups that cannot be right. A company with a tax rule may see "left out of the tax and nobody said so" for everybody at once, when a common pay component has no word of the rule. One new version of that component ends it (`docs/runbooks/salary-setup.md`).
- **Corrections in payroll (G7):** a correction of a closed month now also gives back what was taken for lateness and is no longer due, and a waiver can be asked for after closing. This also works when the attendance was closed before payroll was calculated, and leave follows somebody who moved to another company. The newest salary and the newest tax table can be corrected from their first day, always by two people. Pay periods made by mistake can be taken away while nothing uses them. A bonus or correction run whose payments were all taken back can be closed. The audit page and the payroll reports have a tab "Overridden rules". Nothing changes for a company that uses none of it, except the reminder when the next pay periods are missing (setting "Reminder to make the next pay periods", 30 days).
- **Early salary release:** the shipped month-end payslip now also shows what was paid early and what is carried to later months. An upgrade does not change a payslip layout that exists already: for a customer made before this version an administrator adds the new shipped text as a new version of the template `payslip`, in English and Urdu, before the first early payment (R-2178; `docs/runbooks/payslips.md`).
- **Journal file:** claims paid by payroll and released salaries need accounts of their own before the file can be made (R-741).
- A development or test database migrated between #316 and the restore of `V202612121411__kernel__design_s1_74b.sql` refuses to upgrade (`checksum_changed`): make it again (R-1607).

## Runbooks in the package
Installation `release-and-install.md`; customers and commands `tenant-operations.md`; console `platform-console.md`; upgrades of many customers `fleet-releases.md`; backups `tenant-backup-restore.md`; test copies `environments.md`; support access `support-access.md`; files and virus scan `file-store.md`; mail `mail-setup.md`; PDFs `pdf-rendering.md`; payslips `payslips.md`; phone app `mobile-release.md`, `mobile-setup.md`, `mobile-support.md`; push for on-premises `push-relay.md`; interfaces `api-clients.md`, `api-versioning.md`, `webhooks.md`, `file-exchange.md`; sizes `sizing-guide.md`.
