# Release 1.1 build plan (approved 2026-12-12)

Status: **approved by the product owner 2026-12-12** (CR-132); MD-02 ruled: both channels (R-622); iOS out of 1.1 (R-622). Nothing is built yet. Release 1.0 is complete on `main` (`docs/release/release-notes-1.0.md`); this plan is the
planning step CLAUDE.md requires before any 1.1 code. Scope is fixed by the `release` column of `docs/registers/requirements.csv`: **486 requirements are 1.1**
(D-48, D-49, CR-082, CR-124); nothing marked Later or Not planned is in it. Slice numbers continue after S1.54 (S1.47 stays the parallel-run tool).

## Rules that apply to every 1.1 slice (unchanged)
Slice file first (`docs/slices/S1.nn-*.md`, template in `README.md`); data design approved before any table (D-35, D-39: a 1.1 design addendum in
`docs/data-design/` is the first deliverable of each workstream); no FR-XM rule or decision changes; no statutory values; English and Urdu together;
one slice part per fresh session; at most three build sessions at once started only by the coordinator; class A/B parts get Opus and a fresh review.

## Workstreams (requirements counted from the register)
| Id | Workstream | Reqs | Main content |
| --- | --- | --- | --- |
| M1 | Mobile platform | 120 | device registry and trust, device-bound sessions, sync protocol and outbox, offline rules (OFF), mobile security (MSEC), mobile API conventions (API), push, navigation and UX rules (MUX), release rules (ROA) |
| L1 | Location and geo-attendance | 80 | attendance locations and geo-fences, four policy modes A to D, capture evidence kept apart from results, exceptions, live map, privacy controls (PRV, GHR-11/13, ROL-03, retention) |
| T1 | Field tasks | 74 | task types and templates, ten-status lifecycle, assignment, checkpoints and evidence, review through the workflow engine, map, reports |
| K1 | Kernel and admin | 74 | fleet migration with canaries, environments (sandbox/UAT), tenant move, SoD rules, webhooks and file exchange, print service, workflow parallel steps and simulator, licence issuer extras, retention and archive |
| M2 | Mobile self-service features | 35 | attendance, leave, profile, documents, payslips, requests, learning and performance on the app, announcements, directory, resignation |
| W1 | Workspaces and reports | 33 | manager, HR and executive workspaces, approvals inbox and bulk approval, executive dashboard, report builder cloning |
| H1 | Remaining HR | 31 | policy simulation, bulk update, concurrent assignments, restructure tool, job catalogue, calibration, 9-box, continuous feedback, improvement plans, training needs, pre-boarding, exit interviews, workforce and succession plans |
| R1 | Recruitment | 15 | requisitions to offer to employee, careers page, scorecards, talent pools, analytics, internal jobs |
| E1 | Employee relations and assets | 14 | cases and discipline, helpdesk, surveys, announcements, asset custody |
| P1 | Payroll extras | 10 | parallel-run tool (S1.47), what-if simulation, multi-entity and multi-currency, archival, loan early settlement, travel, corporate cards, compliance risk dashboard, held-salary and expense payment batches (R-179, R-385) |

## Order (waves; each wave needs the one before it)
| Wave | Slices (part names are proposals) | Model | Needs first |
| --- | --- | --- | --- |
| 0 | **S1.60** 1.1 data design addendum and slice files for waves 1 and 2 (planning only); decision **MD-02** (distribution channel); mobile stack ADR (React Native is the stated stack; confirm) | Sonnet | this plan approved |
| 1 | **S1.61a/b** M1 server side: device registry, trust and revoke, device-bound sessions and step-up, mobile API conventions and minimum version, idempotency, delta sync and outbox contract, push tokens (class B, fresh Opus review) · **S1.62** P1 parallel-run tool and the held-salary payment route (S1.47, R-179) · **S1.63** K1 first part: fleet migration, environments, SoD rules | Opus (S1.61), Sonnet (rest) | wave 0 |
| 2 | **S1.64a/b/c** L1 locations, geo-fences, policy modes, capture and evidence, exceptions (class B: privacy, fresh review) · **S1.65** mobile app shell (sign-in, device registration, home, navigation, offline store, sync status; Android first, MOB-01/03) · **S1.66** R1 recruitment | Opus (S1.64), Sonnet | wave 1 (S1.61 for 64, 65) |
| 3 | **S1.67** T1 field tasks server and web · **S1.68** M2 mobile attendance, leave, profile, documents, payslips · **S1.69** W1 workspaces and executive dashboard | Sonnet | wave 2 |
| 4 | **S1.70** T1 mobile task flows and camera evidence · **S1.71** M2 remaining (requests, learning, performance, announcements, resignation) · **S1.72** E1 relations, helpdesk, assets · **S1.73** H1 remaining HR · **S1.74** K1 remainder · **S1.75** P1 remainder | Sonnet | wave 3 |
| 5 | **S1.76** (`S1.76-release-1.1-assurance.md`, approved 2026-12-12) mobile security review, penetration test brief and offline test suite (MSEC-16, OFF-16, API-12), 1.1 load test, release package, previous-app-version tests (ROA-02) | Opus | everything |
Longest chain: S1.60 > S1.61 > S1.64/S1.65 > S1.67/S1.68 > S1.70 > S1.76. iOS is not in this plan: ROA-03 and MOB-03 require parity before an iOS release, so iOS needs its own ruling.

## Points where I need a ruling (recommendation in bold; silence means it stands, CR-083)
1. **Start with S1.60 (design addendum and slice files), then wave 1.** Alternative: start with the web-only items (recruitment, relations) while mobile is designed.
2. RULED (R-622): both public store and private distribution, tenant endpoint by code or managed configuration; iOS out of 1.1. Original question: MD-02 distribution channel for the Android app (Play Store, private distribution, or both): the register names the decision but I found no answer; **I recommend asking you now, it blocks S1.65**.
3. Location data is class B because it is personal data under GHR-11 and the privacy rules; **Opus with a fresh review, and no location slice merges before the 1.0 privacy tools are in place (they are, S1.53a).**
4. Geo-fence storage stays circle-only in application code (D-36, KRN-GEO-01); polygons (ATT-25, ATT-31/32) are computed in the application too, with no geospatial database extension. **Confirm.**
5. Statutory content: none of the 1.1 payroll extras (P1) may carry values; multi-currency payroll needs your payroll professional before S1.75.
## Rulings after approval
- 2026-12-13 (product owner): push provider is Firebase Cloud Messaging under a company-owned account (R-716), and the vendor-run push relay for on-premises customers is **in release 1.1** (R-728). The relay needs a change request, requirement rows and a slice file from the coordinator; recommended class B with a fresh Opus review, placed after S1.65.
- 2026-12-13 (product owner, confirmed directly to the coordinator): the relay is slice S1.77 (`S1.77-push-relay.md`, CR-140), class B, Opus, fresh review, after S1.65 and before S1.76.

## Not started
No slice file beyond this plan, no table, no code, no build session. Per CLAUDE.md only the coordinator session starts build sessions; this session is not the coordinator.

## Slice files written for waves 1 and 2 (S1.60 deliverable, approved by the product owner 2026-12-12)
| Slice | File | Class and model | Parts |
| --- | --- | --- | --- |
| S1.61 | `S1.61-mobile-platform-server.md` | B, Opus, fresh review | a registry, trust, sessions, wipe, minimum version; b conventions, idempotency, sync, uploads, push tokens |
| S1.62 | `S1.62-parallel-run-and-offcycle-payment.md` | B (part b), Opus for b, Sonnet for a; fresh review of b | a parallel-run tool; b `expense_payment` and `held_release` run kinds (R-179, R-385) |
| S1.63 | `S1.63-fleet-environments-and-sod.md` | B, Opus, fresh review of a and b | a fleet and canaries; b environments, masking, support grants; c SoD and temporary access |
| S1.64 | `S1.64-location-and-geo-attendance.md` | B, Opus, fresh review of a and c | a locations and policy modes; b evidence and exceptions; c map, permission, retention, privacy |
| S1.65 | `S1.65-mobile-app-shell.md` | C, Sonnet (Opus and review for part b) | a spike, workspace, CI; b secure sign-in and device; c shell, offline, distribution |
| S1.66 | `S1.66-recruitment.md` | B (part a), Opus for a, Sonnet for b to d; fresh review of a | a requisitions and public careers; b pipeline and scorecards; c offers and hire; d analytics and internal jobs |
Lanes: wave 1 runs S1.61, S1.62 and S1.63 together; wave 2 runs S1.64, S1.65 and S1.66 (S1.64 and S1.65 need S1.61 first; S1.66 needs nothing from 1.1). The 1.1 data design is carried inside each slice file as a table proposal; the build turns it into `docs/data-design/*.yaml` entries (D-35: no table before its slice is approved).

## Slice files written for wave 3 (approved by the product owner 2026-12-12)
| Slice | File | Class and model | Parts |
| --- | --- | --- | --- |
| S1.67 | `S1.67-field-tasks.md` | B, Opus for a, Sonnet for b and c; fresh review of a | a data, status machine, assignment, review, evidence, location events; b notifications, reports, privacy; c web screens |
| S1.68 | `S1.68-mobile-employee-functions.md` | C; Opus and fresh review for a and d | a attendance; b leave; c profile and documents; d payslips and payroll views |
| S1.69 | `S1.69-workspaces-and-executive-dashboard.md` | C; Opus and fresh review for c | a inbox and bulk approval; b HR workspace; c executive; d mobile reports and workspace screens |
Wave 3 needs S1.61 and S1.64 (S1.67, S1.68), S1.65 (S1.68), and for S1.69 parts c and d S1.64c, S1.65c, S1.67b; S1.69 a and b can start as soon as a lane is free. S1.70 (task flows on the phone) and S1.71 (remaining mobile functions) are wave 4.

## Slice files written for wave 4 (approved by the product owner 2026-12-12; CR-132)
| Slice | File | Parts | Model |
| --- | --- | --- | --- |
| S1.70 | `S1.70-mobile-tasks.md` | a list, detail, offline queue; b camera, signature, location events, map | Sonnet; Opus review for b |
| S1.71 | `S1.71-mobile-remaining-functions.md` | a requests, announcements, directory, search; b learning, performance, jobs, assets, benefits; c resignation, exit, helpdesk | Sonnet; review for confidential parts |
| S1.72 | `S1.72-employee-relations-helpdesk-assets.md` | a cases; b discipline, anonymous reporting; c helpdesk, surveys, announcements; d assets | Opus a, b (fresh review); Sonnet c, d |
| S1.73 | `S1.73-remaining-hr.md` | a policies, records, positions; b leave, onboarding; c performance; d learning, planning | Sonnet |
| S1.74 | `S1.74-kernel-admin-remainder.md` | a security, tenancy, entitlements, audit; b platform, integrations; c documents, organisation, workflow; d navigation, settings | Opus a (fresh review); Sonnet b to d |
| S1.75 | `S1.75-payroll-remainder.md` | a what-if, archival; b multi-entity and currency (mechanism only); c loan, expense, compliance | Opus b (fresh review); Sonnet a, c |
- 2026-12-16 (product owner, stated directly in the coordinator session): the app and web size diet is slice S1.78 (`S1.78-size-diet.md`, CR-171), **the last slice of Release 1.1**, after every feature slice; S1.76d is re-issued once after it. The phone app size limit keeps rising by the smallest amount per part under a 3.3 MB ceiling until then (R-1411).
- 2026-12-20 (product owner, stated directly in the coordinator session): add **S1.73e**, the web screens of S1.73c and S1.73d (CR-183), as a part of Release 1.1, before S1.78 and S1.76.
- 2026-12-21 (product owner, chosen directly in the coordinator session): scope cut to close Release 1.1 (R-1650): INT-06, ADM-INT-03, EXP-04, EXP-08, LON-06, R-182, S1.75b and S1.74d move to Release 1.2.
