# ERP Platform: rules for Claude Code

## What this repository is
A modular-monolith ERP product (.NET 10, PostgreSQL, React, React Native). It is sold as SaaS and
on-premises, with or without source code, module by module. The first release (1.0) is **HRMIS web only**
(HR, attendance, leave, Pakistan payroll, self-service web). The Android app and the remaining HR features are Release 1.1 (D-48), except
performance management and learning, which are in 1.0 (D-49).

The product owner is not a programmer. Explain outcomes in plain language and always give evidence
(test output, query results, screenshots) instead of assurances.

## Read first, in this order
1. `docs/architecture-reference.md` — the short reference. Load this by default; do NOT load whole specifications.
2. The slice file in `docs/slices/` for the task in hand.
3. Only the specification sections the slice file cites (`docs/specs/`).
4. `docs/decisions/decision-register.md` for any decision the slice relies on.

## Order of authority when sources disagree
decision register → `docs/specs/16-erp-baseline.md` (sections 6 and 14) → data standards (`docs/specs/03-…`, including
section 14 as amended by D-47) → module specification → slice file → code. A lower source that disagrees with a
higher one is a defect in the lower one: stop and report it.

## Before you write any code
1. Confirm the slice cites requirement IDs whose `release` in `docs/registers/requirements.csv` is the release being built (1.0 first). Build nothing marked Later or Not planned.
2. The approved slice file is the plan: start from it without a separate plan-mode wait (CR-082). If the slice file has no
   approved Build section, use plan mode and wait for approval.
3. If the specification is silent, ambiguous or contradictory, STOP and ask. Never invent a business rule.

## Non-negotiable engineering rules
- **Architecture:** modular monolith. Each module has Contracts, Domain, Application, Infrastructure, Api projects.
  Modules talk only through Contracts and events. No foreign keys or joins across module schemas. Modules depend on
  the kernel only (D-10).
- **Tenancy (D-02, D-47):** one separate PostgreSQL database per customer. Business tables have NO `tenant_id`
  column and NO tenant row-level security. Resolve the tenant server-side from host name or token only; never from
  request input. Every endpoint has a tenant-isolation test.
- **Database (spec 03):** UUIDv7 ids, `numeric(19,4)` money, no floating point, UTC `timestamptz`, standard audit
  columns, `row_version` on aggregate roots, constraints in the database, every foreign key indexed, effective-dated
  tables with exclusion constraints. Audit, payroll results after close and stock movements are append-only.
- **Migrations:** SQL-first, per module, expand-and-contract. Never edit a migration after it is merged.
  No module table is created before that module's data design is approved (D-35).
- **No Finance yet (D-43):** documents with financial effect raise accounting events through the kernel posting stub
  and produce journal export files. Never create ledger tables or call a Finance module in Phase 1.
- **Cross-module rules:** FR-XM-01 to FR-XM-32 (`docs/specs/16-erp-baseline.md` section 6) override module
  specifications. Release 1.0 must honour the eight rules tagged 1.0 in `requirements.csv` (CR-052 Q10): FR-XM-05 and
  FR-XM-06 (finalized documents immutable, correction by reversal, numbers never reused), FR-XM-26 (attendance locks
  at payroll calculation), FR-XM-27 (one summarized payroll journal per legal entity, export form until Finance),
  FR-XM-28, FR-XM-29, FR-XM-30 and FR-XM-32 (approvals escalate, never auto-approve, nobody approves their own request).
  If a rule seems wrong, stop and escalate; never work around it.
- **Statutory content:** no tax rates, slabs, thresholds or statutory rules in code. They are country-pack data.
- **Time:** use the injected clock. Never call `DateTime.Now` or `UtcNow` in business code.
- **Configurability:** behaviour that differs by customer, edition or size profile is settings, entitlements or pack
  data, never code branches (D-29, D-40).
- **Security:** permission check on every endpoint, data scopes, field-level security on salary and personal data,
  parameterized SQL only, no secrets in the repository, sensitive fields encrypted, every change audited.
  Device biometrics only unlock an existing session; never store biometric templates.
- **Location data:** event-based capture only, never continuous tracking by default. No database geospatial
  extension (D-36); compute distance and containment in the application.
- **Localization:** no hard-coded user-facing strings. English and Urdu in Phase 1; layouts right-to-left safe.
- **Dependencies:** permissive open-source licences only (D-09). Check the licence before adding any package and
  record it in `docs/registers/dependencies.md`.
- **Baseline items:** do not change a decision, a published contract, an approved data design or an FR-XM rule.
  Raise a change request in `docs/registers/risks-and-changes.md` instead (D-39).

## Testing rules
- Every implemented requirement has automated tests that cite its FR id in the test name or attribute.
- Never delete, skip, weaken or comment out a test to make a build pass.
- Integration tests use a real PostgreSQL (Testcontainers). Do not mock the database.
- Before declaring a slice done run: build, unit, architecture, integration, tenant isolation, invariants, lint,
  licence and secret scans.

## Models and token use (D-45, docs/token-strategy.md)
- **Model check first:** read the `Model:` line of the slice file. If you are not running that model, stop at once
  and tell the product owner which model to select. Do no other work.
- Default to **Sonnet 5.5**. Use **Opus 5.5, high effort** only for slices marked class A or B (design, tenancy,
  permissions, payroll and tax, attendance locking, final settlement, audit, licensing), or where the approved build
  plan names Opus (CR-052 Q6).
- Generated code first: extend the code generator rather than hand-writing repeated code.
- One slice per fresh session. Load only CLAUDE.md, the architecture reference, the slice file and touched files.
- Quiet builds and tests; read only failures. Two failed attempts: stop and escalate.

## Scope discipline
- Implement only the slice. No extra features, no unrelated refactors, no silent specification changes.
- No stub code that pretends to work. TODOs only with an issue id, listed in the report.
- Seed data is idempotent and keyed by stable codes.

## Branches and merging (product owner, 2026-11-15)
- `main` is the single line of development. Every slice starts from the latest `main`.
- Work on the session's branch, then open a pull request to `main` and merge it once CI is green
  and the slice report is done. Do not leave finished work on side branches.
- Standing instruction (product owner, 2026-11-18): commit, push, open the pull request and merge it yourself when CI is green and the slice report is done. Do not ask for permission each time.
- Never merge with failing CI. If `main` moved on, update the branch from `main` and rerun CI before merging.
- Never merge a class B slice (or a part named in `docs/token-strategy.md` section 7) before its fresh Opus review is
  in `docs/reviews/` and its high and medium findings are fixed or ruled on (CR-052 Q8).

## Parallel lanes and batch approvals (CR-082, `docs/slices/acceleration-plan.md`)
- At most three build sessions at once, one slice part each, each on its own branch from the latest `main` and in its own module area.
- One coordinator only (product owner, 2026-11-23): only the coordinator session (`session_01RvrLZDJoJetwKmef7FKs35` since the product owner named it on 2026-11-24; before that
  `session_01RvrLZG1wNiLcbLDk7fLz5F`; it stays until the product owner names another) starts build or review sessions or schedules tasks that start them. Any other session finishes its own part, starts at most the fresh
  review its slice file requires, and reports to the coordinator; it never starts the next part itself.
- Reserve CR and R numbers first. Edit shared files (generator, manifests, web module declarations, registers) in small separate
  commits; rebase on `main` before the pull request; a conflict that is not mechanical goes to the product owner.
- Slice files are approved a wave at a time; silence on a recommendation means it stands. Handoff notes use the half-page template.
- Standing ruling (product owner, 2026-11-22, CR-083): every recommendation Claude puts in a slice file, plan or change request is
  pre-approved and pre-confirmed; record it as the ruling and build on it, without asking again. Still stop and ask when there is no
  recommendation to take (the specification is silent or contradictory), for statutory values (they need a payroll and tax professional),
  and for anything that would change a decision, an FR-XM rule or the release scope beyond what is already approved.

## Slice report (always end with this)
1. What was built, in plain language. 2. Requirement IDs covered. 3. Evidence: commands run and results.
4. Tables, endpoints and events added or changed. 5. What is not done. 6. Risks and open questions.
7. How the product owner can see it working.

## Commands
Run from the repository root. Tests use Microsoft Testing Platform (`global.json`), so `dotnet test` takes `--project`/`--solution`.
- Restore and build (warnings are errors; this is also the lint step: analysers + `.editorconfig`): `dotnet build Erp.sln -v q`
- Local PostgreSQL 16 for integration tests (when Docker is not running):
  `sudo service postgresql start && sudo -u postgres psql -c "alter user postgres password 'postgres'"` (once per server, for the
  100-transaction numbering test, S1.08: `sudo -u postgres psql -c "alter system set max_connections = 300" && sudo service postgresql restart`) then
  `export ERP_TEST_PG="Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=postgres"`.
  Without `ERP_TEST_PG` the tests start `postgres:16` through Testcontainers (needs Docker).
- All tests: `dotnet test --solution Erp.sln --no-build`
- One suite: `dotnet test --project tests/Erp.UnitTests --no-build` (also `Erp.ArchitectureTests`, `Erp.IntegrationTests`)
- Licence gate (after restore): `python3 build/licence-gate.py --self-test && python3 build/licence-gate.py`
- Run the API: `dotnet run --project src/Host/Erp.Host.Api --urls http://127.0.0.1:5080`, then `curl http://127.0.0.1:5080/health`
- Run the worker: `dotnet run --project src/Host/Erp.Host.Worker`
- Generate code from the data design (after any change to `docs/data-design/*.yaml` or `tools/Erp.CodeGen/*.yaml`):
  `dotnet run --project tools/Erp.CodeGen -- generate`, then rebuild the data dictionary with
  `dotnet run --project tools/Erp.CodeGen -- dictionary --connection "$ERP_TEST_PG"`. Never edit `*.g.cs` or other `<auto-generated>` files.
- Migrations are generated SQL under `*/Migrations` (kernel, hrm) and `ControlPlane/Migrations`. Merged files are frozen: a later
  change is a new file (rules.yaml `implemented` entries and grants are emitted as new files, S1.03).
- Migrator and operator commands (S1.03, S1.05): `dotnet run --project src/Host/Erp.Host.Migrator -- help` (migrate, cluster add, signing-key add,
  entitlement sign, tenant provision/list/suspend/resume/backup/restore/admin-activation-link, auth-key rotate; Super Admin recovery: tenant admin-role-repair/admin-grant/admin-revoke, S1.06-r1; audit anchors-publish and audit verify, S1.07). Settings are environment variables: `docs/runbooks/tenant-operations.md`.
  Backup and restore drill: `docs/runbooks/tenant-backup-restore.md` (needs pg_dump/pg_restore of the server's major version, 16).
  `migrate` records control-plane scripts with checksums in `cp.schema_history` like customer scripts in `meta.schema_history` (S1.11f2, CR-006);
  provisioning holds a per-customer advisory lock in the control-plane database, so a second run for the same customer waits (`ProvisioningLock`, R-031).
- CI (`.github/workflows/ci.yml`, R-318): the required checks of main are `build-and-test` and `web`, and both are **collectors**: a 3-second job that is green only when its parts are. Parts:
  `dotnet-checks` (secret scan, build, generator drift, unit, architecture, data dictionary, licence gate), `dotnet-integration` (4 shards by test namespace, each with its own PostgreSQL),
  `web-checks` (licence, lint, types, unit, contrast, production build), `web-e2e` (4 shards by browser spec file), and `tenant-isolation` (the third required check, also a collector over 3 shards by the endpoint address in the case's display name: `tenant-isolation-shards`; a new HR area lands in shard 2, a new module in shard 3). Never rename or remove `build-and-test` or `web`.
  Limits: browser test watchdog 40 minutes (`WebEndToEndTests.cs`), `dotnet-integration` 40, `web-e2e` 30, `dotnet-checks` 30, `tenant-isolation` 30; a shard that nears 15 minutes is split.
  **Browser shards:** a new `web/apps/web/e2e/*.spec.ts` needs its name on one line of the `web-e2e` matrix in ci.yml (`build/e2e-shards-check.py` fails otherwise); run one file with `E2E_FILES=<name>`
  (and `E2E_GREP` for titles); a scenario must pass alone. **Integration shards:** shards 1 to 3 name test namespaces (`--filter-namespace`), shard 4 runs every other namespace, so a new namespace needs no change; a namespace
  with heavy tests is added to a lighter shard (and to shard 4's `--filter-not-namespace` list: `build/integration-shards-check.py` fails when they differ). Local run of one shard: add the same filter to the integration command.
  **Reliable tests:** wait for the populated region and for colour transitions before axe (`accessible()` does the second); give seeded cells, regions and scroll regions (`ScrollRegion`) accessible names; no wall-clock
  thresholds (count commands or operations, use a rendezvous, hold the resource yourself); company dates come from the Asia/Karachi harness clock, never `DateTime.UtcNow` or `AccessHarness.Today`; a test must pass alone.
- Tenant-isolation suite (S1.04): `dotnet test --project tests/Erp.IntegrationTests --no-build --filter-trait "Suite=TenantIsolation"`; CI job `tenant-isolation`.
  Every endpoint is found automatically; one the suite cannot probe fails it (see `docs/handoff/2026-11-15-S1.04.md`).
- Access control (S1.06): `generate` also writes each module's permission manifest (`*/Access/permissions.g.json`); baseline roles are
  data in `*/Access/baseline-roles.json`, applied by provisioning and `migrate`. Access tests use the real engine (`tests/Erp.IntegrationTests/Access`);
  the isolation suite keeps allow-all doubles (`AllowAllAccess`).
- Numbering (S1.08): one kernel service (`INumberAllocator`) gives every document number; tables declare `numbering:` in the data design.
  Default schemes are seeded by provisioning and `migrate` (`NumberingSetup`). Invariant 6 tests: `--filter-trait "Invariant=6"`.
- Settings and flags (S1.09a): declared in `<module>.Infrastructure/Settings/settings.yaml`; `generate` checks the manifest and writes
  `Access/settings.g.json` and `*SettingKeys.g.cs`; `migrate` and provisioning register them (`SettingsSetup`). Values change only
  through the settings services (`/api/cfg/settings`, `/api/cfg/feature-flags`). Hosts re-check `cfg.config_versions` every
  `Settings:RefreshMilliseconds` (default 1000; tests use 0). The two-process test starts `src/Host/Erp.Host.Api/bin/<config>/net10.0/Erp.Host.Api.dll`,
  so build the solution before the integration tests.
- Entitlements (S1.09b): claims follow the D-24 key catalogue (`Erp.Kernel.Infrastructure/Entitlements/entitlement-keys.json`); data-design
  key `entitlement:` (file `- defaults:` entry, table override) gates generated endpoints. Operator commands `entitlement draft|apply|history`,
  `licence refresh`, `usage statement`; the worker host runs the hourly licence loop. Tests change a licence through
  `TenancyFixture.SetClaimAsync` / `SetDaysAfterEndAsync` (the API reads `cp.entitlements`, never `meta.local_entitlement`).
- Workflow (S1.10a, S1.10b): document types in `<module>.Infrastructure/Access/workflow.json`; engine `Erp.Kernel.Infrastructure/Workflow/WorkflowEngine*.cs`.
  Escalation runs in the worker host every minute and on demand with `workflow escalate [--tenant]`; tests run it through
  `WorkflowRig.EscalateAsync` and move time with `WorkflowRig.ClockAt` (see `docs/handoff/2026-11-17-S1.10b.md`).
- Jobs and events (S1.11a): job manifests in `<module>.Infrastructure/Access/jobs.json` (seeded by `migrate` and provisioning, `JobSetup`),
  handlers `IJobHandler`, consumers `IEventConsumer`; the worker host (`WorkerHost.Configure`) runs `JobWorker` and `EventDispatcher`.
  Tests build workers through `JobRig` (`tests/Erp.IntegrationTests/Jobs/JobSupport.cs`): `rig.Worker()`, `rig.QueueAsync`, `rig.RunUntilIdleAsync`,
  time moves with `rig.Clock`. The job centre API is under `/api/jobs` (generated `/api/job/*` only read).
- Notifications (S1.11b1): catalogue of notifiable events in `<module>.Infrastructure/Access/notification-events.json` (seeded by `migrate` and provisioning, `NotificationSetup`),
  consumer `ntf.notifications` registered in `WorkerHost.Configure`; customer texts and rules change only through `/api/ntf/*` (generated `ntf` endpoints read only). Tests: `tests/Erp.IntegrationTests/Notifications`
  (events are written to the outbox as the kernel writes them and handled by the real `EventDispatcher` through `JobRig`).
- E-mail (S1.11b2): consumer `ntf.notifications` also queues `ntf.outbound_messages`; jobs `kernel.email_send` (every minute) and `kernel.email_bounces` (IMAP, 15 minutes) in the worker;
  worker settings `Mail:*` and `Alerts:OperatorEmail`, operator commands `mail sender|server|clear|show` (`docs/runbooks/mail-setup.md`). Tests send to `TestMailServer` / `TestImapServer`
  (`tests/Erp.IntegrationTests/Notifications`) through `TestMailServer.Use`; identity links and codes are read with `IdentityHarness.EmailedAsync` (decrypts the queued secret).
- Invariants (spec 03 section 10): 3, 5, 6, 8, 9 and 10 have tests (5 is `R06_effective_dated_table_refuses_overlapping_periods`,
  10 is the tenant-isolation suite), each tagged `[Trait("Invariant", "n")]` and run with `--filter-trait "Invariant=n"` (S1.11f1, CR-053). 1, 2, 4, 7 and
  12 to 14 concern ledgers, stock and posting and arrive with those features (D-43). Until they are tested, a slice report lists them as not applicable.
- Secret scan (S1.11f1, CR-053): gitleaks 8.28.0 runs first in the CI job `build-and-test` over the history reachable from the checked-out commit and the working tree and fails on any
  finding; configuration `.gitleaks.toml` (default rules, exact-value allowances only). Run locally with the same binary: `gitleaks detect -c .gitleaks.toml --redact`.

## Front-end rules (spec 13 section 24.1, shortened; S1.12a, CR-063)
- Use only the design system (`web/packages/ui`). No other UI library without an ADR and the npm licence gate.
- Design tokens only (CSS variables from `web/packages/ui/tokens/tokens.json`): no raw colours, sizes, fonts or z-index.
- Logical CSS properties only (start/end, inline/block), never left/right. Every screen works in English and Urdu (RTL).
- No hard-coded user-facing text: messages in `web/packages/i18n/messages/{en,ur}.json` (ICU). Server texts are keys.
- Numbers, money and dates through `@erp/i18n` formatters; money is an exact decimal string, never a float.
- Keyboard first: accessible names, visible focus, no serious or critical axe finding. Loading, empty, error and
  permission-denied states on every screen. No token or personal data in browser storage.
- Stay within the budgets (shell under 300 KB, route chunks under 200 KB compressed); lazy-load module routes.
- Assets are bundled; nothing is fetched from another host. The content security policy allows no inline script or style.
- Texts and size (R-291, `docs/handoff/2026-11-24-shell-size.md`): only English core texts ship in the shell; the Urdu core catalogue and every screen's own texts are lazy
  catalogues (`registerMessages`, R-213), never in `en.json`/`ur.json`; a menu text is a core text. Keep the shell under 285 KB (`pnpm build` prints it). Never statically import a screen or
  its messages from navigation, modules or the shell; a new shared dependency that adds more than 3 KB to the shell: stop and report.

## Web commands (S1.12a)
Run from `web/` (Node 22, pnpm through corepack): `pnpm install --frozen-lockfile`, then `pnpm lint`, `pnpm typecheck`,
`pnpm test` (vitest), `pnpm contrast`, `pnpm build` (production build and size budgets), `pnpm build:e2e` (test build with
the component catalogue). npm licence gate (repository root): `python3 build/licence-gate.py --npm web`.
Browser tests (needs `pnpm build:e2e` first and PostgreSQL as above; Chromium of Playwright 1.63.0):
`dotnet test --project tests/Erp.IntegrationTests --no-build --filter-trait "Suite=WebE2E"` (`E2E_GREP` runs matching
scenarios only). Screenshots land in `web/apps/web/test-results/screenshots`; CI job `web` keeps them as an artifact.
The normal integration run leaves the browser tests out: `--filter-not-trait "Suite=TenantIsolation" --filter-not-trait "Suite=WebE2E"`,
so "all tests" with `dotnet test --solution Erp.sln` needs the web test build. Run the API host with the web application:
`Web__Root=web/apps/web/dist dotnet run --project src/Host/Erp.Host.Api --urls http://127.0.0.1:5080`.
Shell (S1.12b): each web module declares its screens in `web/apps/web/src/modules/<module>.ts` (path, label key, icon, menu group,
permission, feature); `navigation/screens.ts` decides licence → locked → permission → screen; who is signed in comes from
`GET /api/kernel/me` (`useShell()`, `useWritable()`). A later screen slice adds its component to its declaration. The browser tests'
control server also gives roles, adds companies, changes the licence and adds notifications (`e2e/support.ts` `server.*`).
List and form engine (S1.12c): `web/packages/engine` (`ListPage`, `FormPage`, `DataGrid`, `HistoryPanel`) makes screens from
`web/generated/metadata/<table>.json` and `validation/<table>.json`; see `web/apps/web/src/modules/kernel/branches.tsx`. A screen
declaration lists its `tables`, and `modules/labels.test.ts` fails until their Urdu labels are in `web/packages/i18n/labels/<module>.ur.json`.
Generated lists take `sort` (indexed columns) and `search` (code and name); saved views live in `cfg.saved_views` (`/api/cfg/saved-views`).
Approvals (S1.12d): `/approvals` (`web/apps/web/src/modules/kernel/approvals.tsx`) shows every registered document type's tasks and the pending
maker-checker requests; a module adds no screen work, only its `workflow.json` (fields, title, link). Decisions shown are the task's `context.actions`
from `GET /api/wf/tasks/{id}`; pending changes come from `GET /api/iam/maker-checker-requests/pending`. Browser tests start requests through the
control server (`server.route`, `server.request`, `server.delegate`, `server.heldSetting` in `e2e/support.ts`).

User console (S1.13a): `/admin/users` (`web/apps/web/src/modules/admin/users*.tsx`, API client `web/apps/web/src/api/users.ts`). Server views:
`GET /api/iam/user-overview`, `/api/iam/users/{id}/access`, `/api/iam/people-lookup` (`UserConsoleEndpoints.cs`, `UserConsoleService.cs`). A username never equals
another user's e-mail (trigger `tg_users_username_email_clash`, a rules.yaml `functions` entry: new rules never go in as design notes, the first migrations are frozen).
Browser tests: `server.licence({ usersLimit })` changes the named-user limit.

Persons (S1.20a): HR person services `src/Modules/Hrm/Erp.Hrm.Infrastructure/People/` (endpoints `Erp.Hrm.Api/People/PersonEndpoints.cs`, under `/api/hrm/persons`,
`/api/hrm/duplicates`, `/api/hrm/person-catalogue`); the generated writes of the seven person tables are closed (`api_actions: [read]`; S1.20b to d close the employment tables),
their actions are hand-written permissions in `Erp.Hrm.Infrastructure/Access/permissions.json`. A module holds a change for a second person through
`IHeldChanges` and an `IHeldChangeHandler` (Kernel.Contracts `Access/HeldChanges.cs`; example `PersonMergeHandler`). HR endpoints carry `HrmEndpointMetadata`
for the isolation suite (`HrmProbe`). Tests: `tests/Erp.IntegrationTests/People`.
Employments (S1.20b): HR employment services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Employments/` (endpoints `Erp.Hrm.Api/Employments/EmploymentEndpoints.cs` under
`/api/hrm/employments`); the events are the record and the assignment rows follow from them (`EmploymentTimeline`, `EmploymentApplier`); generated writes of employments,
assignments and events are closed. A later module answers the backdated change check by registering `IEmploymentChangeImpact` (Hrm.Contracts) and recalculates on
`hrm.employee_changed` from its `earliestDate`. Rule and function entries of rules.yaml for HR schemas are written to the HR migrations; generated lists of effective-dated
tables take `asOf`. Tests: `tests/Erp.IntegrationTests/Employments` (`EmploymentTestSupport.PlaceAsync`, `HireBody`).
Pay details (S1.20d): payment accounts `Erp.Hrm.Infrastructure/Employments/EmployeeBankAccountService.cs` (one write endpoint `POST /api/hrm/employments/{id}/bank-accounts` with a list of
add/change/end/remove, held for a second person while `hrm.bank_accounts.requires_approval` is on; handler `BankAccountChangeHandler`, rules `BankAccountPlanner`, pure IBAN and split rules
`Erp.Hrm.Application/Employments/PayDetailsRules.cs`) and statutory registrations `StatutoryRegistrationService.cs` (registrations only, no contribution rule). Numbers are always masked in lists;
full values only through the `/reveal` endpoints (access-logged). Tests: `tests/Erp.IntegrationTests/Employments/PayDetailsTests.cs` (each test makes its own IBAN: the duplicate account warning spans the tenant).

Policies (S1.23a): types in `<module>.Infrastructure/Access/policy-types.json` (HR: `probation`, `notice_period`; tests register `test_leave` and `test_benefit` in `AccessHarness`), catalogue
`Erp.Hrm.Application/Policies/PolicyTypeCatalog.cs`, parameter schema subset `PolicySchema.cs`, rules `PolicyRules.cs`; services `Erp.Hrm.Infrastructure/Policies/` (`PolicyService`, `PolicyWriter`,
`PolicyResolver`, approval handlers), endpoints `Erp.Hrm.Api/Policies/PolicyEndpoints.cs`. Every HR engine asks `IPolicyResolver` (Hrm.Contracts) and decides itself what "no policy" means; probation opens
from the `probation` policy (the S1.20 settings are gone). Assignments are activated as a set per type and company from a date (`/api/hrm/policy-assignment-sets/activate` with `basedOn`). Kernel
contracts `IOrgStructure` and `ICustomFieldCatalog` give unit subtrees and custom field definitions. Tests: `tests/Erp.IntegrationTests/Policies` (`PolicyTestSupport.ProbationAsync` for a company's probation), `tests/Erp.UnitTests/Policies`.
Attendance capture (S1.27a): all punches go through `IAttendanceEventStore` (`src/Modules/Hrm/Erp.Hrm.Infrastructure/Attendance/`; the generated writes of `hrm.attendance_events` are closed). Web, QR and kiosk punches come from `AttendanceCaptureService`
(endpoints `Erp.Hrm.Api/Attendance/AttendanceEndpoints.cs` under `/api/hrm/attendance`); the employee of a web or QR punch is the token user's own employment. Settings `hrm.att.*`; purge job `hrm.attendance_purge` (partitions ahead come from `kernel.partitions_ensure`).
Tests: `tests/Erp.IntegrationTests/Attendance`; web `web/apps/web/src/modules/hrm/attendance-*.tsx`.
Attendance devices (S1.27b): services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Devices/` (`DeviceService` registry and console reads, `DeviceMappingService` mapping with consent and removal tasks, `DevicePushService` signed push, `DeviceIngestion` the one way device punches enter through `IAttendanceEventStore`, `DeviceSyncJob` = job `hrm.device_sync`, `DeviceSeparationConsumer`), drivers behind `IAttendanceDeviceDriver` (Hrm.Contracts; `GenericPushDriver`, `ZkTecoDriver` with `ZkProtocol`, attendance commands only), endpoints `Erp.Hrm.Api/Attendance/DeviceEndpoints.cs` under `/api/hrm/attendance/{devices,device-maps,unmapped,punch-log}`; the generated writes of `hrm.attendance_devices`, `hrm.device_user_maps` and `hrm.unmapped_punches` are closed (permissions in `DevicePermissions`). The device secret lives only in the secret store (row holds a reference; never in an answer, log or audit entry); no template is ever read, stored or logged (driver types have no place for one). Settings `hrm.att.biometric_enabled` (off by default; consent date required to map a device user), `hrm.att.device_offline_minutes`, `hrm.att.device_pull_minutes`. Tests: `tests/Erp.IntegrationTests/Attendance/DeviceTests.cs` with `FakeZkDevice` (an in-process device model), `tests/Erp.UnitTests/Attendance/DeviceUnitTests.cs`; web `web/apps/web/src/modules/hrm/devices.tsx` (`/time/devices`).
API clients and keys (S1.27c): service `src/Platform/Erp.Kernel.Infrastructure/Access/ApiClientService.cs` (create, list, rotate, revoke, usage; keys `client_id.secret`, secret shown once, Argon2id hash only), `ApiClientRuntime.cs` (key authenticator, meter, held-change handlers, daily job `kernel.api_client_expiry`, `AddKernelApiClients`), `ApiUsageRecorder.cs` (rate windows and usage counted per host, added to `iam.api_client_windows` and `iam.api_client_usage` every minute); the `ApiKey` scheme and gate in `Erp.Kernel.Api/Access/ApiKeyAuthentication.cs` (a key reaches only endpoints marked `ApiClientEndpointMetadata(permission)` whose permission is a scope, never `/api/iam`; the access engine gives it exactly its scopes through `ApiClientContext`); endpoints `/api/iam/api-clients*` (`ApiClientEndpoints.cs`), permissions `iam.api_clients.read` and `.manage`. A permission can be a scope only when its manifest entry says `"apiClient": true` (`iam.permissions.is_api_client`; first: `hrm.attendance_devices.push`). Settings `iam.api_client.rotation_grace_minutes`, `iam.api_client.expiry_notice_days`, `itg.api.tenant_rate_per_minute`; host settings `Network:TrustedProxies` (caller address from `X-Forwarded-For`) and `Api:UsageFlushMilliseconds` (`docs/runbooks/api-clients.md`). Tests: `tests/Erp.IntegrationTests/ApiClients`, `tests/Erp.UnitTests/Access/ApiClientUnitTests.cs`, `Tenancy/Isolation/ApiClientProbe.cs`; a test names the caller address in `X-Test-Remote-Address` (`TestRemoteAddressFilter` of `AccessHarness`); web `web/apps/web/src/modules/admin/api-clients.tsx` (texts `packages/i18n/messages/apiClients.{en,ur}.json`, lazy). Handoff `docs/handoff/2026-11-25-S1.27c.md`.

Shifts and rosters (S1.28a): services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Attendance/` (`ShiftService`, `RosterService*.cs`, `ShiftPolicyReader`; pure rules `Erp.Hrm.Application/Attendance/ShiftRules.cs`, `WeeklyOffPattern.cs`, `RosterChecks.cs`), endpoints `Erp.Hrm.Api/Attendance/RosterEndpoints.cs`
(`/api/hrm/shifts`, `/api/hrm/rosters`, `/api/hrm/employments/{id}/weekly-off`); the generated writes of `hrm.shifts`, `hrm.rosters` and `hrm.roster_lines` are closed (hand-written permissions in `permissions.json`). Weekly-off days, grace minutes and the
optional minimum rest come from the `shift` policy type (`policy-types.json`, read through `IPolicyResolver` by `ShiftPolicyReader`); a shift changed from a date is a new `hrm.shifts` row (a roster line names the row, a service writes the version in force
on each day); publishing writes `hrm.roster.published` once per person. Tests: `tests/Erp.IntegrationTests/Rosters`, `tests/Erp.UnitTests/Attendance/ShiftUnitTests.cs`; screens and the Hijri, optional-holiday and seasonal parts are S1.28b.

Attendance engine (S1.29a): pure rules `src/Modules/Hrm/Erp.Hrm.Application/Attendance/` (`AttendancePolicy.cs` the `attendance` policy type's parameters and check, `DayRules.cs` plan, pairing, overnight ownership, classification and the explanation as keys and values), services `Erp.Hrm.Infrastructure/Attendance/` (`AttendanceDayProcessor` one employment and range, writes a new day row version only when the result changes and keeps exceptions in step; `AttendanceEngineReaders.cs` approved leave and duty, policy, attendance period, re-queue; `AttendanceProcessJob.cs` job `hrm.attendance_process` and consumer `hrm.attendance_reprocess`; `AttendanceDayService` the endpoints' service), endpoints `Erp.Hrm.Api/Attendance/AttendanceDayEndpoints.cs` (`/api/hrm/employments/{id}/attendance-days[/process|/{date}/explain]`, `/api/hrm/attendance/exceptions`). Generated writes of `hrm.attendance_days`, `hrm.attendance_exceptions` and `hrm.overtime_entries` are closed; a day row is never changed or deleted (`hrm.tg_attendance_days_versions`), only marked `superseded_at` by a newer one, so readers take `superseded_at is null` for the current result. No number has a default: a day without an `attendance` policy is not processed. The plan of each day is `IEffectiveShiftReader` (S1.28b: roster with season times, weekly off, calendar holiday), whose read part `EffectiveShiftReader` both hosts register (the worker also registers `IHolidayCalendars`). Approved leave and duty come through `IApprovedLeaveDays` / `IApprovedDutyDays`; a change that touches processed days calls `IAttendanceReprocessing.Requeue` (Hrm.Contracts). Tests: `tests/Erp.UnitTests/Attendance/AttendanceEngineUnitTests.cs` (the scenario table), `tests/Erp.IntegrationTests/Attendance/AttendanceEngineTests.cs` (job through `JobRig` with leave, duty and lock doubles in `rig.Worker(extra: ...)`).
Attendance requests (S1.30a): requests are made by `Erp.Hrm.Infrastructure/Attendance/AttendanceRequestService.cs` (endpoints `Erp.Hrm.Api/Attendance/AttendanceRequestEndpoints.cs`: `POST /api/hrm/attendance/regularization-requests` and `/duty-requests`; the generated writes of `hrm.regularization_requests` and `hrm.duty_requests` are closed, reads stay generated; permissions `hrm.regularization_requests.create` and `hrm.duty_requests.create`, who may be asked for is the data scope, `created_by` is the acting user). Document types `hrm.regularization` and `hrm.duty_request` (`workflow.json`, line manager then HR Admin); their ends are `RegularizationHandler` (writes the correction punch through `IAttendanceEventStore` in the deciding transaction and re-queues the day) and `DutyRequestHandler`. Each duty kind's "counts as present" is a flag of the `attendance` policy (`AttendancePolicy.CountsAsPresent`). A locked date is refused (`IAttendancePeriodLock`). The exception queue takes `unitId` and `minAgeDays`. Web `web/apps/web/src/modules/hrm/{requests,requests-forms,exceptions}.tsx` (texts `packages/i18n/messages/requests.{en,ur}.json`, lazy). Tests: `tests/Erp.IntegrationTests/Attendance/AttendanceRequestTests.cs`, `tests/Erp.UnitTests/Attendance/AttendanceRequestUnitTests.cs`, `requests.test.tsx`. Handoff `docs/handoff/2026-11-25-S1.30a.md`.

Attendance dashboard, reports and proof files (S1.30b): services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Attendance/Reports/` (`AttendanceDashboardService` one classification of everyone in scope for today, so counts equal lists; pure rules `Erp.Hrm.Application/Attendance/DashboardRules.cs`;
`AttendanceReportService` with `ReportDef<T>` per report over the read-only views `hrm.rpt_att_*` (rules.yaml `functions`, slice S1.30b; row classes `ReportRows.cs` mirror view columns, none has a pay or salary member); `AttendanceReportExportReader` one `IExportRowReader` per report, export type `hrm.rpt_att_<code>`),
endpoints `Erp.Hrm.Api/Attendance/AttendanceReportEndpoints.cs` (`/api/hrm/attendance/dashboard[/people]`, `/reports[/{code}]`), permissions `hrm.attendance_dashboard.read` and `hrm.attendance_reports.read` (rows by the data scope of the grant on the underlying table, applied on the view's rows with a `ScopeTarget` of the report's own).
A new report is a view entry in rules.yaml (expand-only), a row class, a `ReportDef` line and a code in `AttendanceReportCodes`. Proof files: `RegularizationAttachmentOwner` and `DutyRequestAttachmentOwner` (`Attendance/AttendanceRequestHandlers.cs`), `file_ids` filled by the request handlers at decision. Setting `hrm.att.dashboard_refresh_seconds` (default 60; the screen polls).
Tests: `tests/Erp.IntegrationTests/Attendance/Attendance{Dashboard,Report,ProofFiles,ReportExport,ReportPerformance}Tests.cs` with `AttendanceReportSupport.cs` (`ReportOrg`: company, HR, hire, roster, punch, process; the harness serves a file store and `ForLoadAsync` gives a customer for the 10,000-employee test), `tests/Erp.UnitTests/Attendance/AttendanceReportUnitTests.cs`; web `web/apps/web/src/modules/hrm/{dashboard,reports,team}.tsx`.

Lateness, waivers and overtime (S1.29b): pure rules `src/Modules/Hrm/Erp.Hrm.Application/Attendance/LatenessAndOvertime.cs` (monthly penalty plan, overtime minutes, caps, comp-off days) and the new `attendance` policy parameters `latePenalty`, `earlyPenalty`, `overtime` (`AttendancePolicy.cs`, no defaults); the engine's follow-up `Erp.Hrm.Infrastructure/Attendance/AttendanceConsequences.cs` (in the processor's transaction: overtime entries follow each written day, penalties are planned per calendar month; leave through `Leave/LeavePenaltyUsage.cs`, comp-off through the event `hrm.attendance.comp_off_earned`), requests `AttendanceConsequenceService.cs` (endpoints `Erp.Hrm.Api/Attendance/AttendanceConsequenceEndpoints.cs`: claim, pre-approval request, waiver; permissions `hrm.overtime_entries.submit`, `hrm.attendance_penalties.waive`), workflow ends and payroll readers `AttendanceConsequenceHandlers.cs` (document types `hrm.overtime`, `hrm.attendance_penalty_waiver`, routed by the field `line_manager`; `IOvertimeInputs`, `ILatenessDeductions` in Hrm.Contracts for S1.35). Table `hrm.attendance_penalties` (generated writes closed). Tests: `tests/Erp.IntegrationTests/Attendance/AttendanceConsequenceTests.cs`, `tests/Erp.UnitTests/Attendance/LatenessOvertimeUnitTests.cs`. Handoff `docs/handoff/2026-11-25-S1.29b.md`.

Attendance period lock (S1.31): the real `IAttendancePeriodLock` (Kernel.Contracts, version 2: `IsLockedAsync`, `LockAsync(PeriodLockRequest, tx?)`, `ReopenAsync(payPeriodId, reason, PeriodReopenApproval, tx?)`) is `AttendancePeriodLocks` (`src/Modules/Hrm/Erp.Hrm.Infrastructure/Attendance/Locking/`; registered once by `AddAttendancePeriodLock`, which attendance and leave call); payroll runs are asked through `IPayRunStates` (default `PayRunTableStates` over `hrm.pay_runs`, replaced by S1.35/S1.38). Console and adjustments: `AttendanceLockService`, `AttendanceAdjustmentService` (`AdjustmentPlanner`: locked days old and corrected, next open period `AttendancePeriodQueries.NextOpenAsync`), handlers `PeriodLockHandler`, `PeriodReopenHandler`, `AttendanceAdjustmentHandler` (document types `hrm.attendance_period_lock`, `hrm.attendance_period_reopen`, `hrm.attendance_adjustment`), payroll reader `IAttendanceAdjustments` (Hrm.Contracts), readiness `AttendanceLockedCheck`; endpoints `Erp.Hrm.Api/Attendance/AttendanceLockEndpoints.cs` (`/api/hrm/attendance/periods[/{id}[/lock-request|reopen-request|late-events]]`, `/api/hrm/attendance/adjustments[/impact|/{id}]`); events `hrm.attendance.locked`, `.reopened`, `.adjustment_approved`. The database refuses changes to a locked period's day results, penalties, counted leave days, payable overtime, approved regularizations and leave usage, usage reversal and encashment (rules.yaml S1.31; accruals and other entitlement postings still post, R-146); a posting payroll reads whose date is locked is dated with `AttendancePeriodQueries.OpenDateAsync`. A test locks through the contract (`InCustomerScopeAsync`) or, by SQL, sets status, `locked_at`, `lock_kind` and `locked_by` together. S1.31's migrations sort as a second part (generator `PlacedAsPart`). Tests: `tests/Erp.IntegrationTests/Attendance/AttendanceLockTests.cs`, `tests/Erp.UnitTests/Attendance/AttendanceLockUnitTests.cs`; web `web/apps/web/src/modules/hrm/periods.tsx` (`/time/periods`, `/time/adjustments`; texts `packages/i18n/messages/periods.{en,ur}.json`, lazy).

Holidays, optional holidays and seasonal timing (S1.28b): HR reads holiday calendars only through the kernel contract `IHolidayCalendars` (`Erp.Kernel.Infrastructure/Org/HolidayCalendars.cs`); `HolidayService` (`Erp.Hrm.Infrastructure/Attendance/`) adds the Hijri date (`HijriDates`, .NET Umm al-Qura moved by `hrm.att.hijri_offset_days`, display only) and keeps `hrm.optional_holiday_choices` (limit `hrm.att.optional_holidays_per_year`, no default; cut-off `hrm.att.optional_holiday_cutoff_days`), endpoints `Erp.Hrm.Api/Attendance/HolidayEndpoints.cs` (`/api/hrm/holidays`, `/employments/{id}/holidays`, `/employments/{id}/optional-holidays`, `/shifts/effective`). The policy type `seasonal_timing` (`policy-types.json`, rules `SeasonalTiming.cs`, check `SeasonalTimingCheck`) changes the times of a day, never the shift row; `EffectiveShiftService` (also `IEffectiveShiftReader` for the day processing of S1.29) answers published roster, then weekly off policy, then holiday, then none, with reasons. Tests: `tests/Erp.IntegrationTests/Rosters/HolidayTests.cs`, `tests/Erp.UnitTests/Attendance/SeasonalUnitTests.cs`; web `web/apps/web/src/modules/hrm/{shifts,rosters,optional-holidays}.tsx` (texts `packages/i18n/messages/rosters.{en,ur}.json`; shell budget 299.8 of 300 KB, R-267).

Labels, option lists and custom fields (S1.15b): services `src/Platform/Erp.Kernel.Infrastructure/Metadata/` (`LabelAdministration`, `OptionListAdministration`, `CustomFieldAdministration`, `CustomFieldValidator`), endpoints `Erp.Kernel.Api/Metadata/MetadataEndpoints.cs`
(`/api/cfg/label-overrides`, `/api/cfg/option-lists`, `/api/cfg/custom-fields`, form read `/api/kernel/custom-fields/{table}`), pure value rules `Erp.Kernel.Application/Metadata/CustomFieldRules.cs`. Every write path of a table with the `cust` trait
must call `ICustomFieldValidator`: the generator does it for generated create and update; a hand-written write (HR person and hire services, later imports and employee screens) calls it itself after `FieldShaping.MergeCustom` and holds the result until the save is done
(it holds the lock of unique fields). Tests: `tests/Erp.IntegrationTests/Metadata`, `tests/Erp.UnitTests/Metadata`; web `web/packages/engine/src/custom.tsx` and `web/apps/web/src/modules/admin/{labels,option-lists,custom-fields}.tsx`.

Numbering and approval routes (S1.15c): screens `web/apps/web/src/modules/admin/numbering*.ts(x)` (`/settings/numbering`: per company the scheme of each numbered document, the next number worked out in the screen by `numbering-model.ts`, change before first use, "retire and replace" after it, void report) and `routes*.ts(x)` (`/settings/approval-routes`: versions with the requests running on each, step-list editor with condition builder, check, activate); clients `web/apps/web/src/api/numbering.ts` and `routes.ts`; screen texts in `packages/i18n/messages/{numbering,routes}.{en,ur}.json` (lazy, R-213). The only server change is `runningInstances` on the versions of `GET /api/wf/definitions/{id}`. Tests: `numbering*.test.ts(x)`, `routes*.test.ts(x)`, browser scenarios `e2e/numbering-routes.spec.ts`, `WorkflowAdministrationTests` (running count).

Pay set-up (S1.34a): pay group and calendar services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/` (`PayGroupService`, `PayCalendarService`, readiness `PayReadiness.cs` with the registry `Access/pay-readiness.json`, reminder job `PayCutoffReminderJob`; pure period rules `Erp.Hrm.Application/Payroll/PayPeriodRules.cs`), endpoints `Erp.Hrm.Api/Payroll/PayEndpoints.cs` (`/api/hrm/pay-groups`, `/api/hrm/pay-periods`, `/api/hrm/pay-calendar`);
the generated writes of `hrm.pay_groups` and `hrm.pay_periods` are closed and their hand-written permissions are in `permissions.json`. A new readiness item is a line in `pay-readiness.json` plus a class implementing `IPayReadinessCheck` with the same code, registered in `PayServices.AddHrmPayrollApi`; an item without a check shows "not available", never passed.
`payGroupId` is an assignment field of employment events (never edited directly). Tests: `tests/Erp.IntegrationTests/PaySetup`, `tests/Erp.UnitTests/Payroll`; web `web/apps/web/src/modules/payroll/` (pay groups by the engine, calendar and readiness screen, texts `packages/i18n/messages/pay.{en,ur}.json`).

Components, structures and compensation (S1.34b): services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/` (`PayComponentService` with versions, `SalaryStructureService` over `StructurePlanner`, `CompensationService` over `CompensationPlanner`, held-change handlers `StructureChangeHandler` and `CompensationChangeHandler`, shared `PayHeldChanges`); pure rules `Erp.Hrm.Application/Payroll/ComponentRules.cs` and the name-checking `FormulaValidator` (contract `IFormulaValidator` in Hrm.Contracts: names exist, no cycle, never evaluated: S1.35 completes the grammar); endpoints in `PayEndpoints.cs` (`/api/hrm/pay-components`, `/pay-formulas/check`, `/salary-structures`, `/employments/{id}/compensation`); the generated writes of the six tables are closed and their hand-written permissions (plus `hrm.pay.compensation.read`, `hrm.pay.change.approve`) are in `permissions.json`. A revision is a new `hrm.compensation_assignments` row plus an employment event of kind `salary_revision` (recorded only here; the employment catalogue lists its reasons) and the event `hrm.compensation.changed`; triggers refuse any change of a row a revision has ended, of its lines, and any line added to it (the row in force is written by the service only; the audit coverage test forbids locking it further). The held plan is sealed with the customer's data key (`PayHeldChanges.Seal`/`Open`), never kept readable in the kernel's request table. Baseline roles: `payroll_officer` reads salary-class fields, `payroll_manager` edits them and approves (`hrm.pay.change.approve`; two managers are maker and checker). While setting `hrm.pay.change_approval` is on (default) a structure's components or assign rule and every compensation change wait for a second person (kinds `hrm.salary_structure.change`, `hrm.compensation.change`). Bonus definitions are the policy type `bonus` (`policy-types.json`); statutory flags, tables and tax labels are free codes of the pack, no statutory value is stored. Tests: `tests/Erp.IntegrationTests/PaySetup/PayCompensationTests.cs` (rig: `RigAsync(approval)` gives a payroll officer, an approver and an HR administrator in a company of its own), `tests/Erp.UnitTests/Payroll/PayComponentRulesTests.cs`.
Payroll engine (S1.35a): pure rules `src/Modules/Hrm/Erp.Hrm.Application/Payroll/` (`FormulaLanguage.cs` the one parser and evaluator of formulas, shared with `FormulaValidator`; `PayEngine.cs` the calculation, a pure function of a `PaySnapshot` and the registered `IStatutoryCalculator`s; `PaySnapshot.cs` the snapshot with its canonical JSON, SHA-256 and `gzip-base64-v1` storage; `PayRounding.cs`), services `Erp.Hrm.Infrastructure/Payroll/Engine/` (`PayRunService` create, calculate: `IAttendancePeriodLock.LockAsync(period, run)` first, then batches of `hrm.pay.chunk_size` each in one transaction; `PaySnapshotBuilder` reads a batch; `PayInputProviders.cs` the providers attendance, overtime, lateness, adjustments, pay_inputs; `PayInputService` one-time inputs), endpoints in `Erp.Hrm.Api/Payroll/PayEndpoints.cs` (`/api/hrm/pay-runs[/{id}/calculate|summary|results]`, `/api/hrm/pay-inputs[/{id}/cancel]`, `/api/hrm/pay-input-names`); contracts `Erp.Hrm.Contracts/Payroll/PayEngineContracts.cs` (`IPayInputProvider` with `PayInputNameSet`, `IStatutoryCalculator`, `PayInputNames`, `PayRunEvents`, `PayRunPermissions`). A later input provider or statutory calculator registers itself next to the engine's (`PayEngineServices.AddHrmPayrollEngine`); a component is statutory when its version's flags hold `statutory: true`, and without its calculator the employee is incomplete (never zero). Generated writes of the six engine tables are closed; the database refuses any change to a locked run's employees, results, lines and traces (`ck_pay_run_locked`, rules.yaml S1.35a). No statutory value in code. Tests: `tests/Erp.UnitTests/Payroll/PayEngineUnitTests.cs` (worked examples, test-only calculators), `tests/Erp.IntegrationTests/PayRuns/PayEngineTests.cs`. Part b (S1.35b): `POST .../calculate` locks first, then queues the job `hrm.payroll_calculate` (`Engine/PayrollCalculateJob.cs`) in lanes (`hrm.pay.max_parallel_chunks`) through the kernel contract `IJobRequests` and answers 202; each lane's chunks (`Engine/PayCalculator.cs`: `NextAsync`, `ChunkAsync`, `FinishAsync`) commit results, lines, traces and the checkpoint together; the scope's HR context is pointed at the chunk's connection, so input providers and calculators read in it. A result's trace (`PayTraceDocument`, `hrm.pay_traces`, `GET /api/hrm/pay-results/{id}/trace` with `hrm.pay.trace.read` and the salary class) is canonical JSON with `resultHash`. Recalculation `POST .../recalculate` marks employees `included` and replaces their unlocked results as new row versions (the change log keeps the history); `cancel-calculation` stops the lanes at their next chunk; the summary shows `calculation` progress and `incomplete` problems. Tests run the job through `PayRunRig` (`tests/Erp.IntegrationTests/PayRuns/PayRunSupport.cs`: `AskAsync`, `RunJobsAsync`, `HashesAsync`, `PauseGate` to stop a chunk and kill a worker); the 1,000-employee performance test is `[Trait("Suite", "Performance")]` (`ERP_PAY_PERF_EMPLOYEES=10000` for the measured run, `docs/performance/S1.35b-payroll-calculation.md`).

Leave (S1.32a): services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Leave/` (`LeaveTypeService`, `LeaveLedgerService` with balances, `LeaveRecomputeService`; `EntitlementPlanner` and `AccrualPoster` shared by the jobs `hrm.leave_accrual` and `hrm.leave_recompute`; pure rules `Erp.Hrm.Application/Leave/` `LeavePolicy.cs`, `EntitlementRules.cs`), endpoints `Erp.Hrm.Api/Leave/LeaveEndpoints.cs`
(`/api/hrm/leave-types`, `/api/hrm/employments/{id}/leave-ledger|leave-balances|leave-recompute`, `/api/hrm/leave-ledger/{id}/reverse`, `/api/hrm/my/leave-balances`); generated writes of leave types and ledger closed (requests and year-end runs close in S1.32b). One `leave` policy holds the rules of each type it lists (no defaults, AS-4); a policy type may add checks beyond its schema with `IPolicyParameterCheck`.
Ledger entries are only added (reversal negates one entry exactly, database rule); every write takes the employment-and-type lock (`LeaveLedgerStore.LockAsync`). `IAttendancePeriodLock` (Kernel.Contracts) is answered by `LockedPeriodReader` until S1.31. Tests: `tests/Erp.IntegrationTests/Leave`, `tests/Erp.UnitTests/Leave` (jobs run through `JobRig`; the period-lock double is put in with `rig.Worker(extra: ...)`).

Leave requests and year-end (S1.32b): services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Leave/` (`LeaveRequestService` with `LeaveRequestPlanner` (day plan from `IEffectiveShiftReader`, every check, the balance with waiting requests and expiring leave), `LeaveRequestHandlers.cs` (workflow outcomes of `hrm.leave_request` and `hrm.leave_cancellation`, file owner `hrm.leave_requests`), `LeaveRequestStore.cs` (usage, reversal, status of the days, re-queue), `LeaveYearEnd.cs` (job `hrm.leave_year_end`, confirm/rollback, held kind `hrm.leave_year_end.confirm`), `LeaveFeeds.cs` (`ILeaveDeductions`, `ILeaveEncashments`, consumer `hrm.leave_comp_off`, job `hrm.leave_expiry`), `LeaveTransfers.cs` (consumer `hrm.leave_transfer`, mapping), `LeaveTypePackHandler` (pack object `leave_type`)); pure rules `Erp.Hrm.Application/Leave/LeaveRequestRules.cs` (day counting, sandwich, checks) and `LeaveLots.cs` (expiry, year-end split); endpoints in `LeaveEndpoints.cs` (`/api/hrm/leave-requests[/preview|/{id}/draft|submit|cancel|change|details]`, `/api/hrm/leave-year-end-runs/{id}/confirm|rollback`, `/api/hrm/employments/{id}/leave-transfer`). Generated writes of the request, request day and year-end tables are closed. A request is numbered when saved (`INumberAllocator.AssignAsync`); a waiting or returned one is withdrawn through `/api/wf/instances/{id}/withdraw`; a closed leave year takes no entry. Both leave routes approve their first step by the request's `line_manager` field (the employee's manager, not the applier's: R-305); expiring lots are carried across the year-end with their own expiry (`LeaveLots`, `YearEndLot`). Tests: `tests/Erp.IntegrationTests/Leave/LeaveRequestTests.cs` (company date from the harness clock in Asia/Karachi; `InCustomerScopeAsync` for the in-process contracts; outbox events delivered with `EventDispatcher` through `JobRig`), `tests/Erp.UnitTests/Leave/LeaveRequestUnitTests.cs`.

Packs (S1.23b): format, signing and catalogue `src/Platform/Erp.Kernel.Infrastructure/Packs/` (`PackManifest`, `PackArchive`, `PackCatalog`), installer `PackInstaller` (keeps the customer's changes, found by comparing each object with
what the installer left; conflicts with both values; retire, never delete), pack manager `PackManager` (endpoints `Erp.Kernel.Api/Packs/PackEndpoints.cs` under `/api/cfg/packs`, held kind `cfg.pack.change`
while `cfg.packs.requires_approval` is on). Each module handles its own object types (`IPackObjectHandler`, Kernel.Contracts `Packs/PackContracts.cs`): kernel `KernelPackHandlers`, HR `HrmPackHandlers` (policies per company of the
pack's country); a host that installs packs registers every module's handlers. Operator commands `pack build|sign|publish|list`, `tenant provision --packs` (runbook `docs/runbooks/tenant-operations.md`); pack sources in `packs/<id>/`.
Tests: `tests/Erp.IntegrationTests/Packs` (`PackTestSupport` builds, signs and publishes test packs with the fixture's pack key), `tests/Erp.UnitTests/Packs`; web `web/apps/web/src/modules/admin/packs.tsx`.

Positions, strength and chart (S1.22a, S1.22b): position, grade, budget and exception services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Positions/` (`PositionService`, `StrengthGuard`, `StrengthReportService`, `OrgChartService` over `StrengthData`, `OrgStructureCoordination.cs` with the unit-use guard and the `org.unit_moved` consumer; endpoints `Erp.Hrm.Api/Positions/PositionEndpoints.cs`: `/api/hrm/positions`, `/strength-report`, `/org-chart`, all under `hrm.positions.read` for reads). A unit is switched off only when every `IOrgUnitUseGuard` (Kernel.Contracts/Org) agrees: `OrgUnitUseInterceptor` asks on the EF save of the generated unit API; a new hand-written unit writer must ask the guards itself. A module prints its own HTML to PDF through `IPrintedPages` (Kernel.Contracts/Documents). Web `web/apps/web/src/modules/hr/` (`positions.tsx`, `position-form.tsx`, `strength.tsx`, `position-chart*.ts(x)`, `position-picker.tsx` for the employee change dialog), texts `packages/i18n/messages/positions.{en,ur}.json` (lazy; the five menu texts are in the core files, shell budget 299.0 of 300 KB, R-272). Tests: `tests/Erp.IntegrationTests/Positions`, `tests/Erp.UnitTests/People/StrengthUnitTests.cs`, `web/apps/web/src/modules/hr/positions.test.tsx`.

Exports (S1.16b): services `src/Platform/Erp.Kernel.Infrastructure/Itg/` (`ExportService` asks and lists, `ExportRunJob` makes the file as the requester, `ExportExpireJob`, `ExportFiles` file-store keeper, `ExportChangeHandler` held exports, `ExportWriters` CSV and Excel with the watermark and formula neutralising), endpoints `Erp.Kernel.Api/Itg/ExportEndpoints.cs` under `/api/itg/exports`
(allowed in read-only and locked states). A list is exportable when it has an `IExportRowReader` (Kernel.Contracts `Itg/ExportContracts.cs`): the generator emits one nested in every generated endpoints class (kernel and HR) so it uses the list's own filter, sort, search, scope and field security; a hand-written list adds its own reader
(`AuditExportReader`, `UserExportReader`) and registers it in both hosts (`AddKernelExportEngine`). Settings `itg.export.*`; permissions `itg.exports.run` and `itg.exports.approve`. Web: `web/packages/engine/src/ExportButton.tsx` (a generated list shows it when its screen passes `canExport`; other screens use `ExportButton`), centre `web/apps/web/src/modules/admin/exports.tsx`, texts `packages/i18n/messages/exports.{en,ur}.json`.
Tests: `tests/Erp.IntegrationTests/ExportCentre`, `tests/Erp.UnitTests/Itg/ExportUnitTests.cs`, `web/apps/web/src/modules/admin/exports.test.tsx`, browser scenarios `e2e/exports.spec.ts`.

Operations screens (S1.16c): job centre `web/apps/web/src/modules/admin/jobs*.tsx` (`/admin/jobs`, tabs runs, messages = notification log, health; lazy texts `packages/i18n/messages/ops.{en,ur}.json`, client `api/ops.ts`),
licence and usage page `admin/licence.tsx` (`/settings/licence`, answers when locked). Server additions: `GET /api/jobs/system-health` (`SystemHealthService`: files not scanned, storage, database size, this customer's last backup and restore drill) and `GET /api/ntf/deliveries/daily`;
message text of `identity.*`, `payroll.*`, `.payslip` and `.salary` e-mails is withheld in `GET /api/ntf/deliveries/{id}` (GHR-06). Job-centre texts are lazy (R-213); the notification log and system health are also menu entries of their own (`/admin/jobs/messages`, `/admin/jobs/health`). Tests: `web/apps/web/src/modules/admin/ops.test.tsx`, `e2e/ops.spec.ts`.

Loans and advances (S1.41): types, applications, payout, receipts and reports `src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/Loan*.cs` (endpoints `Erp.Hrm.Api/Payroll/LoanEndpoints.cs` under `/api/hrm/loan-types`, `/loans`, `/loan-reports`; the generated writes of the four loan tables are closed,
permissions in `permissions.json`); pure rules `Erp.Hrm.Application/Payroll/LoanRules.cs` (`LoanSchedule.Build` none/flat/reducing with the last installment absorbing the remainder, `LoanEligibility`, `LoanPolicy` for the policy type `loan`, no default numbers). The approval is document type
`hrm.loan_application` (line manager by the field `line_manager`, guarantor by `guarantor`, then role `finance_approver`; `LoanApplicationHandler` builds the installments on approval); a repayment received outside payroll is a held change (`LoanReceiptHandler`). Recovery: the payroll input provider `loans`
(`LoanInputProvider`) gives the due installments as amounts of the type's deduction component and stores the result line on each installment; `ILoanRecoveryPosting` (Hrm.Contracts) writes the ledger, marks them `deducted` and publishes `hrm.loan.installment_recovered` when a run locks (S1.38 calls it);
`IOutstandingLoans` is the contract of clearance and final settlement. The loan ledger `hrm.loan_transactions` is append-only (a database rule) and its balance never goes below zero (trigger). Tests: `tests/Erp.IntegrationTests/Loans`, `tests/Erp.UnitTests/Payroll/LoanUnitTests.cs`; web `web/apps/web/src/modules/payroll/loan*.tsx` (texts `packages/i18n/messages/loans.{en,ur}.json`, lazy). Handoff `docs/handoff/2026-11-26-S1.41.md`.

Employee document vault (S1.24a): services `src/Modules/Hrm/Erp.Hrm.Infrastructure/Documents/` (`DocumentVaultService` entries, requests, hand-in, verify, reject, remove and the document types; `VaultAccess` who sees what: read permission and data scope, then the type's field class through field security with a hand-written catalogue of the classes `personal` and `restricted`, and "HR only" types; `EmployeeDocumentAttachmentOwner` the file owner `hrm.employee_documents` using the same answer; `DocumentJobs.cs` jobs `hrm.document_expiry_reminders` and `hrm.document_requests_due`; pure rules `Erp.Hrm.Application/Documents/VaultRules.cs`), endpoints `Erp.Hrm.Api/Documents/DocumentEndpoints.cs` (`/api/hrm/documents`, `/document-requests`, `/document-types`); the generated writes of `hrm.employee_documents` are closed (permissions in `permissions.json`). A document type is an item of the system option list `hrm.document_types` shipped in `Access/option-lists.json` (kernel `OptionListSetup`, read through `IOptionListReader`; attributes `category`, `expires`, `reminderDays`, `fieldClass`, `hrOnly`); a module adds its own lists the same way. A file is attached through `/api/doc/attachments` (owner type `hrm.employee_documents`, `IsSensitive` true) and then handed in; `IRecordFiles.CurrentDetailsAsync` gives the file's kind, size, sensitive flag and scan state. Settings `hrm.documents.*` (`max_mb` 10, `allowed_types` pdf, jpeg, png, `reminder_days` 60, 30, 7, `expiry_audience`, `overdue_repeat_days`). Each reminder interval goes once per expiry date (`hrm.expiry_reminders`). Tests: `tests/Erp.IntegrationTests/Vault` (namespace `Erp.IntegrationTests.Vault`, notification counts use the entry in the link because HR roles receive other tests' events), `tests/Erp.UnitTests/Documents/VaultUnitTests.cs`; web `web/apps/web/src/modules/hrm/{documents,documents-forms,my-documents}.tsx` (texts `packages/i18n/messages/documents.{en,ur}.json`, lazy; client `api/vault.ts`), browser scenarios `e2e/documents.spec.ts` (shard 1). Handoff `docs/handoff/2026-11-30-S1.24a.md`.
Forms (S1.48a): form designer and responses `src/Modules/Hrm/Erp.Hrm.Infrastructure/Forms/` (`FormService` forms and versions, `FormResponseService` responses and the contract `IFormResponseService` (Hrm.Contracts/Forms), `FormResponseHandler` the sign-off's end; pure rules `Erp.Hrm.Application/Forms/FormRules.cs`: schema, role visibility, answer checks, weighted score in decimal), endpoints `Erp.Hrm.Api/Forms/FormEndpoints.cs` (`/api/hrm/forms`, `/form-versions`, `/form-responses`); the generated writes of the three form tables are closed and their generated reads are HR's (every section). A version's `schema` names the roles (employee, manager, hr) of each section: a reader sees only their role's sections (employee never the manager's), and a person reviewed by another sees that response only once signed off. A published version and a locked response are immutable by database trigger (rules.yaml S1.48). Document type `hrm.form_response` (line manager of the subject by `line_manager`; the author never signs off, so a manager's own response goes to HR). Tests: `tests/Erp.IntegrationTests/Forms`, `tests/Erp.UnitTests/Forms`; screens are S1.48b.

## Where things are
Specs: `docs/specs`. Decisions: `docs/decisions`. ADRs: `docs/adr`. Registers: `docs/registers`.
Slices: `docs/slices`. Handoff notes: `docs/handoff`.
