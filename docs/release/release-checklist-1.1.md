# Release 1.1 checklist: mobile app items (started by slice S1.65c; other 1.1 slices add theirs)

Runbook: `docs/runbooks/mobile-release.md`. Every box is ticked by a named person with the date.

## Android app (S1.65)
- [ ] Version and `versionCode` raised in `mobile/apps/app/app.json`; release notes written for the owner.
- [ ] Required checks green on the release pull request: `build-and-test`, `web`, `tenant-isolation`, `mobile-checks`, `mobile-build`.
- [ ] Previous-version contract test green (`MobileContractTests`, ROA-02); the pinned client in `tests/Mobile/previous` replaced by this release's client layer afterwards.
- [ ] `docs/performance/S1.65-mobile.md` has the release package size, start time, memory and idle battery on the reference low-end phone, within the budgets of `mobile/budget.json`.
- [ ] Emulator workflow (`mobile-device-test.yml`) green on the lowest supported and the newest Android version: sign-in, lock, wipe, offline capture and sync, wrong-key database refusal.
- [ ] No open severity-1 or severity-2 defect and no open privacy or security review finding (ROA-04); the penetration test and mobile security review of S1.76 are done or ruled on.
- [ ] Prototype test MUX-13 run with real users, or the owner's written decision to proceed without it (`docs/runbooks/mobile-prototype-test.md`).
- [ ] Urdu review of the app's texts (`docs/glossary/ur.md` terms marked "to review" agreed by the native reviewer).
- [ ] Signing done outside the repository; no keystore or Firebase file committed (gitleaks and `pnpm gates` green).
- [ ] Firebase project file supplied for the real build only; push provider configured on the server (R-716) and relay for on-premises customers (R-728).
- [ ] Supported Android versions reviewed (`docs/runbooks/mobile-support.md`); device survey received or the placeholder floor (API 26) accepted in the release notes.
- [ ] Store listing and privacy answers entered by the owner; private package hosted with its SHA-256 published to customers' IT.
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
- [ ] `docs/security/release-1.1-mobile-review.md` signed; certificate pinning (R-1805) and per-company phone policies (R-1806) ruled on by the product owner.
- [ ] Outside penetration test done from `docs/security/release-1.1-pentest-brief.md`; every high and medium finding closed or ruled on in its fix list (R-1809, ROA-04).
- [ ] `Network__TrustedProxies` lists every proxy in front of the API hosts, checked by a wrong sign-in whose address in the sign-in log is the caller's and not the proxy's. Otherwise one attacker can stop everybody's sign-in for the rest of a minute (R-1801).
- [ ] The store's privacy answers entered from the table in `docs/runbooks/mobile-release.md` section 4 (R-1808).
- [ ] Device workflow `mobile-device-test.yml` green on the release commit, its report kept (it reads the app's files as root).

## Exit records and access requests (S1.71c, R-1754)
- [ ] The customer's counsel confirms whether an access request must include what HR wrote about a person's exit (note, reason, waiver) or an exit that waits for a decision. The person's data copy names these as withheld; if the law asks for them, HR hands them over outside the product until a change is ruled.
- [ ] HR knows that the workflow no longer tells an employee the outcome of a probation review (R-1751). Confirmed: HR drafts and issues the `confirmation` letter. Extended: the employee gets a notice with the new last day; the product ships no extension letter. Not confirmed: HR tells the person.
