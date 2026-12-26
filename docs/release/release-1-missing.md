# What is missing in Release 1 (first round of the rehearsal)

**This is not a statement that the release is ready.** Parts of Release 1 are still being built; the list is made again in the final round.

Made by `build/release/scope-ledger.py` from `release-1-findings.csv`: change the findings, not this file. Every requirement with its proof: `release-1-requirements.csv`.

## The count

| State | Requirements |
| --- | --- |
| Built, and an automated test names it | 622 |
| Built, and checked by a test that does not name it (looked up by hand) | 48 |
| Built, but no test checks it | 1 |
| Partly built: something it asks for is missing or untested | 142 |
| The program can do it, but it waits for data or a check from outside | 18 |
| In an open pull request | 13 |
| Not built | 20 |
| Only a person can fulfil it | 5 |
| **All of Release 1** | **869** |

"A test names it" means that at least part of the requirement is checked automatically. The open points below were found by reading the handoff notes, the register and the code; a requirement that is not listed can still have a gap nobody has written down.

## Look at these first

1. Salary structures cannot be created or given to employees on any screen, and hiring on the web records no salary. (FR-HRM-PAY-04; build session S1.86 (being built))
2. Pay components can only be created and changed through the programming interface; the web has no screen for it. (FR-HRM-PAY-02; build session S1.86 (being built))
3. Payroll inputs cannot be imported from a file, and there is no screen to type a one-off adjustment. (FR-HRM-PAY-07; build session S1.86 (being built))
4. Income tax runs on Pakistan values that no professional has checked and that have no worked examples. (FR-HRM-PAY-17; payroll and tax professional)
5. EOBI, social security and company fund rates are unchecked drafts, and some cells are empty. (FR-HRM-PAY-20; payroll and tax professional)
6. No real bank payment file layout is loaded; only a neutral example ships. (FR-HRM-PAY-23; customer's bank)
7. No official return layout is shipped (and Excel returns cannot be produced), so statutory returns are filed outside the product. (FR-HRM-CPL-02; payroll and tax professional)
8. No outside penetration test or mobile security review has been done, and known security items are accepted. (NFR-05; outside security tester)
9. Sign-in attempts are not limited per network address by the product; the web server in front must do it. (FR-HRM-MSEC-08; hosting)
10. An administrator can unmask personal fields for themselves, and an auditor can open some files that field rules should hide. (FR-KRN-IAM-13; build session)
11. There is no screen to claim overtime or ask for it in advance. (FR-HRM-ATT-12; build session)
12. There is no screen for an approver to waive a lateness deduction. (FR-HRM-ATT-13; build session)
13. The web has no screen that shows a day's attendance result and why. (FR-HRM-ATT-10; build session)
14. There are no timesheets for project, client or task time. (FR-HRM-ATT-22; product owner (build it, or rule it out))
15. A company cannot set home page widgets, quick links, welcome text or language default per role (only one company-wide default language exists). (FR-HRM-SSP-06; product owner (build it, or rule it out))
16. Privacy tools (find, export, erase a person) have no screen. (FR-ADM-SEC-06; product owner)
17. Issuing and returning assets has no web screen for HR. (FR-HRM-AST-01; build session)
18. Most Urdu texts are machine-prepared and no native reviewer has signed them off. (NFR-13; Urdu reviewer)
19. The Android app has never been run and measured on a real low-end phone. (FR-HRM-MOB-01; product owner)

## Not built (20)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-HRM-ATT-22 (must) | There are no timesheets for project, client or task time. | product owner (build it, or rule it out) | docs/slices/S1.64 and S1.67 defer it to S1.75, but the S1.75 slice does not include it; no ruling found |
| FR-HRM-MOB-03 (must) | There is no iPhone app, so nothing is consistent across Android and iOS. | ruled out so far; product owner may bring it back | R-622; docs/slices/release-1.1-build-plan.md (iOS needs its own ruling) |
| FR-HRM-ROA-03 (must) | There is no iPhone release, so no parity check or list of platform differences. | ruled out so far; product owner may bring it back | R-622 (iOS out) |
| FR-HRM-SSP-06 (must) | A company cannot set home page widgets, quick links, welcome text or language default per role (only one company-wide default language exists). | product owner (build it, or rule it out) | docs/slices/S1.26-self-service-web.md; web/apps/web/src/modules/home-widgets.ts comment; R-912 |
| FR-HRM-TFA-60 (must) | There is no AI assistant, so no task data can reach one. Nothing to build; the rule applies when an assistant is ever added. | nobody now | docs/slices/S1.67-field-tasks.md (TFA-60 met by exposing no task data to any AI) |
| FR-HRM-WFP-03 (must) | No skills inventory or matching of people to open roles. | ruled out so far; product owner may bring it back | R-1476; R-1610 |
| FR-HRM-ATT-08 (should) | Employees cannot ask to swap or change a shift. | product owner (build it, or rule it out) | docs/slices/S1.28-shifts-rosters-holidays-ramzan.md puts shift swaps in 1.1; no later slice picked it up; no ruling found that drops it |
| FR-HRM-ATT-50 (should) | Positions are never turned into street addresses. | product owner (build it, or rule it out) | docs/handoff/2026-12-14-S1.64b.md and S1.64c.md (not built: reverse geocoding); R-802 covers only address search |
| FR-HRM-LND-08 (should) | No connector to learning platforms, no single sign-on or completion sync. | ruled out so far; product owner may bring it back | R-1477 |
| FR-HRM-MOB-09 (should) | No assistant exists in the app. | product owner (build it, or rule it out) | docs/slices/S1.65-mobile-app-shell.md (MOB-09 assistant Later); no register ruling found |
| FR-HRM-MOB-21 (should) | Single sign-on with a company identity provider does not exist. | product owner (build it, or rule it out) | docs/slices/S1.65 (SSO, S1.74); R-1250 (S1.74 built API sign-in instead; SSO is later) |
| FR-HRM-MOB-83 (should) | Expense claims and loan requests cannot be made from the phone (they can only be viewed). | ruled out so far; product owner may bring it back | R-1217, R-1222; R-1990 does not name it, so whether it came back needs confirming |
| FR-HRM-MSEC-07 (should) | No signature, tamper or attestation check of the app; the server does not refuse unknown builds. | product owner (build it, or rule it out) | R-860 (no attestation service, MSEC-07 later) |
| FR-HRM-ONB-11 (should) | Accounts in e-mail, directory or ticketing systems are not created or disabled automatically. | ruled out so far; product owner may bring it back | R-1279 (product owner: out of the old 1.1); R-1990 does not name it |
| FR-HRM-PRF-10 (should) | No government confidential report routing. | ruled out so far; product owner may bring it back | R-1475; R-1610 (product owner left it out; no later ruling brings it back) |
| FR-HRM-REC-13 (should) | No government hiring scoring, quotas or shortlists. | ruled out so far; product owner may bring it back | R-1311 |
| FR-HRM-SSP-05 (should) | There is no WhatsApp self-service. | product owner (build it, or rule it out) | docs/slices/S1.26, S1.65 and S1.71 leave it out; no ruling found that removes it from the release |
| FR-KRN-QAS-02 (should) | The monthly tie-out report is not started. | product owner (build it, or rule it out) | CR-202; docs/slices/S1.83b-payroll-fixes.md (it is slice S1.83c) |
| FR-HRM-ERL-04 (could) | No union membership or collective agreement records. | ruled out so far; product owner may bring it back | R-1308 |
| FR-HRM-WSP-34 (could) | No AI summaries of changes. | product owner (build it, or rule it out) | docs/slices/S1.69-workspaces-and-executive-dashboard.md (Could, not built) |

## Being built (open pull requests) (13)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-ADM-LOC-06 (must) | In the open pull request: preview in another language and direction. | build session | PR #416; docs/slices/S1.74d-moved-kernel-items.md |
| FR-ADM-NAV-01 (must) | In the open pull request: search (Ctrl+K). | build session | PR #416; docs/slices/S1.74d-moved-kernel-items.md |
| FR-ADM-NAV-04 (must) | In the open pull request: what a new version changes, before activation (settings still apply at once, R-2082). | build session | PR #416; docs/slices/S1.74d-moved-kernel-items.md |
| FR-ADM-NAV-06 (must) | In the open pull request: "what uses this" panel. | build session | PR #416; docs/slices/S1.74d-moved-kernel-items.md |
| FR-ADM-NAV-07 (must) | In the open pull request: change summary shown and stored. | build session | PR #416; docs/slices/S1.74d-moved-kernel-items.md |
| FR-ADM-SET-05 (must) | In the open pull request: settings compare and copy. | build session | PR #416; docs/slices/S1.74d-moved-kernel-items.md |
| FR-ADM-SET-09 (must) | In the open pull request: settings file export and import. | build session | PR #416; docs/slices/S1.74d-moved-kernel-items.md |
| FR-ADM-UXA-06 (must) | In the open pull request: tablet and phone layouts. | build session | PR #416; docs/slices/S1.74d-moved-kernel-items.md |
| FR-ADM-UXA-07 (must) | In the open pull request: help page and first tour, English and Urdu only (R-2084). | build session | PR #416; docs/slices/S1.74d-moved-kernel-items.md |
| FR-HRM-PAY-41 (must) | Server part is in an open pull request (review says do not merge yet, PR #402); the screens are a later part. | build session | PR #392; CR-201 |
| FR-HRM-PAY-42 (must) | Server part is in an open pull request (review says do not merge yet, PR #402); the screens are a later part. | build session | PR #392; CR-201 |
| FR-HRM-TRL-01 (must) | The server rules are built and tested; the phone that actually records is in open PR #419. | build session | PR #419 |
| FR-HRM-TRL-04 (must) | The web screens are built and tested; recording by the phone's visible service is in open PR #419. | build session | PR #419 |

## Partly built (142)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-ADM-DAT-09 (must) | Exporting all of a company's data has no screen, and attached files are not included. | build session | docs/handoff/2026-12-22-S1.74b2-DAT-09.md |
| FR-ADM-INT-03 (must) | The connector manager works behind the scenes only; its screen is not merged. | build session | docs/slices/S1.74d-moved-kernel-items.md; open PR #416 |
| FR-ADM-INT-05 (must) | The server part works. The manager screen is not built yet (part d4, not in an open pull request). | build session | R-2202 |
| FR-ADM-LOC-03 (must) | Currencies, rates and the rate gap report have no screen yet (not merged), and rates arrive only by hand or file. | build session | R-2081; open PR #416 |
| FR-ADM-LOC-05 (must) | Address and name formats cannot be set per company. | build session | code check: only loc.number.*, loc.date.style, loc.week.first_day settings |
| FR-ADM-NAV-05 (must) | The banner and the confirm-before-saving step are built (web/apps/web/src/shell/EnvironmentBanner.tsx) but no test checks either. | build session | Found by reading the tests |
| FR-ADM-OPS-05 (must) | The system health page shows no slow-query summary. | build session | docs/slices/S1.16-import-export-and-operations.md Q11 |
| FR-ADM-OPS-10 (must) | Scheduled reports have no screen. | build session | docs/handoff/2026-12-22-S1.74b2-OPS-10.md |
| FR-ADM-ORG-04 (must) | A customer cannot add its own kinds of organisation hierarchy. | build session | docs/slices/S1.14-organization-screens.md Q7 |
| FR-ADM-ORG-05 (must) | Years and periods can be created, opened and closed through the server only. No screen, no changing of period dates, no open/close per module and no closing checklist. | build session | R-1705; found by reading the code |
| FR-ADM-PKG-02 (must) | Pack conflicts cannot be resolved item by item on screen. | build session | docs/slices/S1.74d-moved-kernel-items.md d3 |
| FR-ADM-PLT-06 (must) | The vendor console has no screen for the pack catalogue. | build session | docs/handoff/2026-12-19-S1.74b1.md; S1.74d d3 |
| FR-ADM-PLT-08 (must) | The vendor console has no screen for capacity and health. | build session | docs/handoff/2026-12-19-S1.74b1.md; S1.74d d3 |
| FR-ADM-PLT-11 (must) | A customer cannot be offboarded or deleted from the product. | build session | CR-073 S1.17a/b; docs/slices/S1.17-vendor-platform-console.md |
| FR-ADM-PLT-12 (must) | The on-premises console has no diagnostics or licence upload screen and cannot apply an update bundle. | build session | R-679; S1.74d d3 |
| FR-ADM-ROL-05 (must) | The 'can this user do this, and why' viewer has no screen. | build session | docs/handoff/2026-12-15-S1.74a1.md; no web screen found in web/apps/web/src |
| FR-ADM-ROL-08 (must) | Separation-of-duties rules cannot be written for combinations of roles. | build session | R-847 |
| FR-ADM-SEC-01 (must) | The security dashboard has no screen. | build session | docs/handoff/2026-12-15-S1.74a1.md; no web screen found in web/apps/web/src |
| FR-ADM-SEC-03 (must) | Security alert rules have no screen. | build session | docs/handoff/2026-12-15-S1.74a1.md; no web screen found in web/apps/web/src |
| FR-ADM-SEC-04 (must) | The encryption keys page and key rotation button do not exist on screen. | build session | docs/slices/S1.74d-moved-kernel-items.md d3; no web screen found in web/apps/web/src |
| FR-ADM-SEC-05 (must) | Administrators cannot mark fields as sensitive on any screen. | build session | docs/handoff/2026-12-15-S1.74a1.md; no web screen found in web/apps/web/src |
| FR-ADM-SEC-06 (must) | Privacy tools (find, export, erase a person) have no screen. | product owner | R-537; go-live item 9 |
| FR-ADM-USR-10 (must) | There is no self-service screen for time zone, calendar, notification preferences or signed-in sessions. | build session | S1.12 slice (moved to S1.26); code check: no such web page |
| FR-ADM-UXA-01 (must) | Right-to-left, contrast, screen-reader checks and keyboard use of lists are tested on most screens; keyboard use of every designer is not. | build session | Found by reading the tests |
| FR-HRM-API-10 (must) | Audit entries carry a correlation id, but no test follows one phone request to its server audit entry, and the phone request receipt does not keep that id. | build session | Found by reading the code (itg.client_actions) |
| FR-HRM-AST-01 (must) | Issuing and returning assets has no web screen for HR. | build session | R-1745; no web screen found in web/apps/web/src for /api/hrm/assets |
| FR-HRM-AST-02 (must) | Unreturned company assets are in clearance, but HR has no web screen to record them in the asset register. | build session | R-1561; no web screen found in web/apps/web/src for /api/hrm/assets |
| FR-HRM-AST-05 (must) | The asset import template and link repair have no screen. | build session | R-1563; R-1564 |
| FR-HRM-ATT-01 (must) | Attendance cannot be captured with a selfie photo. | build session | CR-088 Q2; R-884; AttendanceCaptureService.cs |
| FR-HRM-ATT-10 (must) | The web has no screen that shows a day's attendance result and why. | build session | code check: web/apps/web/src/modules/hrm.ts has no component for menu id attendance; no web call to attendance-days |
| FR-HRM-ATT-12 (must) | There is no screen to claim overtime or ask for it in advance. | build session | R-316; no web screen found in web/apps/web/src for overtime claim and requests |
| FR-HRM-ATT-13 (must) | There is no screen for an approver to waive a lateness deduction. | build session | R-316; no web screen found in web/apps/web/src for penalty waiver |
| FR-HRM-ATT-24 (must) | A site has no list of its own authorised administrators; who may manage sites is decided by role. | build session | R-797 |
| FR-HRM-ATT-31 (must) | The map editor cannot search for an address because no address service is connected. | product owner | R-802 |
| FR-HRM-ATT-41 (must) | The general "which policy applies and why" view is tested with other policy types, never with the location policy and its mode. | build session | R-800 |
| FR-HRM-ATT-43 (must) | If a company switches location on before publishing its notice, the phone takes a position before the person has seen any notice. | build session | R-1805; go-live-checklist-1.md |
| FR-HRM-ATT-45 (must) | Check-in, check-out and break start/end exist; a company cannot add further event types of its own. | build session | found by reading the code (AttendanceContracts.cs has a fixed list) |
| FR-HRM-ATT-55 (must) | Location exceptions cannot be resolved automatically, and the 'wrong work location' type does not exist. | build session | R-884 |
| FR-HRM-ATT-58 (must) | Late approvals escalate and are never auto-approved, but no reminder is sent to the approver before that. | build session | found by reading the code (workflow engine has no approval reminder) |
| FR-HRM-ATT-70 (must) | No evidence photo is taken or shown for a punch. | build session | R-884 |
| FR-HRM-ATT-75 (must) | The attendance map is not available on the phone. | build session | R-1582; R-1576 |
| FR-HRM-CMP-01 (must) | Salary bands and the compa-ratio report have no screen. | build session | no web screen found in web/apps/web/src for /comp/bands and /comp/band-report |
| FR-HRM-CMP-04 (must) | Provident fund loans and moving a fund account between group companies are not built. | build session | R-467; docs/registers/todo-stubs.md |
| FR-HRM-EMP-01 (must) | Employee records have no section for skills. | build session | R-1476; employee-sections.tsx qualification kinds |
| FR-HRM-EMP-19 (must) | An employee can request their data only through the programming interface; there is no screen. | build session | docs/slices/S1.73-items.md; no web screen found in web/apps/web/src for me/data-export |
| FR-HRM-EXP-02 (must) | Receipts are not read automatically to fill in amounts, and claims cannot be made from the phone. | build session | R-183; R-1217; code check: no OCR |
| FR-HRM-MOB-01 (must) | The Android app has never been run and measured on a real low-end phone. | product owner | R-814; go-live-checklist-1.md |
| FR-HRM-MOB-02 (must) | Tests show the server refuses what it should, but no automated check shows the app holds no business rule of its own. | build session | found by reading the code and tests |
| FR-HRM-MOB-06 (must) | Publishing through a store, private channel or device management, and signing the package, is still to be done by the product owner. | product owner (Google Play account, signing key) | docs/runbooks/mobile-release.md; R-622 |
| FR-HRM-MOB-101 (must) | Requests and helpdesk tickets cannot carry attachments from the phone. | build session | R-1665 |
| FR-HRM-MOB-12 (must) | The phone uses the same permission engine, but no test signs one person with several roles in on web and phone and compares what they may do. | build session | found by reading the tests |
| FR-HRM-MOB-141 (must) | The phone directory has no organisation chart or manager line. | build session | R-1665 |
| FR-HRM-MOB-29 (must) | Detecting impossible travel is not built. | build session | R-643 |
| FR-HRM-MOB-30 (must) | The phone home screen lacks several listed cards (shift, holidays, tasks, announcements) and cannot be configured. | build session | R-2203; R-2232; mobile/apps/app/src/shell/widgets.ts |
| FR-HRM-MOB-62 (must) | Employees cannot ask to change their own bank account. | build session | R-372; ChangeKinds in SelfService |
| FR-HRM-MSEC-01 (must) | Certificate pinning, meant to be a company option, is not built; the product owner ruled on 2026-12-26 that Release 1 ships without it. | ruled out so far; product owner may bring it back | R-855; R-2313 (#420) |
| FR-HRM-MSEC-04 (must) | Registration, trust, revoke, remote sign-out and wipe are tested. No test lets a phone session run past its own time limit. | build session | Found by reading the tests (no test uses iam.mobile.session_*) |
| FR-HRM-MSEC-08 (must) | Sign-in attempts are not limited per network address by the product; the web server in front must do it. | hosting | R-1801; R-574; go-live-checklist-1.md |
| FR-HRM-MSEC-14 (must) | Most phone policies are per company only, not per role or legal entity; the screenshot rule cannot be changed. Open PR #420 adds per-role lock and session times. | build session | R-635; R-861; PR #420 |
| FR-HRM-MSEC-17 (must) | Android (Gradle) libraries are checked for licence but not for known weaknesses on main. Open PR #420 adds that check. | build session | R-1804; PR #420 |
| FR-HRM-MSEC-18 (must) | Purposes, retention, notice and access logging are built. The purpose register is one per customer, not separate per country. | build session | R-977 |
| FR-HRM-MUX-03 (must) | Shortcuts from home are tested for check-in, leave and approvals; no test opens a task from home or counts the two taps to approve an item. | build session | Found by reading the test |
| FR-HRM-MUX-06 (must) | Three themes and contrast are checked. No test checks button touch size, larger text or one-handed use. | build session | Found by reading the tests |
| FR-HRM-MUX-07 (must) | Arabic and Hijri dates are not in the app. | product owner | R-921; D-42 |
| FR-HRM-MUX-12 (must) | The settings screen has language, security, devices, privacy text and sign-out, but the per-type alert switches never appear (server does not offer them) and the help link shows only if the company policy carries one, which the server does not send yet. | build session | R-912; found by reading the code |
| FR-HRM-NTF-01 (must) | SMS and WhatsApp messages cannot be sent. | product owner | CR-009; R-858; R-934 |
| FR-HRM-NTF-02 (must) | There are no attendance reminders and no 'attendance accepted or failed' notices. | build session | code check: jobs.json and notification-events.json |
| FR-HRM-NTF-04 (must) | A person can only choose e-mail and quiet hours. Phone push alerts cannot be switched per group (the server rejects it, so the app's switches never appear), push ignores quiet hours, and the web has no preferences screen. | build session | Found by reading the code: NotificationContracts.cs (channels = in-app, e-mail), runtime.ts pushTypes; R-717 |
| FR-HRM-PAY-02 (must) | Pay components can only be created and changed through the programming interface; the web has no screen for it. | build session S1.86 (being built) | R-285; CR-087 k; web menu.json; R-2396; S1.86 |
| FR-HRM-PAY-03 (must) | The ways of calculating a component (fixed, percentage, formula, table) work, but there is no screen to set them up. | build session S1.86 (being built) | R-285; CR-087 k; web menu.json; R-2396; S1.86 |
| FR-HRM-PAY-04 (must) | Salary structures cannot be created or given to employees on any screen, and hiring on the web records no salary. | build session S1.86 (being built) | R-285; CR-087 k; no web screen found in web/apps/web/src (employee hire and profile); R-2396; S1.86 |
| FR-HRM-PAY-06 (must) | A salary cannot be revised for one employee on screen (only increment cycles and the programming interface). | build session S1.86 (being built) | R-285; CR-087 k; R-2396; S1.86 |
| FR-HRM-PAY-07 (must) | Payroll inputs cannot be imported from a file, and there is no screen to type a one-off adjustment. | build session S1.86 (being built) | R-174; review S1.35a finding 13; imports.json has no pay inputs; no web screen found in web/apps/web/src for /pay-inputs; R-2396; S1.86 |
| FR-HRM-PAY-28 (must) | Payslips are e-mailed only as a link to sign in, not as a password-protected PDF attachment. | build session | R-381 |
| FR-HRM-PAY-37 (must) | An employee paid in another currency whose pay counts for tax or contributions cannot be calculated; the run marks them incomplete. | payroll and tax professional | R-2057; R-2066; docs/handoff/2026-12-25-S1.75b.md |
| FR-HRM-PAY-39 (must) | Pay records are kept, restricted and audited. There is no archiving and no legal keeping period taken from the country pack. | build session | R-1340 |
| FR-HRM-POL-05 (must) | The date on which a pack update takes effect cannot be chosen. | build session | R-962; docs/slices/S1.73-items.md |
| FR-HRM-PRV-05 (must) | No alert is raised for unusual viewing of location evidence. | build session | code check: SecurityAlertKinds has no such kind |
| FR-HRM-PRV-10 (must) | Requests from people about their data have no screen for HR. | build session | R-537 |
| FR-HRM-PRV-12 (must) | The database stays in the customer's region. Files and backups go to one store per installation and nothing checks their region. | build session | R-575 (open, product owner) |
| FR-HRM-REC-02 (must) | Jobs are offered to job boards only as a file feed; there are no job board connectors. | build session | docs/handoff/2026-12-15-S1.66d.md; R-1650 |
| FR-HRM-REC-10 (must) | Offers have no PDF and no recognised e-signature; the candidate accepts with a code, and negotiation is just a new version. | build session | R-1172; R-1170; R-1174 |
| FR-HRM-RPT-03 (must) | Only the six HR reports can be copied and saved; other reports cannot, and there is no report builder. | build session | R-1581; R-1570 |
| FR-HRM-RPT-07 (must) | The mobile administrator reports do not show app adoption by company. | build session | R-1582 |
| FR-HRM-RPT-08 (must) | Next week availability and comparisons against targets are not offered. | build session | R-1574 |
| FR-HRM-SSP-01 (must) | On the web an employee cannot see their own attendance history or the organisation chart. | build session | code check: web menu and baseline-roles.json (employee) |
| FR-HRM-SSP-02 (must) | The manager's team dashboard does not show birthdays, although the product owner ruled they should be shown. | build session | R-378; R-397 |
| FR-HRM-SSP-08 (must) | Hijri dates are not shown on the portal and Arabic is not available. | build session | R-379; docs/slices/S1.26-self-service-web.md Q4 |
| FR-HRM-SSP-10 (must) | Most self-service functions can be switched on or off for the web only, not separately for the phone. | build session | R-396; hrm.ssp.function.*.web settings only |
| FR-HRM-SSP-11 (must) | Home cards follow the person's rights, but a company cannot configure them per role on web or phone. | build session | R-912, R-2232 |
| FR-HRM-TFA-02 (must) | Assigning to a whole department is built but no test checks it (one, several and team are tested). | build session | found by reading the code (TaskService.Assignment.cs) |
| FR-HRM-TFA-03 (must) | There is no "business activity" field, and no test sets start date, expected duration, project, department or location on a task. | build session | found by reading docs/data-design/hrm-tasks.yaml and the tests |
| FR-HRM-TFA-13 (must) | Assignees are told when a task is assigned; reviewers are not. | build session | found by reading TaskNotices.cs |
| FR-HRM-TFA-65 (must) | The server accepts custom fields on tasks, but no test saves one and the task screens do not show them. | build session | found by reading task-form.tsx and TaskService.Drafts.cs |
| FR-HRM-WSP-01 (must) | A manager's team view shows no remote-work status. | build session | R-894 |
| FR-HRM-WSP-05 (must) | Managers are told of a new approval and of escalation, but get no reminder while an approval is still waiting. | build session | found by reading the code (workflow engine has no approval reminder) |
| FR-HRM-WSP-06 (must) | The approvals inbox cannot be filtered by the department of the person asking. | product owner | R-892 |
| FR-HRM-WSP-09 (must) | The team dashboard does not show task status or overdue tasks. | build session | R-903; R-1137; TeamDayService.cs |
| FR-HRM-WSP-19 (must) | Task reports and map respect the location permission, but the HR workspace has no task and field activity summary. | build session | R-903 |
| FR-HRM-WSP-20 (must) | The only verification step is a "proof attached or missing" label; HR is not required to verify anything before approving. | build session | R-900 |
| FR-KRN-CFG-01 (must) | Packs cannot carry some kinds of content, such as identity number types and numbering defaults. | build session | R-261; R-371 |
| FR-KRN-DOC-05 (must) | Documents cannot be produced as Word files. | build session | docs/slices/S1.11-jobs-notifications-documents.md Q19 |
| FR-KRN-ENT-08 (must) | A new licence file cannot be uploaded from a screen. | build session | docs/slices/S1.74d-moved-kernel-items.md d3; admin/licence.tsx |
| FR-KRN-IAM-02 (must) | SMS codes and hardware security keys are not available as a second sign-in step. | product owner | CR-009 |
| FR-KRN-IAM-13 (must) | An administrator can unmask personal fields for themselves, and an auditor can open some files that field rules should hide. | build session | R-2140; R-2002 |
| FR-KRN-IAM-15 (must) | Separation of duties is checked when roles are given and on approvals, not on other actions. | build session | R-847 |
| FR-KRN-INT-03 (must) | Imports accept CSV and Excel only, not XML or JSON files. | build session | CR-072; docs/slices/S1.16-import-export-and-operations.md |
| FR-KRN-INT-05 (must) | No connectors exist for banks, tax portals, e-invoicing or SMS. | product owner | R-2077; R-1650 |
| FR-KRN-LOC-01 (must) | Arabic, named for launch, is not available. | product owner | D-42; docs/handoff/2026-12-07-S1.19c.md |
| FR-KRN-LOC-02 (must) | A user can choose language and theme but not time zone, date format or calendar. | build session | code check: web/apps/web/src/shell/TopBar.tsx; R-379 |
| FR-KRN-LOC-04 (must) | Currencies and exchange rates have no screen on this branch and no automatic rate feed. | build session | R-1708; docs/handoff/2026-12-22-S1.74c.md; PR #416 |
| FR-KRN-MET-02 (must) | Custom fields do not appear in the standard reports. | build session | code check: HR report views and rows carry no custom fields |
| FR-KRN-MET-10 (must) | Customer-defined record types exist only through the programming interface, and privacy tools do not search them. | build session | docs/handoff/2026-12-22-S1.74c.md; R-1718 |
| FR-KRN-MET-30 (must) | Only field tasks have an adjustable status model, and it has no screen. | build session | R-1717 |
| FR-KRN-NTF-01 (must) | SMS and WhatsApp channels do not exist. | product owner | CR-009; docs/slices/S1.11-jobs-notifications-documents.md; code check |
| FR-KRN-NTF-04 (must) | Users have no screen to choose notification preferences or quiet hours. | build session | no web screen found in web/apps/web/src for /api/ntf/centre/preferences |
| FR-KRN-ORG-05 (must) | Fiscal calendars and periods have no screen. | build session | docs/handoff/2026-12-22-S1.74c.md (API only) |
| FR-KRN-ORG-07 (must) | Ownership links between companies have no screen. | build session | docs/handoff/2026-12-22-S1.74c.md (API only) |
| FR-KRN-TEN-01 (must) | The customer registry lists 'offboarding' and 'deleted' states, but no action puts a customer into them. | build session | CR-073; docs/handoff/2026-12-01-S1.17b.md |
| FR-KRN-WFL-11 (must) | Automatic approval steps cannot set a field, create a document or run a job. | build session | R-1716 |
| FR-KRN-WFL-12 (must) | The route simulator has no screen. | build session | docs/handoff/2026-12-22-S1.74c.md; no web screen found in web/apps/web/src |
| NFR-01 (must) | At 50,000 employees some screens take longer than the 2-second target. | product owner | R-573; R-1399 to R-1409 (CR-177) |
| NFR-05 (must) | No outside penetration test or mobile security review has been done, and known security items are accepted. | outside security tester | R-203; R-1870; R-1804; R-590 |
| NFR-09 (must) | While one customer runs a large payroll, a neighbour on the same machine slows about twice, above the 1.5 times target. | hosting | R-528 |
| NFR-17 (must) | Losing no more than 15 minutes of data depends on the hosting setup, not on the product. | hosting | R-542; go-live item 14 |
| FR-HRM-API-11 (should) | Versioning and deprecation rules exist. There is no published interface description, examples or error list for partners. | build session | Found by reading the code and docs/runbooks/api-versioning.md |
| FR-HRM-AST-03 (should) | Booking lockers, desks, parking and similar has no web screen. | build session | no web screen found in web/apps/web/src for /api/hrm/assets |
| FR-HRM-AST-04 (should) | Uniform and consumable issuing has no web screen. | build session | no web screen found in web/apps/web/src for /api/hrm/assets |
| FR-HRM-AST-06 (should) | Employees see their assets on the phone but not on the web. | build session | R-1745; R-1758; no web screen found in web/apps/web/src |
| FR-HRM-ATT-61 (should) | Reviewers cannot approve attendance exceptions in bulk or filter them by location or team on screen. | build session | web/apps/web/src/modules/hrm/exceptions.tsx; workflow.json bulk_approval |
| FR-HRM-MOB-110 (should) | Employees cannot refer a candidate. | build session | R-1326 |
| FR-HRM-MOB-120 (should) | Course materials and certificate files cannot be opened on the phone. | build session | R-1492 |
| FR-HRM-MOB-130 (should) | Giving and receiving feedback and development plans are not on the phone. | build session | R-1495 |
| FR-HRM-MOB-32 (should) | The phone could follow a company order, but companies cannot set one and users cannot reorder. | build session | R-912, R-2232 |
| FR-HRM-NTF-10 (should) | Attendance reminders cannot be scheduled. | build session | code check: jobs.json has no attendance reminder |
| FR-HRM-NTF-12 (should) | Limits and no-duplicates are built. Digests (one summary message instead of many) are not. | build session | docs/slices/S1.11-jobs-notifications-documents.md (digests not built) |
| FR-HRM-OFF-15 (should) | The phone's store can cut down to a limit, but the server sends no limit and the app applies none; nothing can be set per role. | build session | R-726; found by reading the code (runtime.ts builds the synchroniser without a limit) |
| FR-HRM-POL-01 (should) | A customer cannot define new policy types of their own. | build session | R-952 |
| FR-HRM-REC-08 (should) | Assessment results can be uploaded but no assessment service can be connected. | build session | CLAUDE.md S1.66b; code check: no assessment connector |
| FR-HRM-TFA-10 (should) | No warning about shift hours; the server warnings for leave, rest days and workload have no server test (the only test uses a pretend server answer). | build session | found by reading TaskService.Assignment.cs |
| FR-HRM-TFA-20 (should) | The number of rework rounds is tested; moving the review to the next reviewer after the limit is built but not tested. | build session | found by reading TaskService.Work.cs (rework_limit) |
| FR-HRM-PRV-14 (could) | The document is built from the purpose register, but no server test checks that the register's rows appear in it. | build session | Found by reading the tests |

## Built without a test (1)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-HRM-MSEC-11 (should) | No test checks it, and there is no company policy to change the rule. | build session | R-861 |

## Waits for data or a check from outside (18)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-HRM-ATT-03 (must) | The ZKTeco biometric device connection has never been tried on a real device. | build session | R-278 |
| FR-HRM-CPL-01 (must) | The calendar ships with no statutory deadlines; someone must enter or supply them. | payroll and tax professional | S1.46a handoff; R-191 |
| FR-HRM-CPL-02 (must) | No official return layout is shipped (and Excel returns cannot be produced), so statutory returns are filed outside the product. | payroll and tax professional | R-560; R-565; go-live item 5 |
| FR-HRM-CPL-04 (must) | Country packs contain no official statutory form layouts yet. | payroll and tax professional | R-560; R-191 |
| FR-HRM-CPL-05 (must) | Tax certificates are not in any official format until a validated layout is supplied. | payroll and tax professional | R-560; R-562 |
| FR-HRM-PAY-11 (must) | The missing tax number warning stays off until someone names which identity number counts as the tax number. | payroll and tax professional | R-245 |
| FR-HRM-PAY-17 (must) | Income tax runs on Pakistan values that no professional has checked and that have no worked examples. | payroll and tax professional | R-460; go-live checklist 1.0, item 2 |
| FR-HRM-PAY-18 (must) | Tax treatment of bonuses, arrears and other one-off payments rests on unchecked values. | payroll and tax professional | R-460; go-live checklist 1.0, item 2 |
| FR-HRM-PAY-20 (must) | EOBI, social security and company fund rates are unchecked drafts, and some cells are empty. | payroll and tax professional | R-460; R-474; R-239 |
| FR-HRM-PAY-23 (must) | No real bank payment file layout is loaded; only a neutral example ships. | customer's bank | R-177; R-178; go-live item 4 |
| FR-HRM-PAY-25 (must) | Reading the bank's paid or failed reply has never been set up or tried against a real bank. | customer's bank | R-178; go-live item 4 |
| FR-HRM-PAY-26 (must) | Final settlement refuses to complete until gratuity, notice and leave rules are entered and checked, and it does not pay out the provident fund by itself. | payroll and tax professional | R-185; R-239; R-467 |
| FR-HRM-PRV-04 (must) | No retention periods come with the country pack, so nothing is deleted until the customer enters them on legal advice. | lawyer | R-203; AS-4; go-live item 18 |
| FR-KRN-DOC-07 (must) | There is no e-signature service connected to sign documents. | product owner | R-1719 |
| FR-KRN-DOC-09 (must) | The print queue has no screen and no print program ships to drive real printers. | build session | R-1719; docs/handoff/2026-12-22-S1.74c.md |
| NFR-13 (must) | Most Urdu texts are machine-prepared and no native reviewer has signed them off. | Urdu reviewer | R-062; go-live item 3 |
| FR-HRM-LON-06 (should) | Loan facts for tax on low-interest loans can be read, but no tax is worked out. | payroll and tax professional | R-2054; docs/slices/S1.75d-moved-payroll-items.md |
| FR-HRM-MOB-10 (should) | The app can show a company's logo and colours, but the server sends none and no logo is drawn. | build session | R-912; R-921; MobilePolicy record |

## Only a person can do it (5)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-HRM-MOB-05 (must) | Someone (product owner or tester) must measure the app on a real low-end phone and confirm the supported Android versions; only emulator start times and size limits exist. | tester with a real low-end phone | R-814; docs/performance/S1.65-mobile.md; docs/runbooks/mobile-support.md |
| FR-HRM-MSEC-16 (must) | An outside tester must run the penetration test before release. The security review and the tester's brief are in open PR #420. | outside security tester | R-1781; PR #420 |
| FR-HRM-ROA-01 (must) | The release owner confirms at the end that every phone function has its server part on the released version. | product owner | docs/release/go-live-checklist-1.md |
| FR-HRM-ROA-04 (must) | The release owner must confirm no serious open defect or privacy finding; open PR #420 holds the latest mobile review. | product owner | docs/release/go-live-checklist-1.md; PR #420 |
| FR-HRM-MUX-13 (should) | The product owner must run the prototype test with real users, or decide in writing to go without it. | product owner | R-921; docs/release/go-live-checklist-1.md |
