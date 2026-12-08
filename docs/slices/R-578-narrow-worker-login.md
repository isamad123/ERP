# R-578 Narrow control-plane login of the worker host (`cp_worker`)
Status: APPROVED. The product owner approved the fix of R-578 on 2026-12-08 (coordinator's line); every recommendation below is the ruling (standing ruling CR-083). No separate slice file existed; this file is written by the build session from R-578 and `docs/reviews/S1.53b-review.md` finding 8.
Class: B (permissions and tenancy)        Model: **Opus 5.5, high effort**; fresh Opus review of the diff before merge (`docs/reviews/R-578-review.md`); one part.
Reserved numbers: R-591 to R-593 (no CR: no decision, data design, published contract or FR-XM rule changes; the grant is expand-only).
Requirements (all release 1.0, already built; this slice narrows the rights they run with, not what they do): NFR-05 (security), NFR-09 (multi-tenancy isolation), FR-KRN-TEN-03 (only explicit control-plane operations cross customers), spec 03 sections 3.6 and 3.7 (least-privilege logins), FR-KRN-AUD (anchors copied to the control plane).
Decisions: D-02, D-39, D-47. Not touched: R-574 and R-575 (deferred past the first customer).
Read: CLAUDE.md, R-578, `docs/reviews/S1.53b-review.md` finding 8, `ControlPlaneAdmin.cs` (roles `cp_api`, `cp_console`), `WorkerHost.cs`, `build/release/install.sh`, `docs/runbooks/tenant-operations.md`.

## Goal
The worker host connects to the control plane with a login that can do exactly what its jobs need and nothing else, so a defect in a job that reads outside input (mail, IMAP, device replies) cannot change customers, clusters, signing keys, platform users, entitlement claims or the audit record.

## Build
1. **Role `cp_worker`** (group role, no login), created and granted by `migrate` exactly as `cp_api` and `cp_console` (`ControlPlaneAdmin.WorkerRole`, `WorkerGrants`; grants are code, not a migration file, as for the other two roles: the control-plane migrations are generated from the data design and hold no grants). Rights, from a reading of every control-plane statement the worker host can reach (`ServedTenants`, `TenantDirectory`, `TenantHosts`, `LicenceResolver`, `LicenceMaintenance`, `UsageMeters`, `AnchorPublisher`, `AuditAnchorCopies`, `PlatformAudit`, `ControlPlaneAdmin.ActorAsync`):
   - read: `cp.tenants`, `cp.tenant_domains`, `cp.tenant_databases`, `cp.db_clusters`, `cp.tenant_module_versions`, `cp.signing_keys`, `cp.entitlements`, `cp.license_events`, `cp.usage_meters`, `cp.audit_anchors`;
   - read of `cp.platform_users` limited to the columns that name the acting platform user (`id`, `email`, `role`, `status`, `is_deleted`);
   - write: `cp.entitlements` only the licence state columns (`status`, `state_since`, `updated_at`, `updated_by`, `row_version`; never claims, dates or signature; no insert); `cp.license_events` insert; `cp.usage_meters` insert and update of the reading columns (`value`, `as_of`, `updated_at`, `updated_by`, `row_version`); `cp.audit_anchors` insert; `cp.platform_audit` insert;
   - nothing else: no delete, no truncate, no DDL, no `CREATEROLE`, no other table (`cp.schema_history`, `cp.platform_*` sign-in tables, `cp.platform_requests`, `cp.pack_catalog`, `cp.module_catalog`).
2. **Install and runbooks.** `install.sh` creates the login `erp_cp_worker` in role `cp_worker` (password `ERP_CP_WORKER_PASSWORD`, generated like the others) and writes it into `worker.env`; the profiles name the new setting; `docs/runbooks/tenant-operations.md` and `release-and-install.md` say how an existing installation moves its worker to the new login.
3. **Tests (cite R-578).** (a) The worker composition of every job test runs with a login in `cp_worker` (`JobRig`), so the whole job suite proves the worker still runs all its jobs; (b) a focused test runs the control-plane jobs (licence refresh with an activation and a state change, usage readings, limit-event copies, audit anchors, audit verify, e-mail host lookup) through the worker with that login; (c) a test proves the login cannot do what was removed (suspend a customer, change an entitlement's claims, insert an entitlement, delete or rewrite anchors, audit or licence events, read sign-in tables, create a role or a table).
4. **Records.** R-578 closed with the evidence; the security review row 2.16 updated; handoff note; contracts and data design unchanged.

## Acceptance
- `migrate` creates `cp_worker` and its grants, and running it twice changes nothing.
- Every job test passes with the worker on the `cp_worker` login; the refused operations answer "permission denied" (42501).
- Full checks of CLAUDE.md green, tenant-isolation suite included.

## Out of scope
The customer-side logins the worker uses (unchanged), the migrator's owner login (it needs `CREATEROLE`), R-574 and R-575. The secret store the hosts open: it still holds the server administrator's credential, so this slice contains a defect in the worker's own control-plane SQL, not code execution in the worker (R-590, review finding M1).

## Questions (recommendations are rulings, CR-083)
- Q1 Grants in code or as a migration file? **Recommendation: code**, beside `cp_api` and `cp_console`: the control-plane migrations are generated from the data design and carry no grants; `migrate` re-applies the grants every run, so an upgrade needs no new file.
- Q2 Column-level grants? **Recommendation: yes** for the three tables the worker updates and for `cp.platform_users`, so the worker can change a licence's state but never its claims or signature, and reads no more of a platform user than the actor lookup needs.
- Q3 Should the worker refuse to start with the owner login? **Recommendation: no** in this slice (an existing installation must be able to upgrade before it moves the login); the runbook and the go-live checklist name the move.
