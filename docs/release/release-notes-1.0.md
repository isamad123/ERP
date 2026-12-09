# Release 1.0 notes and handover

Release 1.0 of the ERP platform: the kernel and the HRMIS, web only, Pakistan first (D-41, D-48, D-49). Package and installation:
`docs/runbooks/release-and-install.md`. Before the first customer: `docs/release/go-live-checklist-1.0.md`.

## What is in 1.0
- **Platform (kernel):** one database per customer (D-02, D-47), control plane and provisioning, the vendor console (customers, entitlements,
  lifecycle, held requests), organisation, identity and access (roles, data scopes, field security, MFA, sessions, delegation, maker-checker), settings
  and feature flags, audit with a hash chain and control-plane anchors, numbering, English and Urdu (right to left) with per-customer wording, workflow
  with escalation (never auto-approve), notifications in the application and by e-mail, documents and templates with PDFs, jobs and events, entitlements
  and licence states, API keys, imports and exports, the posting stub with journal export files (no ledger, D-43), country packs (Pakistan 1.1.0).
- **HRMIS:** policies, people and employment records, positions and strength, documents, letters and policy publications, onboarding and offboarding
  checklists, separations and probation, attendance (web, QR, kiosk and biometric devices; rosters, holidays, seasonal timing; the attendance engine,
  requests, lateness and overtime, the period lock), leave, Pakistan payroll (engine, income tax, contributions, gratuity, off-cycle runs, retroactive
  differences, run stages and lock, payments and bank files, payslips, final settlement, loans and advances, expenses, journals, compensation, benefits,
  provident fund and liabilities, company funds), compliance calendar, registers, returns and certificates (mechanism only), self-service and manager
  portals, workspaces, standard reports and the HR dashboard, performance management and learning (D-49), privacy tools and retention.
- **Release work of S1.53:** privacy tools (S1.53a); this security review (`docs/security/release-1.0-review.md`), the restore drill
  (`docs/security/release-1.0-restore-drill.md`), the signed and reproducible release package with an install test, connector circuit breakers, the API
  version rule (`docs/runbooks/api-versioning.md`).

## Known limits of 1.0 (what is 1.1 or later)
- **Release 1.1 (D-48):** the Android self-service app, offline sync, push and SMS, geo-attendance (ATT-23 onward and ATT-04, -05, -08, -22), field
  tasks, recruitment, employee relations, asset custody, the remaining Should-have items, FR-HRM-PAY-35 (parallel-run tool), canary and batch fleet
  migration, point-in-time restore and moving a customer between servers, cross-region recovery.
- **Mechanism only until a professional's validated data arrives:** statutory returns and tax certificates (R-560, R-191), retention periods (AS-4),
  official bank layouts (R-177, R-178). No statutory value is in code; the Pakistan values in the pack were accepted for the build only (R-460).
- **Measured limits** (load report): at 50,000 employees on one shared machine the HR dashboard (4.1 s), payroll variance (5.6 s), attendance dashboard
  (2.3 s) and the unpaged results answer (10.4 s) are above the 2-second target (R-571, R-573); the neighbour customer slows 1.8 to 2.2 times during a
  large payroll on a shared machine (R-528). The production topology is measured again before a large customer.
- **Recovery point:** 15 minutes only with the hosting's WAL archiving (R-542).
- **Sign-in throttling by address** is the reverse proxy's job in 1.0 (R-574).
- **Privacy:** no screen for the privacy tools (R-537); names of persons and relatives are classed personal: new change-log entries keep them under the person's key, so an erasure makes them unreadable, and the access log records name reads once a day for lists (R-533, R-600); a field rule `class:personal` on `hrm.persons` now covers the names too (use a rule on `date_of_birth` to hide only the birth date), judged row by row; the baseline line manager, payroll approver, finance approver and auditor keep names read only (R-607); letter values and change requests are kept per person in the change log too (R-605), the payment account title and a held bank-account change are not yet (R-606); the sign-in e-mail and display name are not classed (R-602); masking defaults by role: below (R-534 (1)); salary at rest and IP addresses are notes for counsel (R-534 (2), (3)).
- **Personal fields by role (R-534 (1), R-610):** the shipped Line Manager, Payroll Approver, Finance Approver and Auditor roles mask personal fields and hide restricted ones;
  dates of birth, religion, gender, ratings and scores are hidden (masking would show most of them, R-613). All four keep people's names read only (R-607). A line manager keeps the team's contacts, review ratings and
  scores, their own assessments and the reviewers they assign; the team's birthdays are no longer listed (R-431). A customer's own roles are unchanged. An administrator who
  edited one of these four roles keeps the edit (`migrate` lists it under "edited roles left alone") and should compare it with the shipped rules (R-615). The work and
  personal contacts share one field, so a line manager still sees a personal mobile (R-612); an auditor has no date of birth or account title unless the role is given them (R-616).

## Operator runbooks
| Runbook | For |
| --- | --- |
| `docs/runbooks/release-and-install.md` | Building, verifying and installing a release; upgrades |
| `docs/runbooks/tenant-operations.md` | Control plane, database servers, provisioning, customer lifecycle, recovery, migrations |
| `docs/runbooks/platform-console.md` | The vendor console: users, customers, entitlements, requests |
| `docs/runbooks/tenant-backup-restore.md` | Per-customer encrypted backup and the restore drill |
| `docs/runbooks/file-store.md` | File store and virus scanning |
| `docs/runbooks/mail-setup.md` | Mail relay, customer mail servers, bounces, alerts |
| `docs/runbooks/pdf-rendering.md` | Chromium for PDFs |
| `docs/runbooks/payslips.md` | QPDF and protected payslips |
| `docs/runbooks/api-clients.md` | API keys, rate limits, trusted proxies |
| `docs/runbooks/api-versioning.md` | The API version rule |
| `docs/runbooks/sizing-guide.md` | Database, file and machine sizing |

## Risk register state (2026-12-07)
`docs/registers/risks-and-changes.md`: about 510 risk lines, of which about 410 open, 66 closed, 16 accepted by the product owner, 7 mitigated; about 130
change requests approved. Most open lines are planning notes of single slices (texts awaiting the Urdu reviewer, values awaiting a professional, ideas for
1.1). The lines that bear on going live are gathered in the go-live checklist.

## What needs a person (not software)
| Need | Who | Checklist item |
| --- | --- | --- |
| Check the Pakistan values against 5 to 10 worked examples; validated return and certificate layouts | Payroll and tax professional | 2, 5 |
| Urdu review of the remaining texts, a printed payslip and letter | Native Urdu reviewer | 3 |
| The bank's file and reply layouts, a pilot batch | The customer's bank contact | 4 |
| Outside penetration test | An independent firm | 8 |
| Rulings on names in the change log, masking defaults, free text after erasure, retention periods | Product owner and counsel | 9, 18 |
| Production topology measurements for a large customer | Operations | 6, 10 |
| Sign-off of this release's security review | Product owner | `docs/security/release-1.0-review.md` section 5 |
