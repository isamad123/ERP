# Review of R-578: narrow control-plane login of the worker host (`cp_worker`), PR #223

Fresh independent review, class B (permissions and tenancy). Reviewer: review session, Opus 5.5, high effort, 2026-12-08.
Scope: the PR diff (`origin/main...claude/r578-worker-login`, head `27fb296`), the slice file `docs/slices/R-578-narrow-worker-login.md`,
finding 8 of `docs/reviews/S1.53b-review.md` (R-578) and the files the diff touches. The author's report and handoff were read only after the
code was checked against the worker's own statements.

## Verdict
The code change is correct and does what the slice asks: the worker host's control-plane login is narrowed to exactly the statements the
worker runs, the removed rights are refused, no migration file, no tenancy change, no weakened test. **No high finding. One medium finding**:
the security record now says "Pass" without a note, and the slice, handoff and R-591 (then numbered R-585) claim more than the change gives, because the worker
still opens the whole secret store, which holds the database server's administrator password. That is a wording fix (row 2.16, a new R
number, three sentences), not a code fix. Three low findings. Safe to merge once the medium finding is fixed or ruled on.

**Update 2026-12-08 (same reviewer, on request):** M1's wording is fixed on this branch (status below). While reserving its number,
a second medium finding appeared, **M2**: `main` has since used R-585 and R-586 for other work, so this PR's numbers clashed. **M2 is fixed**
(same day, at the product owner's request): the branch is rebased on `main` and its numbers are now R-591 to R-593 (see M2's status).

| Level | Count | Open |
|---|---|---|
| High | 0 | 0 |
| Medium | 2 | 0 |
| Low | 3 | 0 (fixed 2026-12-08, see each) |

## How it was checked
1. **Every control-plane statement the worker can reach**, found independently from the code, not from the slice's list: every class that takes
   `ControlPlaneOptions` (`grep -rln ControlPlaneOptions src`), narrowed to those the worker host composes (`WorkerHost.Configure`: no
   `AddPackManager`, no backup, no provisioning, no platform console; the escalation runner with `ControlPlaneOptions` is only the migrator's
   `workflow escalate`, the worker runs escalation as job `kernel.workflow_escalate`). Statements found and the right each needs:

   | Worker code | Statement on `cp` | Covered by `WorkerGrants` |
   |---|---|---|
   | `ServedTenants.ListAsync` (job worker, event dispatcher), `TenantDirectory`, `TenantHosts` (e-mail link host, anchors) | select on `tenants`, `tenant_databases`, `tenant_domains`, `db_clusters`, `entitlements`, `tenant_module_versions` | yes, select |
   | `LicenceMaintenance.RunAsync` | `select ... for update` and `update cp.entitlements set status, state_since, updated_at, updated_by, row_version`; `select signature, signing_key_id`; `select max(occurred_at) from cp.license_events` | yes: column update (also satisfies `for update`), select |
   | `EntitlementApplier` licence-event insert (state change, limit-event copies) | `insert into cp.license_events` | yes |
   | `UsageMeters.RecordAsync` | `insert ... on conflict (tenant_id, meter_key, period) do update set value, as_of, updated_at, updated_by, row_version` | yes: insert, select (conflict target), column update of exactly those five |
   | `LicenceService.UsageAsync` | select `cp.usage_meters` | yes |
   | `ControlPlaneAdmin.ActorAsync` (anchor job) | `select id, email, role from cp.platform_users where ... not is_deleted and status = 'active'` | yes: the five columns |
   | `AnchorPublisher` | `insert into cp.audit_anchors ... on conflict (tenant_id, day) do nothing`; select `last_hash` | yes (no update needed for `do nothing`) |
   | `PlatformAudit` | `insert into cp.platform_audit (...)` without `returning` | yes, insert only |
   | `AuditVerifier` (job `kernel.audit_verify`) | select `cp.audit_anchors` join `cp.tenants` | yes |
   | `TenantProvisioner.OpenTenantAsync(secrets, tenant, kind)` (anchors, licence) | none on `cp` (reads the resolved tenant and the secret store) | n/a |

   No control-plane table has a sequence, identity column, row-level policy or a trigger that writes elsewhere (the only triggers are the
   append-only refusals, which fire only on update, delete and truncate the worker cannot do anyway). Nothing reachable needs a right the list
   does not give; nothing in the list is unused.
2. **The removed rights are refused**: `WorkerLoginTests.R578_NFR_09_...` tries 32 statements (customer suspend, entitlement claims, dates,
   signature, insert and delete, anchors, licence events, usage and platform audit rewritten or removed, sign-in tables, schema history,
   catalogues, truncate, create table, alter table, create role) and expects 42501 for each; PostgreSQL checks privileges before execution,
   so the `where false` forms are real checks. `R578_migrate_gives_cp_worker_exactly_its_list_again_...` pins the table-level rights and the
   column-level update rights by `information_schema` and proves a hand-added right is removed by the next `migrate`.
3. **Every job still works**: `JobRig` and the worker start-up test (`HrContractRegistrationTests`) now build the worker on a login that is a
   member of `cp_worker` only, so every job test in the four integration shards ran on the narrow rights. The licence tests that construct
   `LicenceMaintenance` directly were moved to `fx.WorkerOptions`. The tests that still construct `AnchorPublisher` with `fx.Options` are the
   migrator's operator path (`audit anchors-publish`), which keeps the owner login by design.
4. **Rules of CLAUDE.md**: no migration file added or edited (grants are code, as for `cp_api` and `cp_console`); no `tenant_id`, no change to
   tenant resolution, no endpoint (the isolation suite is untouched and green); existing tests are changed only in the connection they use,
   none skipped, removed or weakened; the three new tests carry `[Trait("Requirement", "R-578")]`; no secret (the test password
   `cp-worker-test` is a fixture constant for a throw-away login; the installer generates real ones with `openssl rand`); SQL built from
   constants only.
5. **CI** on `27fb296`: every check green (`build-and-test`, `dotnet-checks`, four `dotnet-integration` shards with 2,059 tests passed,
   `tenant-isolation` and its six shards, `web`, `web-checks`, five `web-e2e` shards).
6. **Local run** (see Evidence below).

## Findings

### M1. Medium: row 2.16 now says "Pass" with no note, but the worker still holds the server administrator's password
`docs/security/release-1.0-review.md` row 2.16; `docs/slices/R-578-narrow-worker-login.md` Goal; `docs/handoff/2026-12-08-R-578.md`;
`docs/registers/risks-and-changes.md` R-578 and R-591 (first numbered R-585); `build/release/install.sh:127-131` (`common()`), `:159-163`; `src/Host/Erp.Host.Worker/WorkerHost.cs:67`.

**What is wrong.** Finding 8's failure scenario was "a defect ... that leads to SQL **or code execution** in the worker". The slice's goal
says that after this change such a defect "cannot change customers, clusters, signing keys, platform users, entitlement claims or the audit
record", and row 2.16 drops its note and reads "Pass". That holds for the worker's database login, but the worker host is also given the whole
encrypted secret store: `common()` writes `ERP_SECRETS_FILE` and `ERP_SECRETS_KEY` into `worker.env`, and `WorkerHost.Configure` opens it
(`EncryptedFileSecretStore.FromSettings`). `cluster add` stores the server administrator's credential in that same store
(`ControlPlaneAdmin.AddClusterAsync`: `secrets.PutAsync("cluster/" + name + "/admin", ...)`; `install.sh:105` passes `ERP_PG_ADMIN_PASSWORD`).
The worker never needs that secret (no worker path reads `admin_secret_ref`'s secret; it legitimately needs each customer's `owner` secret for
`LicenceMaintenance`, which is customer-side and out of scope).

**Failure scenario.** Code execution in the worker (a parser defect in an IMAP, mail or device reply) reads `cluster/<name>/admin` from the
store with the key it already has, connects to the server that holds the control-plane database as its administrator and changes any
`cp` row, signing key or platform user, or creates roles: the same outcome finding 8 described, while the security review now tells the
product owner the item passes without qualification. A defect limited to SQL in the worker's own control-plane statements is, correctly,
now contained.

**Recommended fix (wording, no code).** Row 2.16 "Pass, note": the worker's control-plane login is narrow (R-591); the worker and API hosts
still open the whole secret store, which holds the server administrator credential, so code execution in either host is not contained by the
database logins; a new R number for 1.1 (recommendation: a host-scoped secret store, the worker's without `cluster/*/admin`; the API needs
it only for the platform console's provisioning and backup, `PlatformOperations`). Say the same in one sentence in the slice, the handoff and
R-591, and in the `worker.env` comment of `install.sh` ("nothing else" is true of the database login only).

**Status: fixed 2026-12-08** (commits `Reserve R-590 ...` and `R-578 review M1: ...` on this branch). New risk **R-590** (Open, product owner,
1.1) with the recommendation above; row 2.16 "Pass, note (R-590)" with the note, and the summary paragraph of the security review says why;
R-591 names the limit; the slice's "Out of scope", the handoff's "Open" and the `worker.env` comment of `install.sh` say it in one sentence
each (`bash -n build/release/install.sh` passes). No code, test or setting changed.

### M2. Medium: this PR's R-585 to R-587 clash with numbers `main` has used since
`docs/registers/risks-and-changes.md` (reservation line and rows R-585 to R-587), `CLAUDE.md`, the slice file, the handoff, the security
review, the go-live checklist and the runbooks of this branch.

**What is wrong.** PR #224 (R-571, merged to `main` as `a376dac` after this branch was cut) added rows **R-585** (evidence of R-571) and
**R-586** (a load-scenario risk). This branch uses R-585 (the build), R-586 (worker grants risk) and R-587 (upgrade risk). Both also sit
inside the block R-580 to R-589 that `main` reserved earlier for the audit session (`claude/r10-config-audit`, CR-131).

**Failure scenario.** The branch merges into `main` with no text conflict (`git merge-tree` of `origin/main` and this branch is clean,
2026-12-08), so the register would hold two different rows numbered R-585 and two numbered R-586, and every reference to them (CLAUDE.md,
row 2.16, the go-live checklist, the handoffs) would be ambiguous. Nothing in CI checks for it.

**Recommended fix.** Reserve three free numbers (R-591 to R-593: R-590 is now this review's, nothing above it is used or reserved on `main`
or the open branches) in a small commit, renumber this branch's R-585 to R-587 to them in every file of the diff, then rebase on `main`. This
is a register conflict between lanes, so CLAUDE.md sends it to the product owner or the coordinator if it is not treated as mechanical.
**Status: fixed 2026-12-08** (product owner: "renumber to R-591 to R-593 and rebase on main"). The branch is rebased on `main` (`a376dac`,
no conflict); the reservation is renumbered in its own commit; every reference this branch added to R-585, R-586 and R-587 is now R-591,
R-592 and R-593 (21 references in CLAUDE.md, the register, the security review, the slice file and the handoff; only lines this branch added
were changed, so `main`'s own rows R-585 and R-586 of R-571 are untouched). Afterwards no line this branch adds outside this review names
R-585 to R-587; this review keeps the old numbers only where it tells what happened. Commit messages of the branch still say R-585: history
is not rewritten for them.

### L1. Low: re-running `install.sh` does not fix an existing `erp_cp_worker`, though the runbook says it "does both"
`build/release/install.sh:80-89` (`login`), `:115`; `docs/runbooks/tenant-operations.md` (the R-578 paragraph).

**What is wrong.** `login` creates the role only when it does not exist; it never sets the password or adds the `in role cp_worker`
membership of an existing one. The runbook offers two ways for an existing installation: create the login by hand, "or run
`deploy/install.sh` again with `ERP_CP_WORKER_PASSWORD` set (or `--generate-keys yes`), which does both".

**Failure scenario.** An operator starts the manual way (creates `erp_cp_worker` with one password, or without the membership), then
re-runs `install.sh` with a generated `ERP_CP_WORKER_PASSWORD`: `worker.env` gets a password the server does not hold (worker cannot
connect), or a login without the role (every job refused). Fails closed, so low; the same `login` behaviour already applies to `erp_cp_api`.

**Recommended fix.** Either have `login` (for the hosts' logins) set the password and grant the membership when the role exists, or say in
the runbook that the two ways must not be mixed and how to check (`\du erp_cp_worker`).

**Status: fixed 2026-12-08** (branch `claude/r578-low-findings`). `install.sh` has `host_login` for the hosts' logins (`erp_cp_api`,
`erp_cp_worker`, `erp_cp_console`): it creates the login when missing and otherwise sets its password from the settings file and adds the group
role when it is missing (the owner login keeps `login`, unchanged). Checked by hand against PostgreSQL 16 (new login; password changed and role
revoked by hand, then repaired; a third run changes nothing) and by two new steps of the release install test (`install-test.sh` steps 10 and 11:
the worker's login is damaged by hand, `install.sh` runs again, the login connects with `worker.env`'s password and is in `cp_worker`). The runbook
now says a second run repairs an existing login.

### L2. Low: a worker started on the owner login gives no sign of it
`src/Host/Erp.Host.Worker/WorkerHost.cs:64-66`; ruling Q3; R-593.

**What is wrong.** Q3 rules that the worker does not refuse the owner login, so an installation can upgrade before it moves. Nothing tells the
operator afterwards that it still runs on the owner login: R-593's only check is a manual `grep` in the go-live checklist, and an upgraded
installation does not repeat the go-live checklist.

**Recommended fix (optional).** At start, one warning in the worker's log (and, if cheap, a line in system health) when its control-plane
login has `CREATEROLE`, superuser, or owns schema `cp`. Does not change Q3.

**Status: fixed 2026-12-08** (log only; the system-health line was not added: the worker's login is not visible to the API host that serves
system health, so it would need a new table or setting, which is not "cheap"). `ControlPlaneLoginCheck.InspectAsync`
(`src/Platform/Erp.Kernel.Infrastructure/ControlPlane/Platform/ControlPlaneLoginCheck.cs`, read only) and the worker's start-up service
`ControlPlaneLoginCheckService` (`src/Host/Erp.Host.Worker/WorkerLoops.cs`, registered first in `Program.cs`): a warning naming the login and
what makes it broad, with the runbook to follow, or one information line that the login is narrow; a failed check is logged and never stops the
worker (Q3 unchanged). Test `WorkerLoginTests.R578_L2_the_login_check_names_a_login_broader_than_cp_worker` (owner login reported broad with a
warning, the `cp_worker` login narrow with no warning); install test step 10 finds the narrow line in the real worker's log.

### L3. Low: the "exactly the list" test pins only table rights and column update rights
`tests/Erp.IntegrationTests/Tenancy/WorkerLoginTests.cs` (`R578_migrate_gives_cp_worker_exactly_its_list_again_...`).

**What is wrong.** The test adds two table-level rights by hand and checks they go. It does not add a column-level right by hand (for example
`grant update (claims) on cp.entitlements`), and its column query is filtered to `privilege_type = 'UPDATE'`, so a column-level `SELECT` or
`INSERT` beyond the five `platform_users` columns would not be noticed. PostgreSQL documents that revoking a table right also revokes the
column rights, so the code is right today; the test does not prove it.

**Recommended fix.** Add a hand-added column right to the reset test and compare all column privileges (every type) with the expected set.

**Status: fixed 2026-12-08.** The reset test also adds `update (claims, signature)` on `cp.entitlements`, `select (display_name)` on
`cp.platform_users` and `insert (status)` on `cp.tenants` by hand, compares the column rights of every kind with the exact expected list, and
compares what the worker's own login can really do on every `cp` table (`has_table_privilege`, so a right through PUBLIC or another role counts
too) with the table-wide list. Shown to bite by two temporary changes of `ControlPlaneAdmin.cs`, both undone: without the `revoke all` the test
fails (`cp.platform_credentials:SELECT` left over); with an extra `insert (status)` on `cp.tenants` in `WorkerGrants` it fails at
`tenants.INSERT:status`, which the old test, filtered to update rights, would have let through.

## Not findings (checked)
- `revoke all` then the grants in one transaction: catalog changes are transactional, so a running worker never sees the role without rights;
  `revoke all on all tables` also removes column rights (PostgreSQL behaviour), and there are no `cp` sequences.
- `select ... for update` on `cp.entitlements` needs update on at least one column: given by the column grant.
- `on conflict ... do update` on `cp.usage_meters` touches exactly the five granted columns; `on conflict do nothing` on anchors needs no update.
- Role creation race between fixtures or provisionings on one server: `EnsureNoLoginRolesAsync` already ignores the duplicate (R-028).
- `cp_worker` is server-wide; on a server with several control-plane databases each `migrate` grants `connect` on its own database only.
- The worker's customer-side logins (owner for `meta.local_entitlement`, `app_rw` for jobs) are unchanged and out of scope, as the slice says.
- R-574 and R-575 untouched; no decision, data design, contract or FR-XM rule changed.

## Evidence
- CI on `27fb296`: all checks `success` (`gh api repos/isamad123/erp/commits/27fb296.../check-runs`); integration shard totals 1,312 + 416 +
  179 + 152 = 2,059 passed, 0 failed.
- Local, PostgreSQL 16 (`ERP_TEST_PG`), branch head `27fb296`, `dotnet build Erp.sln -v q`: succeeded, then
  - `--filter-class Erp.IntegrationTests.Tenancy.WorkerLoginTests`: 3 total, 3 succeeded;
  - `--filter-namespace Erp.IntegrationTests.Jobs` (every worker job through `JobRig` on `cp_worker`): 26 total, 26 succeeded;
  - `--filter-namespace Erp.IntegrationTests.Entitlements` (licence refresh, activation, limit-event copies, concurrent refreshes on `cp_worker`): 21 total, 21 succeeded.
- PostgreSQL behaviour relied on in "Not findings": `grant update (b)` on a probe table, then `revoke all on all tables in schema ...`:
  `information_schema.column_privileges` 1 row before, 0 after.
- M1 facts: `build/release/install.sh` `common()` (lines 127-131) writes `ERP_SECRETS_FILE` and `ERP_SECRETS_KEY` into every host file, the
  worker's included; `WorkerHost.cs:67` opens the store; `ControlPlaneAdmin.AddClusterAsync` stores `cluster/<name>/admin`; `install.sh:105`
  registers the cluster with `ERP_PG_ADMIN_PASSWORD`.
