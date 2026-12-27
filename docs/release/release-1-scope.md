# Release 1: scope ledger (living document)

Owner: the coordinator keeps this file current; the product owner reads it. Basis for the Release 1 functional specification (to be written when Release 1 is complete, for the product owner's client pitches).

## How to read the names
**Release 1 is everything built under the earlier names 1.0, 1.1 and 1.2** (CR-200, R-1990, product owner 2026-12-25). `docs/registers/requirements.csv` keeps the old `release` values for history (368 rows `1.0`, 461 `1.1`, 11 `1.2` and 12 `1`: 852 requirements, all Release 1). **Release 1.3 is not part of Release 1:** it is the name of everything that was called "later" (271 requirements, R-2503; R-1991, R-2305), without a date, and nothing of it is built until the product owner names it. 9 more are `Not planned` (R-1992), including face matching, continuous real-time tracking, default-on background location and predictions from task or location data.

## Where each kind of fact lives
| Fact | File |
|---|---|
| Every change request, ruling and risk | `docs/registers/risks-and-changes.md` (CR and R numbers); the CR table is also listed in `docs/release/release-1-change-ledger.md` |
| Requirements and their release | `docs/registers/requirements.csv` |
| What each part builds | `docs/slices/` (one file per slice) |
| What was built, in plain terms, with tests | `docs/handoff/` (one note per part) |
| Independent reviews and their findings | `docs/reviews/` |
| Larger approved change requests with full design | `docs/change-requests/` (CR-199, CR-201, CR-202; may still be on their branches until merged) |
| Each requirement with its state and proof | `docs/release/release-1-requirements.csv`, made by `python3 build/release/scope-ledger.py` (S1.76d) |
| What is missing, in plain words | `docs/release/release-1-missing.md` (made by the same command from `release-1-findings.csv`) |
| Checklist for shipping, with who must do each line | `docs/release/go-live-checklist-1.md` (the only one) |
| Release notes | `docs/release/release-notes-1.md` (the only ones) |
| Rehearsals of the release | `docs/release/rehearsal-1-round-1.md` |

## Scope in modules (what Release 1 contains)
1. **Platform kernel:** tenancy (one database per customer), identity and sign-in, access control and segregation of duties, workflow and approvals, audit chain, settings and flags, entitlements and licensing, numbering, documents and templates, import and export, jobs and notifications, packs, fleet and operations console, webhooks, scheduled reports, portable export, support access, push relay.
2. **HR core:** persons, employments and the event timeline, org structure, positions and strength, policies and rules, document vault, letters, policy publications, checklists and onboarding, separations and exit.
3. **Time and attendance:** capture (web, QR, devices, phone), shifts and rosters, holidays, the attendance engine, requests and corrections, lateness and overtime, period locking, reports, sites and geo-fences, phone punches with location, map and evidence views.
4. **Leave:** types and ledger, requests and approvals, year-end, liability, restrictions.
5. **Payroll (Pakistan pack as data):** components and structures, the engine, income tax, contributions, gratuity, loans and advances, off-cycle runs, retro differences, payments and bank files, payslips, reports, final settlement, journal export, compliance calendar and returns, tax certificates, parallel run, company funds, provident fund, what-if.
6. **Compensation and talent:** bands and increments, benefits, total rewards, performance, calibration, succession, learning and bonds, recruitment (requisitions, careers site, pipeline, offers, analytics), employee relations cases.
7. **Self-service:** employee portal, manager portal, workspaces, executive dashboard, announcements, polls, surveys, directory.
8. **Field work:** field tasks (web and phone), field duty.
9. **Mobile app (Android):** setup, sign-in, secure storage, offline store and outbox, push, attendance, leave, profile and documents, pay, tasks, learning, requests, workspaces, exit and grievances.
10. **Quality and operations:** release package, install profiles, load and scale tests, offline assurance matrix, backup and restore drills.

## Added to Release 1 since the original plan (each has a CR, a slice and a review where class B)
| Addition | CR / rulings | State on 2026-12-27 |
|---|---|---|
| Redesigned web and phone look | CR-195, R-1850, R-1860, R-1861 | foundation and shell merged; sweep and phone parts building |
| Audit chain speed-up | CR-197, R-1816 | merged |
| Offline assurance and customer-shut cure | S1.76, R-1970 to R-1982 | merged |
| One-release decision | CR-200, R-1990 | recorded |
| Field journeys (Part A of CR-199) | CR-199, R-1910 to R-1929 | merged |
| Work-time trails (Part B of CR-199), per-role visibility | CR-199, R-1949 | server, web and phone merged; never tried on a real phone |
| Auditor cannot open exact positions (security fix) | S1.81c, R-1927 to R-1929 | merged |
| Web pages for pay components, salary structures, salaries and one-time payments; the pay group of an employee | S1.86, S1.87, S1.87b, R-2396, R-2427, R-2428 | merged, a pay group for many people at once too |
| Early salary release | CR-201, R-2090 to R-2109, R-2170 to R-2179 | merged, server and web pages; none on the phone |
| Year-cycle assurance (simulation suite, monthly tie-out) | CR-202 | year simulation merged, with tie-out tables of its own; the tie-out page of the product is left out of Release 1 for now (R-2641) |
| Administrator gives standard HR and payroll roles | CR-210 | merged |
| The missing web screens (attendance day, overtime claims, lateness waiver, company assets, privacy requests) | CR-215, R-2305 | merged (S1.89) |
| Project timesheets | CR-216, R-2305 | merged (S1.90) |
| Pages for functions that have none yet: everyday functions and administrator functions | CR-221 to CR-224, R-2308 | being built (S1.95 to S1.98); the specialist ones are Release 1.3 |
| Home page per role | CR-217, R-2305 | merged |
| The provident fund goes along on a move to another company | S1.83f, R-2560 to R-2565, R-2650 to R-2655 | merged |
| Items moved back from "later" releases: expense travel requests, card statements, loan changes and low-interest loan facts, multi-currency payroll and transfers, rate sources, connector screens | S1.74d, S1.75d, R-1650 reversed by R-1990 | merged (S1.74d, S1.75d) |
| Files and copies of personal details follow the field rules | S1.84a, R-2280 to R-2286 | merged |
| Nobody opens hidden or masked fields for themselves | S1.84b, R-2290 to R-2293 | merged |
| A right counts for the companies and people of the role that gives it, in every action and on every page | S1.84c, R-2600 to R-2605 | merged; changes that belong to the whole customer follow (S1.94) |
| Known limits kept for follow-up | R-1798, R-1873, R-1981, R-2286 | recorded in the register |

## Rules that bind Release 1 (for the specification and for clients)
Statutory values (tax slabs, contribution rates) are pack data validated by a payroll and tax professional, never code. Location capture is event-based by default; trails are opt-in, licensed, consented and role-limited. Nobody approves their own request. Finalized documents never change; corrections are by reversal. One database per customer.

## To do at the end
1. Run the final round of the release rehearsal on the final `main` and go through `go-live-checklist-1.md`, part J first.
2. Look again at every line of `release-1-findings.csv`, then run `scope-ledger.py`; update this file's state column; regenerate `release-1-change-ledger.md`.
3. Write the Release 1 functional specification from this file, the slices, handoffs and reviews, in plain language per module (what it does, who uses it, rules and safeguards, what each company can configure, what is not included).
