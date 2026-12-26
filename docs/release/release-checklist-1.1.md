# Release 1.1 checklist: mobile app items (started by slice S1.65c; other 1.1 slices add theirs)

Runbook: `docs/runbooks/mobile-release.md`. Every box is ticked by a named person with the date.

## Android app (S1.65)
- [ ] Version and `versionCode` raised in `mobile/apps/app/app.json`; release notes written for the owner.
- [ ] Required checks green on the release pull request: `build-and-test`, `web`, `tenant-isolation`, `mobile-checks`, `mobile-build`.
- [ ] Previous-version contract test green (`MobileContractTests`, ROA-02); the pinned client in `tests/Mobile/previous` replaced by this release's client layer afterwards.
- [ ] `docs/performance/S1.65-mobile.md` has the release package size, start time, memory and idle battery on the reference low-end phone, within the budgets of `mobile/budget.json`.
- [ ] Emulator workflow (`mobile-device-test.yml`) green on the lowest supported and the newest Android version: sign-in, lock, wipe, offline capture and sync, wrong-key database refusal.
- [ ] No open severity-1 or severity-2 defect and no open privacy or security review finding (ROA-04). The mobile security review and the penetration test are part of Release 1 again (R-1990, which replaces R-1870 here): see "Security" below.
- [ ] **Owner: run on a real phone (R-1802; open since the re-check of 2026-12-24).** The change of person was tested without a phone, and every first sign-in now runs the whole erase with the phone's own file and database functions: if a step fails, nobody gets in. On at least one phone, better also the oldest supported Android version, with the release package:
  - first sign-in on a new installation: the app opens;
  - sign-out from the lock screen: the sign-in page appears and no alert of that person arrives afterwards;
  - person A records a punch without a connection, an administrator then ends A's sessions (or they run out), person B signs in: B sees nothing of A, and A's punch is not sent in B's name;
  - close the app while B is signing in, open it again: the erase finishes first, then B gets in;
  - the same, but person A signs in again instead of B: the punch is still there and is sent in A's name. (Signing out on the phone is different: it erases unsent work on purpose.)
  Record the phone, the Android version, the app version, the date and who tested.
- [ ] Prototype test MUX-13 run with real users, or the owner's written decision to proceed without it (`docs/runbooks/mobile-prototype-test.md`).
- [ ] Urdu review of the app's texts (`docs/glossary/ur.md` terms marked "to review" agreed by the native reviewer).
- [ ] Signing done outside the repository; no keystore or Firebase file committed (gitleaks and `pnpm gates` green).
- [ ] Firebase project file supplied for the real build only; push provider configured on the server (R-716) and relay for on-premises customers (R-728).
- [ ] Supported Android versions reviewed (`docs/runbooks/mobile-support.md`); device survey received or the placeholder floor (API 26) accepted in the release notes.
- [ ] Store listing entered by the owner, the privacy answers from the tables in section 4 of the runbook (location **is** collected, R-1808); private package hosted with its SHA-256 published to customers' IT.
- [ ] Minimum-version rollout plan agreed (section 6 of the runbook).
- [ ] The server's mobile policy carries branding, widget order and the help link if the owner wants them (R-912).

## Executive workspace (S1.69c)
- [ ] Each customer told that the executive dashboard hides groups of fewer than 5 people while `hrm.exec.min_group_size` is not set (the suggested floor, R-1393), and either keeps it or sets its own (2 at the least).
- [ ] The baseline role `executive` reviewed with the customer: scope all companies, no salary class, no map; narrowed to a region's units for regional managers, salary class or `hrm.location_map.executive` given only by the customer's choice (R-1390, R-1395, R-1396).
- [ ] The executive map stays off (`hrm.att.map_executive_enabled` off, `hrm.att.map_executive_level` aggregated) unless the customer's location privacy policy allows it, and the purpose setting reviewed (`hrm.att.evidence_purpose_required`).
- [ ] The executive load figures of `docs/performance/S1.69-executive.md` re-run on the release candidate (`Suite=Load`, `ExecutiveLoadTests`, 10,000 and 50,000 employees).

## Staff directory (S1.71a, R-1651)
- [ ] Release note to existing customers: the staff directory for all employees **arrives switched off**. HR switches it on (`hrm.directory.staff_enabled`); every employee then sees the colleagues of their own company with name, job title, unit, work telephone and work e-mail. A new customer starts with it on.
- [ ] Before switching it on, HR checks the work telephones and work e-mail addresses on file. HR records both; an address the employee last typed themself is not shown.

## Security (S1.76b)
- [ ] `docs/security/release-1.1-mobile-review.md` signed; its section 4 (ROA-04) has no line "not met".
- [x] Certificate pinning ruled on by the product owner on 2026-12-26: Release 1 ships without it, an accepted risk (R-2313).
- [ ] Outside penetration test done from `docs/security/release-1.1-pentest-brief.md`; every critical, high and medium finding closed or ruled on in writing (R-2316, ROA-04).
- [ ] **The caller's address reaches the product** (R-1801, R-2311, R-2320): every proxy on another machine is named in `ERP_TRUSTED_PROXIES`, and the outermost one writes `X-Forwarded-For` itself. Do both checks of "The proxy in front"
  (`docs/runbooks/release-and-install.md`): a wrong sign-in from outside shows the caller's address in the sign-in log, and the same with a made-up header does not show the made-up one.
- [x] R-2321 ruled on by the product owner on 2026-12-26: while an address is stopped, known phones and browsers still sign in.
- [ ] The store's privacy answers entered from the tables in `docs/runbooks/mobile-release.md` section 4 (R-1808).
- [ ] Device workflow `mobile-device-test.yml` green on the release commit, its report kept (it reads the app's files as root).
- [ ] The location notice is published before `hrm.att.location_enabled` is switched on (go-live checklist 1.0, item 23): without one the app takes no position and the server refuses the punch (R-1805).
- [ ] The six accepted advisories of OpenSSL inside the encrypted database end on 2027-03-31 (R-1804): the phone build fails after that day until the library is raised or the decision renewed.

## Exit records and access requests (S1.71c, R-1754)
- [ ] The customer's counsel confirms whether an access request must include what HR wrote about a person's exit (note, reason, waiver) or an exit that waits for a decision. The person's data copy names these as withheld; if the law asks for them, HR hands them over outside the product until a change is ruled.
- [ ] HR knows that the workflow no longer tells an employee the outcome of a probation review (R-1751). Confirmed: HR drafts and issues the `confirmation` letter. Extended: the employee gets a notice with the new last day; the product ships no extension letter. Not confirmed: HR tells the person.

## Known limits from the load test (S1.76c, CR-191)
- [ ] Customers with many employees are told: a job that changes very many records in one step (seen: comparing a pay run with the old system's figures, about 2.5 minutes for 10,000 employees) holds up the customer's other saves until it ends. Run it outside working hours. Nothing is lost; the fix is planned for Release 1.2 (R-1816).
- [ ] A masked test copy can be refused when a word of a person's name or of an account title is also an ordinary word elsewhere in the data (R-1815). The copy is then not made; no unmasked data leaves.

## Push alerts: SaaS and on-premises (product owner, 2026-12-24, R-1871)
- [ ] **SaaS:** the vendor's own Firebase projects (test and real) exist under the company's Google account with at least two named owners; the real project file is supplied to the release build and the server's Firebase service-account key is configured (`Push:Fcm:*`). The relay is not used.
- [ ] **On-premises (open until the first on-premises customer):** the vendor push relay is deployed, its per-minute and per-day limits are set (R-786), the on-call names are recorded (R-771), and the customer's installation is registered (`docs/runbooks/push-relay.md`). The customer never holds the vendor's Firebase key.
