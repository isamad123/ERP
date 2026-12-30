# Go-live checklist, Release 1

**State: first round, 2026-12-26. Release 1 is not ready: parts of it are still being built, and most lines below are open.** The list is gone through again in the final round, on the finished code.

There is one Release 1 (product owner, R-1990). This is its only checklist; it takes over every line of the earlier 1.0 and 1.1 lists. The last column names the old line (for example "1.0: 4") and the rulings behind it.

**How to use it.** Work down one person at a time. A line is done when the evidence in "Done when" is written next to it with a name and a date. A line that cannot be done is a decision for the product owner, written into `docs/registers/risks-and-changes.md`.
**When:** *R* = before Release 1 is declared ready. *C* = for each customer, before that customer's first real use. *C (if …)* = only for a customer who uses that function.

| Who | Lines |
| --- | --- |
| Product owner | A1 to A20 |
| Payroll and tax professional | B1 to B13 |
| Accountant | C1 to C5 |
| Lawyer | D1 to D10 |
| Native Urdu reviewer | E1 to E3 |
| Outside security tester | F1 |
| Hosting and operations | G1 to G19 |
| Firebase, Google Play, a real phone | H1 to H10 |
| The customer's own people | I1 to I20 |
| Build team, final round | J1 to J14 |

## A. Product owner: decisions
| # | What | When | Done when | Behind it |
| --- | --- | --- | --- | --- |
| A1 | **The salary screens are built** (S1.86, S1.87, decided on 2026-12-26): pay components, salary structures, an employee's salary and pay group, one-time payments. Somebody other than the build team tries them once on the final package. | R | Line J11 has passed | R-2396, R-2427, R-2428 |
| A2 | **What is not built is decided** (2026-12-27): project timesheets and the home page per role are built for Release 1; everything else on the list is Release 1.3. Check once that `release-1-missing.md`, "Not built", names nothing you expect, and read the lines of group C marked "Proposed" in `release-1-gaps.md`: they go to Release 1.3 unless you name them. | R | You have read both lists | R-2305, R-2503, R-3253, R-3260 |
| A3 | Order the outside security test (part F). The test brief is ready and with you, not in the repository; you fill in its section 6 (dates, addresses, contacts) and give it to the firm directly. | R | A firm is chosen and has a date | 1.0: 8; R-203 |
| A4 | Sign the security reviews (`docs/security/`). | R | Name and date in the review | S1.53b |
| A5 | Confirm three money rules marked "confirm at release": who pays the company card's bill (R-2051), whose card it was (R-2130), and how money paid early is taken back later (R-2096 to R-2098). | R | A ruling per rule | R-2051, R-2130, R-2096 to R-2098 |
| A6 | Accept or change the known limits in the release notes, section "Known limits", one by one. Of the three accepted on 2026-12-24 for the former 1.1 (R-1872), two are solved since S1.76b: sign-in attempts are limited per address (R-1801) and no position is taken before the notice is published (R-1805). One is left to confirm here **by name**: the old part inside the phone app (R-1804), accepted until 2027-03-31; after that day the phone build stops until the part is raised or the decision renewed. The details are in the private security review. | R | A ruling per limit | R-1798, R-1801, R-1804, R-1805, R-1872, R-1981, R-2313, R-2315 |
| A7 | Test the phone app's screens with a few real employees (script: `docs/runbooks/mobile-prototype-test.md`), or decide in writing to go without. | R | Test notes, or the decision | 1.1; MUX-13 |
| A8 | Confirm the oldest Android version that is supported (now: Android 8, API 26). | R | Decision in the release notes | 1.1; R-814 |
| A9 | Go through the acceptance script (`acceptance-script-1.0.md`) on the final package. | R | Pass or fail per step, signed | S1.53 |
| A10 | Name who is on call for the platform, and one deputy. Before the first on-premises customer the two names are also in `docs/runbooks/push-relay.md`. | R | The two names | R-771, R-1099 |
| A11 | Say what happens to data when a customer has been on an older trial version: a trial database that held real people is made new, because its old change log keeps names readable. | C (if trial) | Database made new, or the note accepted in writing | 1.0: 9a; R-603, R-609 |
| A12 | Confirm that no company has settled leavers, or moved people to another company, on an earlier version. If one has, ask the build team first; the two lists for people who moved are in the handoff note of S1.83e. | C (if earlier use) | "None", or a plan | R-2148, R-2381 |
| A13 | Slow screens at 50,000 employees were accepted (payroll comparison view 5.6 s, attendance dashboard 2.3 s). Look again when a customer of that size signs. | C (if above 10,000 people) | New figures from G15 accepted | 1.0: 10; R-598 |
| A14 | **No serious defect is open** (severity 1 or 2) **and no finding of a privacy or security review**, or each one is ruled on by name. | R | The list of open findings, empty or with a ruling behind every line | 1.1; ROA-04 |
| A15 | **Make the GitHub repository private,** and set a spending limit in GitHub billing before: a private repository's automatic checks use paid minutes. It is public until then by your decision. Going private takes nothing back that somebody copied before, so line J13 is needed too. | R, before the release is published | The repository page says "Private"; the limit is shown under Billing | R-2640 |
| A16 | **Say in which region files and backups are kept.** The databases can stand in the customer's region; uploaded files and backups go to one store per installation, and nothing checks where that is. | R | The region is written down, and it is in the contract with customers | R-575, FR-HRM-PRV-12 |
| A17 | Confirm that every function of the phone app has its server part on the version that is released. | R | The report of the assurance run (`docs/release/`), read by you | FR-HRM-ROA-01 |
| A18 | **A loan that moves with a person to another company of the group** loses its guarantor, and the pauses already used count again from zero. Keep it so, or change it? | C (if people move) | A ruling | R-3253, list D20 |
| A19 | Choose a map service and an address search, and pay for them. Until then maps show an empty grid without streets, and a work site is placed by hand. | C (if location is used) | `cfg.map.tile_url` is set and the streets show; or "no map" in writing | R-802, R-803, R-884 |
| A20 | **What the editions Starter, Business and Enterprise hold**: which parts of HR, how many people, which support. Today they are an example. | R | The list is given; the build team enters it | R-3468, list D45 |

## B. Payroll and tax professional
Nobody qualified has checked a statutory value yet. The build may not decide any of these.
| # | What | When | Done when | Behind it |
| --- | --- | --- | --- | --- |
| B1 | **Check the Pakistan values** (tax slabs, surcharge, minimum wage, EOBI, social security, gratuity and fund rules) and mark every cell that says "confirm". | R | Signed sheet; their name, qualification and date are inside the signed pack | 1.0: 2; R-460, R-580 |
| B2 | **Five to ten worked examples** (low earner, high earner above the surcharge line, mid-year joiner, a bonus month; province; filer or not). The build team loads them as tests. | R | All examples give the same figures; run again on the customer's own set-up before its first payroll | 1.0: 2 |
| B3 | **Confirm the pay conventions** the program had to choose: the 30-day rule for joiners and leavers, arrears and recoveries in one month, how holds and reversals work, gratuity service counting, minimum wage for part months. | R | A yes or a correction per line | R-175, R-242, R-442 to R-449, R-487 to R-500, R-503 to R-508, R-518 |
| B4 | **Tax treatment of special payments**: bonus and advance runs, correction runs, notice pay, leave paid out, elected arrears, whether arrears count for contributions in the month they are paid (the scheme then says `this_month` or `not_counted`; a company decides for its own fund, R-3767), and a locked month paid later to somebody who was not in it (S1.88 waits for this). Until it is given, the program stops such a person instead of guessing. | R | Treatment per kind of payment, entered in the pack | R-245, R-441, R-445, R-446, R-463, R-2421 |
| B5 | Pay in another currency: how it enters tax and contributions. Until then such an employee cannot be calculated if the pay counts for tax. | C (if foreign pay) | Rule given | R-2057, R-2066 |
| B6 | Interest when a loan is repaid early, and tax on low-interest loans. Not worked out by the program today. | C (if loans with interest) | Rule given, or handled by hand | R-182, R-2053, R-2054 |
| B7 | **Official layouts for returns and tax certificates**, one at a time, each with a test file and the expected result. Until then returns are filed outside the program. | C | A signed pack per layout | 1.0: 5; R-560, R-191, R-562 |
| B8 | **Working-life rules of Pakistan that the package does not bring**: leave entitlements, working-time limits, overtime rates, official forms. Until then each customer types them in. | R | The rules per province in the signed pack, or "each customer enters them" in writing | R-002, R-145, R-261, R-471, R-472 |
| B9 | Which identity number counts as the tax number (national identity card, tax number or either). The warning about a missing one stays off until it is said. | R | The kinds are entered in the setting `hrm.pay.tax_id_kinds` | R-245 |
| B10 | **The legal deadlines** for returns and payments, for the compliance calendar, which is empty at the start. | C | The deadlines are entered, each with its source | R-191, R-471, R-493 |
| B11 | What to do with a tax certificate when the last month of the year does not add up with a later correction. Today the program names the person and holds the certificate back. | R | Rule given | R-2144 |
| B12 | **Somebody who moves to another company of the group:** what the two companies and the two provident funds owe each other for the earlier years, who gets the profit for the days before the move, and what becomes of gratuity when the service does not go along. | C (if people move) | Rule given, with the accountant (C4) | R-2552, R-2565, R-2655 |
| B13 | **Contributions of people who are not paid monthly**: how the monthly amount and the monthly ceiling of a contribution are shared over weeks, two weeks or half months, and how a week that lies in two months counts. Until then the program stops such a payroll run. | C (if a pay group is not monthly) | Rule given | R-3257, R-3283 |

## C. Accountant (the customer's)
| # | What | When | Done when | Behind it |
| --- | --- | --- | --- | --- |
| C1 | Say which accounts each kind of payroll entry goes to, the payment of claims and of held salaries included. Until every kind has its accounts, the journal file cannot be made. | C | First test journal accepted | R-741 |
| C2 | Confirm the two rules for leave owed at the year end: days carried over still count on the last day, and what stands when the month was locked before the year end was confirmed. | C | Yes, or a correction | R-2147 |
| C3 | Confirm the divisor for an unpaid absent day, if the company deducts absence. | C (if used) | The number in the attendance policy | R-487 |
| C4 | Confirm what the old company takes back from its books when somebody moves to another company of the group: the money for leave goes with the leave, the gratuity goes only with the years of service. | C (if people move) | Yes, or a correction | R-2379, R-2552 |
| C5 | Confirm that a month's pay goes whole to the department of the last day, also for somebody who moved in the middle of the month, and that back pay goes to the new department. | C | Yes, or a correction | R-2207, R-2465 |

## D. Lawyer
| # | What | When | Done when | Behind it |
| --- | --- | --- | --- | --- |
| D1 | How long each kind of personal data is kept. Without these numbers the program erases nothing. | C | Periods entered, or "none" in writing; mode "approval" | 1.0: 18; R-203 |
| D2 | The legal ground for the change log, which can never be altered, and for the copies of names it still holds (account titles, sign-in e-mail). | R | Written opinion | 1.0: 9; R-602, R-603, R-606, R-609 |
| D3 | Texts written by people in records that must be kept after an erasure; salaries and network addresses in the database. | R | Written opinion | 1.0: 9b, 9c; R-534, R-535 |
| D4 | Must a person who asks for their data also get what HR wrote about their exit? Today it is named as withheld. | R | Written opinion | 1.1; R-1754 |
| D5 | **Attendance by location:** the purpose list with its legal ground, the notice to employees and the impact assessment. | C (if location is used) | No line left "to review"; notice published | 1.0: 23; R-871, R-977 |
| D6 | **Work-time trails** (route between check-in and check-out, chosen people with consent): the legal review. The program does not start a trail before HR records who made the review and when. | C (if trails) | The review recorded in the program | CR-199, R-1910 |
| D7 | Anonymous reports and employee cases: the notice texts of the public report page. | C (if used) | Texts approved | S1.72 |
| D8 | **Fingerprint and face machines:** is the date on which the employee agreed enough, or is a signed text needed, and how long is it kept? | C (if such machines) | Written opinion | R-280 |
| D9 | **A customer who leaves:** how many days must their data be kept after the closing before it may be deleted (payroll and tax papers included), and who must keep it, the vendor or the customer? Without this number the program deletes no customer. | R | A number of days in writing, entered as `ERP_LEGAL_KEEP_DAYS` | R-3373, G19 |
| D10 | **What the vendor keeps after a deletion** (code, name, contract, licence and usage figures, the contact, the vendor's own log, the certificate): for how long, and may the contact's name and address be among it? The program deletes none of it by itself. | R | Written opinion | R-3377, G19 |

## E. Native Urdu reviewer
| # | What | When | Done when | Behind it |
| --- | --- | --- | --- | --- |
| E1 | Read the Urdu texts of web and phone not reviewed yet (a spreadsheet, one row per text). Most Urdu was prepared by machine. | R | Sheet loaded back with name and date | 1.0: 3; R-062, R-517, R-522, R-556 |
| E2 | Agree the word list `docs/glossary/ur.md` (terms marked "to review"). | R | No term left "to review" | 1.1 |
| E3 | Look at one printed payslip and one printed letter in Urdu. | R | The two prints kept with the sign-off | 1.0: 3 |

## F. Outside security tester
| # | What | When | Done when | Behind it |
| --- | --- | --- | --- | --- |
| F1 | Penetration test, from the brief the product owner holds, of the web, the phone app, the public pages (careers, anonymous reports, ID card check) and the installed servers, by an independent firm. | R | Report received; every high and medium finding fixed or ruled on | 1.0: 8; R-203, MSEC-16, ROA-04 |

## G. Hosting and operations
| # | What | When | Done when | Behind it |
| --- | --- | --- | --- | --- |
| G1 | Check the release before unpacking it: the vendor's signature, then the checksums. | C | "Verified OK" and "OK" kept with the install log | 1.0: 11 |
| G2 | HTTPS with a trusted certificate on every address; the proxy passes the host name and the caller's real address. | C | Browser shows the certificate; `deploy/smoke.sh` passes on the public address | 1.0: 12; R-070 |
| G3 | **The caller's address reaches the product**, which limits wrong sign-ins per address itself (60 a minute, R-1801). Name every proxy on another machine in `ERP_TRUSTED_PROXIES`; the outermost one writes `X-Forwarded-For` itself. | C | The two checks of "The proxy in front" (`docs/runbooks/release-and-install.md`): the sign-in log shows the caller's address, also when the caller sends a made-up header | 1.1; R-574, R-1801, R-2311, R-2320 |
| G4 | The proxy does not log the query text of `/api/hrm/attendance/location-*` (it holds the reason somebody looked). | C (if location is used) | Proxy setting | 1.0: 23 |
| G5 | Programs on the servers: a browser for PDFs, QPDF, ClamAV, the PostgreSQL 16 tools. | C | `install.sh` prints no tool warning; a test payslip prints; an upload is scanned | 1.0: 13 |
| G6 | **Backups:** the server-level backup with 15-minute logs, the daily encrypted backup per customer, the file store and the key store. The keys are kept away from the backups. On one server with `deploy/server/`: `continuous.sh` switched on for the production, its alarm too (`single-server-ubuntu.md`, steps 8 and 8a). | C | First restore drill passes (`deploy/tenant-restore.sh`; on one server `restore.sh --trial yes` and `--trial yes --at latest`), its time written down; the alarm's e-mail came once on purpose | 1.0: 14; NFR-17; R-3369 |
| G7 | **Practise going back to a backup** once with the hosts stopped (`deploy/put-in-service.sh`). | C | The customer opens on the restored copy | R-2394, R-2404 |
| G8 | Only the operator command uses the owner login of the control database, and the running servers do not hold the database administrator's password. | C | `grep -l erp_cp_owner <settings folder>/*.env` names `migrator.env` only (the settings folder is the one the running servers read: `$ERP_STATE`, or `$ERP_STATE/release-<version>` after an upgrade with `--control-plane-only yes`); `tr '\0' '\n' < /proc/<number of the API or worker process>/environ \| cut -d= -f1` shows no `ERP_PG_ADMIN_PASSWORD`; `grep -l OPERATOR <settings folder>/*.env` names `migrator.env` only, and `cluster credentials` says "administrator credential in the operator's store" for every server | 1.0: 19; R-578, R-2406, R-2502, R-3340 |
| G9 | At least two platform administrators, each with their own authenticator (a new installation makes both; both open their own link). | C | Console user list | 1.0: 16; R-037 |
| G10 | Mail: the relay works and the customer's sender address is checked. | C | A test message arrives; the log says "sent" | 1.0: 17 |
| G11 | The console says which installation it is (production or test). | C | Banner | 1.0: 22; R-766 |
| G12 | Vendor support access tried once from request to end; only support staff hold the support role; the customer's time limit is set. | C | Entries in both audit logs | 1.0: 21 |
| G13 | Test copy of a customer: made from the console, masking report attached, a message to an unlisted address shown "not sent". A copy is refused when something in it may still be a real person's; the page then names the places and no copy is kept. | C (if the add-on is bought) | Masking report and delivery log | 1.0: 20; R-1815 |
| G14 | **Upgrades of many customers: databases first, servers after** (`docs/runbooks/fleet-releases.md`). The new servers cannot serve a customer whose database is not upgraded yet. | every later release | The run page shows every customer upgraded before the servers change | R-2392 |
| G15 | Measure again on the real servers for a customer above 10,000 people: payroll of everyone, reports, a neighbour customer during payroll, database size. Plan disk by `sizing-guide.md` (70 GB for 50,000 people and 24 months). | C (if above 10,000 people) | Figures added to the load report | 1.0: 6; R-528, R-570 |
| G16 | A time window for upgrading a large customer (filling the monthly attendance totals took 42 to 49 s for 9 million day rows on a database made before S1.52b). Very large one-step jobs, such as comparing a run of 10,000 people with the old system, are run outside working hours. | C (if large) | Window agreed | 1.0: 7; R-572, R-1816, R-1892 |
| G17 | **Somebody outside the server watches that the background program lives**: it sends the alerts, so it cannot report its own end. | C | The watch rings when the program is stopped once on purpose | R-025 |
| G18 | **Production and test on one server** (`docs/runbooks/single-server-ubuntu.md`): the owner knows that one fault stops both (R-3212), has decided how much work may be lost (R-3215), and has the settings and keys in the vault, proved by a trial restore with the copy from there (R-3320). | C (if one server) | Both smoke tests, one trial restore of each, the Monday e-mail of the daily check, the two decisions written down | CR-229 |
| G19 | **Deleting a customer who left** (`docs/runbooks/customer-leaves.md`): the legal period of D9 is set on the server of the console; the exchange folder is named there too where one is used; a test customer was closed and deleted once and the certificate checked with openssl. | R | The certificate of the test customer; the page of a real customer no longer says "Not set on this server" | R-3373, R-3376 |

## H. Firebase, Google Play, a real phone
| # | What | Who | When | Done when | Behind it |
| --- | --- | --- | --- | --- | --- |
| H1 | Two Firebase projects (test and real) under the company's own Google account, with two named owners. The real project file goes to the build, the server's key into the key store. | Product owner | R (for push) | A test alert arrives on a phone | 1.1; R-772, R-1871 |
| H2 | On-premises customers get push through the vendor's relay: deployed, limits set, installation registered. | Operations | C (if on-premises) | `push relay status` says ok | 1.1; R-771, R-786, R-728 |
| H3 | Google Play developer account and listing; the privacy answers from `docs/runbooks/mobile-release.md`, section 4 (location **is** collected), and there the declaration of the trail's visible service with its short video. | Product owner | R | Listing accepted by Google | 1.1; R-1808, R-2260 |
| H4 | The Android signing key, kept outside the repository, with a second person who can use it. | Product owner | R | Key owners named | 1.1 |
| H5 | A customer who gets the app directly: the package with its checksum handed to their IT. | Operations | C (if private package) | IT confirms the checksum | 1.1; R-622 |
| H6 | **First sign-in, sign-out and change of person on a real phone** with the release package, better also on the oldest supported Android: the app opens after a first sign-in; no alert of the person arrives after sign-out from the lock screen; B sees nothing of A and A's waiting punch is not sent in B's name; closing the app in the middle of B's sign-in does no harm; if A signs in again, A's punch is still sent. | Tester with a phone | R | Phone, Android and app version, date and name for each case | 1.1; R-1802 |
| H7 | On a real phone: a punch with location, a photograph and a signature on a task, opening a payslip, a long day without a connection. With work-time trails also the list for a real phone in `docs/runbooks/mobile-release.md`. | Tester with a phone | R | The same record | R-1448, R-1583, R-814, S1.81e |
| H8 | Speed, memory and battery on a cheap phone, within `mobile/budget.json`. | Tester with a phone | R | Figures in `docs/performance/S1.65-mobile.md` | 1.1; MOB-05 |
| H9 | The lowest app version that may still connect, and how old apps are told to update. The app of 2026-12-25 can lose waiting work when a customer is suspended; newer ones do not. | Product owner | R, then every app release | Plan written; setting `itg.mobile.min_version.android` | 1.1; R-2398 |
| H10 | Company logo, card order and help link in the app, if wanted (the server does not send them today). | Product owner | R | Built, or decided against | 1.1; R-912 |

## I. The customer's own people
| # | What | Who | When | Done when | Behind it |
| --- | --- | --- | --- | --- | --- |
| I1 | **Two administrators.** Personal and pay roles always wait for the second one. | Administrator | C | Both can sign in | CR-210 |
| I2 | "Validated pack content only, or a second approver" is switched on. | Administrator | C | Settings screen | 1.0: 1; R-581 |
| I3 | **Install the Pakistan pack before the first month that is paid.** Its rules start on the day of installation; for an earlier month HR first copies the tax rule into a policy of the company with an earlier start. | HR and payroll | C | The first run calculates everyone | R-962, R-2400 |
| I4 | The bank's file layout and reply layout entered; a small pilot payment accepted by the bank and its reply read back. | Payroll with the bank | C | The bank's answer | 1.0: 4; R-177, R-178 |
| I5 | One month paid in both systems and compared (parallel run). | Payroll | C | Comparison signed off | S1.62 |
| I6 | Location: the notice is published **before** location is switched on (without one the phones take no position and the server refuses the punch); how long evidence is kept, what happens to open exceptions when a month closes, and whether a reason is asked are set; everybody who may see positions has read the rules of use. | HR | C (if location is used) | Screenshots of notice, settings and job list | 1.0: 23; R-1805, R-872, R-875 |
| I7 | The biometric device tried with the real device (never done so far). | HR with IT | C (if devices) | Punches of one day arrive | R-278 |
| I8 | The staff directory is off for customers from before it existed, on for new ones. Work numbers and addresses are checked before it is switched on. | HR | C | Setting chosen | 1.1; R-1651 |
| I9 | The executive dashboard hides groups of fewer than 5 people. Keep it or choose a number (2 at least); look at who gets the role "executive"; the map stays off unless the privacy policy allows it. | Administrator | C (if used) | Setting and role list | 1.1; R-1390, R-1393 |
| I10 | HR knows: the program does not tell an employee the result of a probation review. HR issues the letter or tells the person. | HR | C | Told | 1.1; R-1751 |
| I11 | Reasons for decisions about employee cases are written in the case's notes, not in the approval comment; each case type has more than one person who takes reports in. | HR | C (if cases) | Told | R-1207 |
| I12 | How long candidates' data is kept is set before the careers page is opened. | HR | C (if recruitment) | Setting | R-702 |
| I13 | A line manager signs in and checks that the screens show what they need and nothing more. | A line manager | C | Notes | 1.0: 9b; R-615 |
| I14 | **The rules for gratuity, notice pay and leave paid out are entered and checked** before the first final settlement; without them no settlement can be completed. | Payroll with the tax professional | C | A test settlement gives the figures worked out by hand | R-185, R-239, R-463 |
| I15 | Compare the 20 banks of the package with the State Bank's list, and the holidays of 2027 with the government's notice; both were typed in without a source. | Administrator and HR | C | Both compared; corrections are told to the build team | R-368, R-370 |
| I16 | **The choices only the customer can make**: which details employees may change; weekly days off and holidays before leave opens; whether staff is planned by posts or by headcount; sign-ins linked to employees; how much of a salary a loan may take; the public web address for the check of ID cards. | HR and payroll | C | Each setting looked at and set | R-119, R-137, R-141, R-181, R-220 |
| I17 | **The real limits and interest of loans and expenses, the insurance premiums and the rules of the provident fund** (who may take money out, how profit is shared) are entered; what the program holds until then is invented. | Payroll with the trustees of the fund | C | Each value on paper, signed by who decided it, and entered | R-3462 |
| I18 | **Notice periods, probation, the kinds of employee and the reasons for a change** are entered or confirmed; the program has no values for the first two and marks the lists "provisional". | HR with a labour-law professional | C | Each value on paper, with its source, and entered | R-3468, list D46 |
| I19 | **The figures of senior management**: from how many people on a group is shown, who may see pay totals, and what "employer cost" shall mean. | Customer with the accountant | C | Written down; the settings and the right are entered | R-3473, list D47 |
| I20 | **Employee cases**: the stages, the days for an answer, the letters and the notice for reports without a name are written with a lawyer and entered before the first case; what the program holds are examples. | HR with a lawyer | C (if cases) | Entered and read once | R-3670, list D48 |

## J. Build team: the final round, on the finished code
| # | What | State on 2026-12-26 | Behind it |
| --- | --- | --- | --- |
| J1 | Every part of Release 1 merged, each class B part with its fresh review. | Open: `release-1-missing.md`, "Being built" | R-1990 |
| J2 | Package twice and compare; install test of both profiles; container images (workflow `release`). | First round passed by hand and in the workflow `release` (run 51977358080, `24c6eff2`); the images were built, none has run as a server | `rehearsal-1-round-1.md` |
| J3 | Upgrade with data, restore, way back. | First round: see the report. The way back from a failed upgrade is part of it | the same; R-2404 |
| J4 | Previous phone client, frozen calls, offline matrix. | First round: see the report | the same |
| J5 | Emulator run on Android 8 and 14 (workflow `mobile-device-test`) on the commit that is released; keep its report: it also reads the app's files as root (R-2310). | Only the trail part has run (Android 14, S1.81e) | 1.1 |
| J6 | Record the frozen phone calls once more **on the commit that is released**, then tag. Never after. Replace the pinned client in `tests/Mobile/previous`. | Open | R-1974 |
| J7 | Load test on the final code (S1.76c), the executive dashboard included. | Open | R-1399 to R-1409 |
| J8 | The release's own line in the program (`release-catalogue.json`): it still says 1.0.0 of 2026-12-08 with the old notes. The date decides whether a customer's maintenance covers the release, so it must be right. | Open | R-2401 |
| J9 | App version and `versionCode` raised; no key or Firebase file in the repository. | Open | 1.1 |
| J10 | The scope ledger made again and read: `python3 build/release/scope-ledger.py`. | First round made | R-1990 |
| J11 | **Give a salary through the web pages only**: pay components, a salary structure, an employee's salary, a raise and a one-time payment, then a payroll month with them. No programming interface and no help from the build team. | Open. An automated browser test does it on every pull request (`first-payroll.spec.ts`); the final round does it by hand | R-2396 |
| J12 | Sign with the vendor's real key, offline. Never in a rehearsal. | Open | `docs/runbooks/release-and-install.md` |
| J13 | **No security fault that is still open is described on GitHub:** register, reviews, handoff notes, pull requests, comments and issues are searched before the release is published. | Open | R-2640 |
| J14 | **Walk through the daily tasks of each role** on the finished program: employee, manager, HR, payroll, finance, administrator; only the pages, only the shipped roles. | Open; plan `role-walk-1.md` | R-2308 |
