# Runbook: control plane, customers and migrations (S1.03)

Operator commands run from the migrator host (`Erp.Host.Migrator`); the web console is `docs/runbooks/platform-console.md` (S1.17a).
Every command is recorded in `cp.platform_audit`. Since S1.17a (R-037) a command that changes customers or entitlements needs
`--as <platform e-mail> --otp <current authenticator code>` of a platform user whose role allows it (marked `[as]` in `M help`; S1.53b, R-541: the `tenant` commands name the customer with `--code`, so their authenticator code is always `--otp`; elsewhere `--code` is still accepted;
the examples below leave the two options out for brevity). The set-up and read commands are recorded against `ERP_PLATFORM_ACTOR`.

## Settings (environment variables only; never in the repository)

| Variable | Meaning |
| --- | --- |
| `ERP_CONTROL_PLANE` | Connection string of the control-plane database |
| `ERP_SECRETS_FILE`, `ERP_SECRETS_KEY` | Encrypted secret store file and its key (base64 of 32 random bytes: `openssl rand -base64 32`): the customers' database passwords, the console's login on each database server and the platform's keys. The hosts open it |
| `ERP_OPERATOR_SECRETS_FILE`, `ERP_OPERATOR_SECRETS_KEY` | **The operator's own store and key (X2, R-3340):** the credentials of the database servers' administrators. Only these commands read it, as root; never put either into the settings of a host |
| `ERP_PLATFORM_ADMIN_EMAIL`, `ERP_PLATFORM_ADMIN_NAME` | First platform admin, created by `migrate` if missing |
| `ERP_PLATFORM_ADMIN2_EMAIL`, `ERP_PLATFORM_ADMIN2_NAME` | Second platform admin, another person; created by `migrate` only while fewer than two are active (R-3471) |
| `ERP_PLATFORM_ACTOR` | Platform user the command runs as (defaults to the admin) |
| `ERP_CLUSTER_ADMIN_PASSWORD` | Only for `cluster add` |
| `ERP_BACKUP_KEY` | Backup encryption key (base64 of 32 bytes); see tenant-backup-restore.md |
| `ERP_BACKUP_FOLDER` | The folder of the product's backups; `migrate` and `installation mark` write the installation's mark into it (`customer-leaves.md`) |
| `ERP_MIGRATIONS_ROOT` | Optional; defaults to the migration files shipped next to the executable |
| `ERP_TEMPLATES_ROOT` | Optional; folder of the edition templates for `entitlement draft` (defaults to `EntitlementTemplates` next to the executable) |

The API host reads `ConnectionStrings__ControlPlane`, `ERP_SECRETS_FILE`, `ERP_SECRETS_KEY`, `Auth__Issuer`, `Auth__Audience`
and optionally `Tenancy__StatementTimeoutSeconds` (30), `Tenancy__HostCacheSeconds` (30) and `Tenancy__MaxPoolSizePerTenant` (20).
Every `Tenancy__HostCacheSeconds` the API reloads the list of registered host names; a request for any other host is answered
404 without a database query (S1.03 review finding 3). A host added by provisioning is served within that time.

**Control-plane login of the API (S1.03 review finding 11).** Do not give the API the migrator's login. `M migrate` creates
the group role `cp_api` (no login). It may connect to the control-plane database and read `cp.tenants`,
`cp.tenant_domains`, `cp.tenant_databases`, `cp.db_clusters`, `cp.entitlements`, `cp.tenant_module_versions`,
`cp.usage_meters`, `cp.pack_catalog` and `cp.signing_keys` (the pack manager, S1.23b), and nothing else; since S1.17a it also
reads and writes the platform sign-in tables (`docs/runbooks/platform-console.md`). Create the API's login once, as a server administrator, and use it in
`ConnectionStrings__ControlPlane`:
`create role erp_cp_api login password '<from the vault>' in role cp_api;`
If the migrator's login cannot create roles, `migrate` skips the role. Then create it as an administrator:
`create role cp_api nologin;` and run `M migrate` again, which grants the rights.
**Control-plane login of the worker (R-578).** Do not give the worker host the migrator's (owner) login either. `M migrate` creates the group
role `cp_worker` (no login) and gives it exactly the worker's rights (`ControlPlaneAdmin.WorkerGrants`; every `migrate` takes away any other right of
the role and grants the list again): read `cp.tenants`, `cp.tenant_domains`, `cp.tenant_databases`, `cp.db_clusters`, `cp.tenant_module_versions`,
`cp.signing_keys`, `cp.entitlements`, `cp.license_events`, `cp.usage_meters`, `cp.audit_anchors` and the columns of `cp.platform_users` that name the
acting platform user; change only the state columns of `cp.entitlements` and the reading columns of `cp.usage_meters`; add rows to `cp.license_events`,
`cp.usage_meters`, `cp.audit_anchors` and `cp.platform_audit`. Nothing else: no delete, no other table, no schema change, no role. Create the worker's
login once, as a server administrator, and use it in the worker's `ERP_CONTROL_PLANE`:
`create role erp_cp_worker login password '<from the vault>' in role cp_worker;`
**An installation made before this change** (its `worker.env` names `erp_cp_owner`): run `M migrate` with the new release, create the login above, put it
in `ERP_CONTROL_PLANE` of `worker.env` (single-quoted) and restart the worker; or run `deploy/install.sh` again with `ERP_CP_WORKER_PASSWORD` set
(or `--generate-keys yes`), which does both, also when `erp_cp_worker` already exists: a second run sets its password from the settings file
and adds it to `cp_worker` if it is missing (the same for `erp_cp_api` and `erp_cp_console`). At start the worker logs which login it uses: a
warning "broader than the role cp_worker" means it still runs on the owner login (or another broad one) and must be moved as above. The migrator (`migrator.env`) keeps the owner login. If the migrator's login cannot create roles, create
`cp_worker` (`create role cp_worker nologin;`) as an administrator and run `M migrate` again.
Since S1.05 the API signs and checks access tokens with the ES256 keys in the secret store (created by `M migrate`); it
refuses to start when no key exists. `Auth__SigningPublicKeys__0` may add a further trusted public key (tests only).

`M` below stands for `dotnet Erp.Host.Migrator.dll`.

## One-time set-up
1. Create an empty control-plane database, then `M migrate` (applies the control-plane scripts, closes the database to
   other logins, creates the platform admin and the module catalogue). Since S1.11f2 each applied script is recorded with
   its checksum in `cp.schema_history`; a later run applies only new scripts and stops if a recorded one was changed. A
   control plane set up before S1.11f2 records all its scripts on its next `M migrate` (no action needed).
2. Register each PostgreSQL server: `ERP_CLUSTER_ADMIN_PASSWORD=... M cluster add --name pk-main --region pk-1 --host db1 --port 5432 --max-databases 200 --admin-user postgres`.
   The administrator login must be able to create roles and databases (a superuser in Release 1.0). Its credential goes into the operator's store. The same command makes the console's login
   on that server (`erp_console_<name>`: no superuser, may create customer databases and logins and reaches only the customers' own), whose password goes into the store of the hosts (X2, R-3340).
   `M cluster credentials` checks both for every server, repairs what is missing and takes an administrator's credential out of the hosts' store; `M migrate` does the same at its end. Of two different credentials (a password changed with an older release stands in the hosts' store only) it keeps the one the server
   takes; while the server takes neither, both stay where they are and the command says so (exit code 3). **The login of the server works on the server only (R-3771):** backups, restores, copies and moves work in a customer's database with that customer's own login.
   Running `cluster add` again with the same name updates the credential or capacity. It refuses to change the host or port
   of a cluster that holds customer databases, because that moves all of them. After they have really been moved, repeat
   with `--change-address yes`, then restart the API hosts (S1.03 review finding 6).
3. Register the public key that signs entitlements: `M signing-key add --key-id ent-2026-1 --public-key ent-public.pem`.
   The private key stays with the issuer, never on the platform.
4. `M migrate` also creates the first access-token signing key in the secret store (S1.05). Rotate it with
   `M auth-key rotate`, then restart the API hosts; the previous two keys keep validating tokens already issued
   (access tokens live 5 minutes, so a key can be dropped soon after a rotation).
   With more than one API host, restart them all within a few minutes: a host still on the old key list refuses tokens
   signed with the new key until it restarts (users may see a sign-in prompt in that window). Do rotations at a quiet
   time; a two-phase rotation without restarts is planned with the hosting slice (S1.05 review finding 8).

## HTTPS is required for browser sign-in (S1.12a review finding 6, R-070)
Serve every customer host over HTTPS, with a certificate the browsers trust. Reasons:
- The browser sign-in keeps its refresh token in a `Secure` cookie (`__Secure-erp_rt`, `__Secure-erp_td` for a remembered browser, and `__Secure-erp_kb`, the sealed mark of a browser used before).
  A browser drops a `Secure` cookie that arrives over plain HTTP (only `localhost` is exempt), so over plain HTTP a person can sign in
  but is signed out again after 5 minutes, when the first access token runs out.
- The host sends `Strict-Transport-Security` only on a request it sees as HTTPS. The host does not yet read forwarded headers, so when a
  proxy ends TLS in front of it the host sees plain HTTP and sends no such header. Until a hosting setting for trusted proxies exists
  (open question to the product owner, to be decided with the first on-premises installation work), the customer's proxy must add
  `Strict-Transport-Security: max-age=31536000` itself, and must pass the original host name through (the customer is found from it).

## Provision a customer (FR-KRN-TEN-02)
1. Issuer signs the entitlement (payload: `tenant`, `version`, `edition`, `effective_from`, `expires_at`, `claims`; the claims
   format is in `docs/registers/contracts.md`, S1.09b; `M entitlement draft` writes a payload to start from):
   `M entitlement sign --payload acme-payload.json --key-id ent-2026-1 --private-key ent-private.pem --out acme-entitlement.json`
2. `M tenant provision --code acme --name "Acme Textiles" --host acme.example.com --region pk-1 --country PK --currency PKR --size-profile sme --cluster pk-main --legal-name "Acme Textiles (Private) Limited" --admin-email hr.admin@acme.example --admin-name "Acme HR Admin" --entitlement acme-entitlement.json`

Steps: register → database (own logins, own database) → migrate (kernel + licensed modules) → entitlement (signature checked)
→ seed (country, currency, default company and branch, permission registry and baseline roles from the access manifests (S1.06), system user, invited first admin) → smoke_test →
activate. If a step fails the customer stays `provisioning` and the error is in `cp.platform_audit`; fix the cause and run the
same command again: it resumes and never duplicates anything. On an active customer it changes nothing.
Two runs for the same customer never work at once (S1.11f2, R-031): the second prints "another provisioning run of
<code> is in progress; waiting" and waits. When the first ends, the second stops (customer active) or resumes (first
run failed). Ctrl+C stops the wait without changing anything. Different customers never wait for each other. The lock is held by
one control-plane session for the whole run, so the migrator's `ERP_CONTROL_PLANE` connection must reach PostgreSQL
directly or through session pooling, never through transaction pooling (PgBouncer `pool_mode = transaction`). If that
session is ended during a run (server restart, a killed session), the run stops before its next step with "lost its
lock"; a step that was already running when the session ended still finishes first, so wait until that run has
stopped, then run the same command again to resume.
Resume with the same `--cluster`; another cluster is refused. A database of the customer's name that provisioning did
not create (another owner) stops the run (S1.03 review finding 12). Database passwords are sent to the server only as
SCRAM verifiers, so they never appear in a server log (finding 7). Host names must be DNS names; IP addresses are refused.

When provisioning finishes, the command prints the first administrator's **activation link** (valid 72 hours by default,
setting `iam.activation.token_hours`; works once). It is a secret: hand it to the customer privately. E-mail delivery comes
with S1.11. To issue a new link (the old one stops working): `M tenant admin-activation-link --code acme`.
Provisioning and `M migrate` also register the identity and access settings (`cfg.settings`, keys `iam.*`, rulings Q5, Q6, Q10), the permission catalogue and the baseline roles (S1.06; `migrate` adds new permissions only to baseline roles the customer never edited; since S1.81c it also takes from those roles a permission the shipped role excludes by name, and prints `REVIEW role <code> holds ...` for a role the customer edited or copied, and for every role except HR Admin that can open punch positions (`hrm.location_evidence.read`), whoever made it: tell its administrator, who removes the permission in the role console or keeps it on purpose; since G1 also `REVIEW role <code> lacks ...` for an edited or copied role without the rights its pages need, for example the notices: its administrator adds them or leaves them out on purpose), and
create the customer's field-encryption key in the secret store (`tenants/<code>/field-key-v1`). Back up the secret store:
without that key the customer's authenticator secrets cannot be read.
Since S1.08 they also register the numbering settings (`cfg.numbering.fiscal_year_start_month`, `org.time_zone`) and give
every company a default numbering scheme for every registered document type it has none of (person numbers once per
customer). A company added later gets its defaults at the next `migrate`, or on its first document. A scheme an
administrator retired is never re-created.

**Who maintains roles needs the business role for all companies (CR-210).** Adding permissions to a role, setting its data scopes or copying it is refused ("You cannot give access that you do not have yourself.")
to somebody who holds those permissions company by company, even for every company: give them the role once, for all companies.

**The same fields too (S1.84b).** An administrator whose own role hides or masks a field cannot make, copy, give or open a role that shows it for the same people. To make a masked role, set its field rules first, then its permissions, or copy a masked role.

**Then: two administrators, then the HR and payroll people (CR-210).** The first administrator invites a second person, who activates their account; the
vendor then runs `tenant admin-grant` (below) to make them an administrator. From then on one administrator gives a standard role (HR Admin, Payroll Manager,
Employee and so on) to somebody else and the other approves it in Approvals. Administrators never give such a role to themselves; an administrator who is also an
employee may be given `employee` by the other one, and sees their own records with it.
Without the vendor: while they are the only administrator, they can switch **Approval of sensitive role changes** (`iam.maker_checker.sensitive_roles`) off, give the
Tenant Admin role, and **switch it on again at once**: until then every other sensitive role change applies without a second person. Check that it is on before go-live. Where a second administrator left a short while
ago, such a change waits as long as a request does (R-3773); in a hurry the vendor names another administrator with `tenant admin-grant`, who approves it.
**For all companies (S1.94).** Both administrators need the role for all companies: only they change and approve what the companies share. While the customer has one company, the role for that company counts as well; before a
second company is added somebody must have it for all, else the company is refused. `migrate` prints `REVIEW administrators` for a customer with several companies and nobody for all: use `tenant admin-grant`.
A change nobody else could approve is refused when it is asked for, with this way out in the message.
**Files that send names (X3, R-3902).** `migrate` prints `REVIEW report schedule "<name>" (<list>)` or `REVIEW file exchange …` for every active one that was set up with names of people from an attendance or leave report or the muster roll. Such a file would need a reason, which nobody gives there, so from this release its files leave the name columns out by themselves and keep the employee number. Nothing stops. Tell whoever receives the files, above all when another system reads them by the position of the columns; saving the schedule or exchange once takes the names off its page and ends the line.

**Accounts with an end date (S1.94b).** `migrate` prints `REVIEW account <name> (<date>)` for every open account whose "Access ends on" date has passed: it no longer signs in, and the next daily run (`kernel.account_end`, 00:05), or the next contact of the person's phone, disables it; the phone then erases its data.
An administrator gives a later date first to whoever still needs the account. `REVIEW administrators: the access of every active tenant administrator has ended` means nobody there can sign in as one: `tenant admin-grant` removes the date. `REVIEW administrators: every active tenant administrator (or every one for all companies) has an end date` comes earlier, while they still work: the customer lets one of them stay without a date, or `tenant admin-grant` does it.
Every `employee` role needs the second administrator too, one request each, and a request expires after 7 days (`iam.maker_checker.expiry_days`): plan a large roll-out.

Customer codes are 2 to 30 lower-case letters or digits, starting with a letter (they become host, database and login names).

## Tenant admin recovery and override (S1.06-r1, CR-024)
Inside a customer, the Tenant Admin role always keeps Manage Roles and Assign Roles, cannot be archived, and the last
active tenant admin of all companies cannot lose it. When a customer is locked out anyway (or an administrator account is compromised),
a **platform Super Admin** (platform user with role `platform_admin`, named with `--as` and their authenticator's `--otp`) can act.
A reason is mandatory. Every run is recorded in `cp.platform_audit` and as an `iam.platform_admin_*` event in the
customer's database.
- `M tenant admin-role-repair --code acme --reason "..."`: restores the Tenant Admin role (un-archives or recreates it)
  and adds back its mandatory and shipped permissions. It never removes the customer's additions.
- `M tenant admin-grant --code acme --email person@acme.example --reason "..."`: gives that user the Tenant Admin role
  (all companies, from today). For an invited user, then issue `tenant admin-activation-link`.
- `M tenant admin-revoke --code acme --email person@acme.example --reason "..."`: ends that user's Tenant Admin role
  today and ends their sessions, even if they are the last tenant admin (it warns; then grant the role to someone
  else). Groups that still give them the role are listed: remove them from the group as well.

When a customer's Tenant Admin role lacks a mandatory permission (only a direct database edit can cause this),
`M migrate` adds it back if the customer never edited the role (the normal baseline top-up). Otherwise it prints a
WARNING and changes nothing: run `tenant admin-role-repair`.

## Audit chain: anchor copies and checks (S1.07, CR-027, rulings P3 and P5)

Every change-log entry of a customer is linked to the one before it by a SHA-256 hash; each day's last hash is that
day's anchor (`aud.chain_anchors`). Copy the anchors of finished days to the control plane once a day (a scheduled job
comes with S1.11; until then run it by hand or from the host's scheduler). A day counts as finished once the customer's
chain has an entry on a later day, or a full day after it ended (UTC), whichever comes first: until then an entry stamped
just before midnight can still land on it (review S1.07 finding 2). A day not yet finished is simply copied on a later run.

```bash
dotnet run --project src/Host/Erp.Host.Migrator -- audit anchors-publish                 # every customer
dotnet run --project src/Host/Erp.Host.Migrator -- audit anchors-publish --tenant <code> # one customer
```

A copy is written once and never changed. Exit code 3 and a line starting `CRITICAL` mean a customer's anchor differs
from the copy taken earlier: someone with database owner rights rewrote that day (or the customer went back to an older
backup, `tenant-backup-restore.md`). Exit code 4 and a line `NOT DONE` mean that customer's database could not be read; the
others were still copied. It is also a critical security event
in the customer's database (`aud.anchor_copy_mismatch`) and an entry in the platform audit. Treat it as a security
incident: keep the database as it is, take a backup for evidence, and check the PostgreSQL server log.

To check one customer's chain for a period (also available to auditors as `POST /api/aud/verify`):

```bash
dotnet run --project src/Host/Erp.Host.Migrator -- audit verify --tenant <code> --from 2026-11-01 --to 2026-11-16
```

Exit code 3 names the first broken row and the problem: `row_changed` (a row's values were changed), `link_broken` (a
row before it was removed or inserted), `anchor_mismatch`, `rows_missing`, `control_plane_mismatch` or `archive_unverified`
(a month removed from the live log whose archive file no longer verifies: treat it as a security incident, as below).

### Audit archives: removing archived months from the live log (S1.74a, FR-KRN-AUD-05, review H1)

The worker's daily job `kernel.audit_archive` writes each month older than `aud.retention.live_months` (default 120, never
fewer than 12) to an encrypted archive file on legal hold and verifies it. **The job never removes a month.** Removing
archived months from the live log is a platform operator's step, on the customer's database owner login:

```bash
Files__Store=local Files__Root=/var/erp/files \
dotnet run --project src/Host/Erp.Host.Migrator -- audit archive-drop --tenant <code> --as <email> --otp <code>
```

It needs `platform.tenants.lifecycle`. For each audit table, oldest month first, it reads the archive file again from the
file store, verifies it against the rows' hashes, the links and both copies of the day anchors, and only then asks the
database to drop the month. The database refuses (and the command prints why) an archive younger than a day, one whose
latest check failed, a month whose live rows differ from the archive, or a month with an earlier archived month still
live. Each removal is a **critical** security event `aud.archive_dropped` naming you. Exit code 3: a month due was not
removed; the reason is printed. The application login cannot remove a month at all.

Removed months are checked again by the job every 30 days; a failure is a critical security event
`aud.archive_unverified` and `audit verify` reports `archive_unverified` for that month. Keep the file store's backups:
the archive is then the only copy of those months.

**Clock synchronisation is required (CR-032, R-014).** Every application and database server must keep its clock
synchronised (NTP or chrony, SaaS and on-premises alike). The audit chain never goes back in time; an entry stamped more
than 5 minutes ahead of the database clock is stored at the database time and raises a warning security event
`aud.clock_ahead`. If you see that event, fix the server's clock synchronisation.

**Watch the PostgreSQL log (R-012).** Alert on `permission denied for table` or `append-only table` errors that name an
`aud.` table: someone tried to change audit rows outside the application.

What the application can and cannot see (ruling Q9): an attempt through the application to change or delete audit rows
is refused by the database and recorded as a critical security event (`aud.tamper_attempt`). An attempt made directly in
the database by its owner is not seen by the application: it shows in the PostgreSQL server log and is found by the
chain check and the anchor copies above.

## Migrate all customers (S1.03 build item 5)
`M migrate` (or `M migrate --tenant acme`). First it checks that this release can still read every stored current and
scheduled entitlement (S1.09b review, CR-057): if one fails the new key catalogue, it stops before changing any customer
and names each customer, version and reason (exit code 2). Do not deploy the API hosts of that release; fix the catalogue
or issue new entitlements first, because a host that cannot read an entitlement serves that customer as Locked.
Customers are migrated one at a time. A customer whose migration fails is put in
`maintenance` (its API answers 503 `errors.tenant.unavailable`) and the others continue; exit code 3 means at least one
failed. Fix and run again: customers in maintenance are retried. Every applied file is recorded with its checksum in the
customer's `meta.schema_history`; a file changed after it was applied is refused.

## Suspend and resume (FR-KRN-TEN-09, FR-ADM-PLT-11)
`M tenant suspend --code acme --reason "..."` and `M tenant resume --code acme --reason "..."`. Nothing is deleted. Since S1.09b
a suspended customer is served exactly as a locked licence: users can sign in, see the licence page and run the audit export;
everything else gets 403 `errors.tenant.locked`. API hosts apply the change within `Tenancy__HostCacheSeconds`.

## Entitlements and licence states (S1.09b; FR-ADM-PLT-03, FR-KRN-ENT-04, FR-KRN-ENT-06)
1. Draft the next version from an edition template (every template value is a placeholder until the product owner sets it):
   `M entitlement draft --edition business --tenant acme --from 2027-01-01 --to 2027-12-31 --out acme-v2.json`. Review every value.
2. The issuer signs it off-line: `M entitlement sign --payload acme-v2.json --key-id ent-2026-1 --private-key ent-private.pem --out acme-v2-signed.json`.
   The person who signs is not the operator who applies (ruling Q3).
3. Apply: `M entitlement apply --tenant acme --file acme-v2-signed.json`. Refused with the reason when the signing key is unknown,
   revoked or not valid, the signature does not match (file changed), the customer code differs, the version is not higher than
   the last one, the claims break the key catalogue, or the end date has passed. Newly licensed modules get their schema first.
   A start date of today or earlier (the customer's day) puts it in force at once, without downtime (API hosts within
   `Tenancy__HostCacheSeconds`); a future start date stores it as `scheduled` and it is in force from that day. A module no
   longer licensed keeps its schema and data; its endpoints answer 404 until it is licensed again.
4. History: `M entitlement history --tenant acme` (versions, statuses, dates, who applied).

States follow the end date (`expires_at` is the last licensed day) on the customer's day (`org.time_zone`): Active, Warning
(last 30 days), Grace (14 days after), Read-only (30 days), Locked; the periods can be set per contract in `claims.term`.
Read-only: sign-in, reading and export only. Locked: sign-in, licence page, capabilities and the audit export only. No state
deletes or hides data. The worker host's hourly job `kernel.licence_refresh` (S1.11a; see "Background jobs") records each change once (`cp.license_events`, the customer's security
events, outbox event `kernel.licence.state_changed` for the e-mails of S1.11), activates scheduled entitlements, takes the daily
usage readings and copies limit events. To run it at once: `M licence refresh [--tenant acme]` (exit code 3 if a customer failed).

Usage statement of a month: `M usage statement --tenant acme --month 202611` (each meter, its limit and percentage; the monthly
value is the highest daily reading, API calls the total).

## Approval escalation (S1.10b, FR-XM-32)
The worker host's job `kernel.workflow_escalate` runs approval escalation every minute (S1.11a) for every customer whose
access mode is full: an open approval task past its time limit (working days in the company's time zone,
weekly off days `org.weekly_off_days` and the company's public and religious holidays not counted) moves to the next level
(the approver's manager, else the step's escalation user or role), at most three levels; nothing is ever approved
automatically. A task with nobody above stays open and shows as overdue in `GET /api/wf/instances?overdue=true`. The first run
after upgrading gives open tasks created before S1.10b their time limit. To run it at once:
`M workflow escalate [--tenant acme]` (prints escalated, overdue and time limits set per customer; exit code 3 if a customer failed).
Modules that send documents for approval register their document types (and HR its approver directory) in the worker host as
in the API host; tasks of types the worker does not know are left alone.

## Background jobs and events (S1.11a, FR-KRN-JOB-01 to FR-KRN-JOB-06)
The worker host (`dotnet Erp.Host.Worker.dll`) runs the job scheduler and the event dispatcher for every active or suspended
customer whose database is ready. Run one or more workers; each run is taken under a lease, so it runs once, and a run whose
worker stops is taken over by another worker when its lease expires (it continues from its last checkpoint).
Settings (environment variables): `ERP_CONTROL_PLANE`, `ERP_SECRETS_FILE`, `ERP_SECRETS_KEY`, `ERP_PLATFORM_ACTOR` (the
platform user the daily audit-anchor copy acts as; without it that job fails with `errors.job.platform_actor_missing` and an
alert), `Jobs__Slots` (4 runs at once per worker), `Jobs__PerTenantSlots` (2 per customer), `Jobs__LeaseSeconds` (60),
`Jobs__PollMilliseconds` (2000), `Events__PollMilliseconds` (2000), `Events__BatchSize` (100), `Settings__RefreshMilliseconds`.
The old settings `Licence__IntervalMinutes` and `Workflow__EscalationIntervalSeconds` are no longer read.

Kernel jobs (times in the customer's `org.time_zone`; `migrate` and provisioning seed them in `job.definitions`):
licence refresh (hourly at :05, every mode), approval escalation (every minute, full mode), audit anchor copy (01:15), audit
check of the previous day with the clock check (02:30), monthly partitions three months ahead (00:45), expiry of
maker-checker requests (00:20), operational checks (every 5 minutes), clean-up of finished runs after `job.retention.run_days`
(30) and delivered events after 30 days (03:30). In read-only and locked mode only the licence, audit, partition, check and
clean-up jobs run; a suspended customer runs only the licence refresh. A job of an unlicensed module never runs. After a pause
only the most recent missed slot of a schedule runs. The job centre (`/api/jobs/...`) lists jobs and runs, starts a run,
reruns, cancels, and changes the schedule of the jobs marked editable (maker-checker expiry, clean-up).

Partitions: if `meta.ensure_partitions` reports `default_has_rows` (rows of a future month were written into the default
partition, for example after a wrong clock), move those rows out of `<table>_default`, then rerun `kernel.partitions_ensure`.
Health: `GET /api/jobs/health` shows queue depth, failed runs, event backlog per schema and the last time a worker started a
run; if every worker stops, no alert can be sent (R-025), so watch that number from outside.
The operator commands `licence refresh`, `workflow escalate`, `audit anchors-publish` and `audit verify` still work as before.

## Customer list (FR-ADM-PLT-01)
`M tenant list`: code, status, database status, region, cluster, edition, entitlement state, modules, schema version, legal
hold, last backup and last restore test.

## Country and industry packs (S1.23b)

Packs are built from `packs/<pack-id>/` in the repository, signed offline with the vendor's pack key and published into the
control plane; customers then see them in the pack manager (`/settings/packs`) and install them there, or provisioning installs them.

1. Once per key: register the public key with `M signing-key add --key-id <id> --public-key <file.pem> --purpose pack`. The private
   key stays with the person who signs packs (never in the repository, the control plane or the secret store).
2. `M pack build --folder packs/<pack-id> --out <pack.zip>` checks every object with its module's handler (statutory object types
   are refused, AS-4), writes `packs/<pack-id>/manifest.json` and the unsigned pack.
3. `M pack sign --pack <pack.zip> --key-id <id> --private-key <file.pem> --out <signed.zip>` (offline).
4. `M pack publish --file <signed.zip>` verifies the signature and every hash and stores the pack (`cp.pack_catalog`, platform
   audit `pack.publish`). A published version is never replaced: publish a newer version instead. `M pack list` shows the catalogue.
5. New customers: `M tenant provision ... --packs country-pk` (or `country-pk@1.0.0`) installs the pack after the seed; the
   entitlement must license it (`claims.packs`, e.g. `pack.country.pk`).
6. To stop a pack's versions everywhere, revoke its key (`update cp.signing_keys set revoked_at = now() where key_id = ...` as the
   migrator's login): installs and upgrades re-check the signature and refuse it.

## Tenancy and licensing, part a2 (S1.74a2; CR-164, R-1252 to R-1260, R-1377 to R-1389)

### Deployment mode (FR-KRN-TEN-07, R-1253)
Host setting `Deployment:Mode` (`Deployment__Mode` in the environment files; `saas` when unset, anything else than `saas` or `on_prem` stops the host). `install.sh` writes it
from `DEPLOYMENT_MODE` of the profile. On premises the control plane serves exactly one customer, a licence must carry `deployment: on_prem` and verify with a vendor key
built into the release (`licence trust` lists them; exit 3 when none: the release package for an on-premises customer is built with `package.sh --entitlement-trust`).
A release built with `--entitlement-trust` starts **only** with `Deployment__Mode=on_prem` (review H1, R-1385): the host, worker and migrator stop at start with "This release is
built for an on-premises installation" otherwise. Build SaaS releases without the option.

### Licence ids, revocation and the trust list (FR-KRN-ENT-02, -10; R-1255, R-1259)
- Vendor: `entitlement sign` gives every file a unique `licence_id`. `licence revoke --licence-id <id> --reason <text> --as <you>` records a revocation; `licence revocation-list
  --key-id <id> --private-key <file.pem> --out <list.json>` signs the full list off-line with a key of purpose `revocation` (`signing-key add --purpose revocation`).
  `signing-key revoke --key-id <id>` refuses every file the key signed from then on.
- Installation: `licence revocation-list apply --file <list.json>` (host-only). A customer whose licence in force is listed becomes **read-only** (never locked, nothing deleted)
  with a critical security event, until a new licence file is applied. With the customer's consent to online activation the list is also read from `Licence:RevocationUrl`
  (below).

### The customer's own licence upload (FR-KRN-ENT-08, R-1257, R-1379)
On premises a tenant administrator uploads the vendor's new file on the licence page (`POST /api/cfg/licence/file`, permission `cfg.licence.upload`), also while read-only or
locked; it is checked exactly as `entitlement apply` and is in force at the next request. The API host applies it with its second control-plane login (`erp_cp_console`, created
by `install.sh` for both profiles from `ERP_CP_CONSOLE_PASSWORD`). In SaaS the vendor applies licences (`errors.licence.vendor_managed`).

### Online activation and usage reporting (FR-KRN-ENT-11, R-1260, R-1378, R-1381)
- **Off unless the customer consents.** Settings `cfg.licence.online_activation` and `cfg.licence.usage_reporting`: switching one on waits for a second administrator (the
  held request records who asked and who approved); switching it off is immediate.
- **What is sent:** activation sends the installed licence id and version and takes a newer file the vendor issued (checked as an upload); the report sends this month's counts
  of users, employees, companies, storage and API calls, nothing else. Each step runs at most once a day in the API host's background and writes a security event with what was
  sent (`kernel.licence.online_activation`, `kernel.licence.usage_reported`). Run them now with `licence online [--tenant <code>]` (exit 3 unless each step is ok or off).
- **Settings of the installation:** the push relay's `Push:Relay:BaseAddress` and `Push:Relay:KeyRef` (the same signed requests and key, registered with `push relay register`,
  docs/runbooks/push-relay.md); `Licence:RevocationUrl` (https) where the vendor publishes its signed revocation list. Without a registered key the state word is
  `not_registered`; a first key registers only for a licence with the mobile apps add-on (R-1381).
- **Vendor:** the relay deployment answers `POST /api/licence-service/activation|usage` only with `LicenceService:Enabled=true`; an installation is answered only when the vendor's
  control plane holds the customer's on-premises record. Record each file you issue to an on-premises customer with `licence record --tenant <code> --file <signed.json>
  --as <you>` (review M2, R-1387; the first time also `--name <n> --country <cc> --region <r> --size micro|sme|mid|enterprise`): it must verify with the vendor key, say
  `deployment: on_prem`, not be revoked and be newer than the last one recorded; it creates the customer's record without a database. Reports land in `cp.usage_meters`.
  A licence blocked on the push relay console is also refused by the licence service (review L5).

### Clock rollback and stored-licence checks (FR-KRN-ENT-07, R-1256)
A clock more than 5 minutes behind the highest time seen (control plane, the customer's local copy, its newest change and security events) records
`kernel.licence.clock_rollback` (critical, once a day) and an operations alert; the licence state is worked out at the highest time seen. The stored licence is verified again at
host start (`kernel.licence.unverified` in the log and events) and before the worker runs a customer's jobs: a licence changed after signing gives no licensed background work. It is
also verified for every web request and by the maintenance check (review M1, R-1386): a row changed after signing gives no licence until the vendor's file is applied again.

**A clock set ahead by mistake (review M5, R-1256 as amended).** When the server's clock ran ahead and was put right, the marks stay at the later time and the licence is worked
out there (a licence that ends in between locks). Never edit the marks by hand. Instead:
1. `licence clock-reset-request --tenant <code> --reason <what happened> --as <you>` (refused when the marks are not ahead of the clock);
2. another platform admin approves request `licence_clock_reset` on the console (it is not applied on approval);
3. within 24 hours: `licence clock-reset --tenant <code> --as <you>`, then `licence refresh --tenant <code>`.
The reset is the critical security event `kernel.licence.clock_reset` (who asked, approved and applied it, and the times now ignored) and the platform audit `licence.clock_reset`.
Entries written while the clock was ahead stay in the audit log. A clock turned back after the reset is found as before.

### Maintenance expiry (FR-KRN-ENT-09, R-1258)
`release maintenance-check` compares every customer's `term.maintenance_expires_at` with the release date shipped in the package; `install.sh` runs it before migrating and stops
when a customer is blocked; `migrate` refuses the customer again, and provisioning refuses such a licence (review L7). The installed version keeps working.

### Custom domains, accent colours and sender name (FR-KRN-TEN-08, R-1254)
`tenant domain add --tenant <code> --host <h> --as <you>` gives a token; the customer points the host at the installation; `tenant domain verify` fetches
`http://<h>/.well-known/erp-domain/<token>`; only then is the host served. `tenant domain make-first` makes a served one the first: links in
e-mails and the company code name it from then on, the old one stays served (R-3396). `tenant domain remove` stops it for good; `tenant domain list` shows them. Accent colours are the
settings `cfg.branding.accent_colour` and `cfg.branding.accent_text_colour` (#rrggbb, WCAG AA contrast refused otherwise). Sender name and reply-to: docs/runbooks/mail-setup.md.

### Moving a customer to another cluster or region (FR-KRN-TEN-06, R-1252)
On the console: the customer's page, tab "Server" (G19, R-3379): `provisioning` asks, a platform admin approves, `provisioning` starts it, and the page shows the state, the moves so far with the database each left, and "End the move that was cut off". The same with commands:
1. `cluster status --name <target> --status active` (only an active cluster takes customers).
2. `tenant move-request --tenant <code> --cluster <target> --reason <text> --as <you>`; a second platform admin approves request `tenant_move` on the console.
3. `tenant move --tenant <code> --cluster <target> --as <you>`: connections stop, an encrypted backup is made, restored on the target under the customer's own logins
   (`erp_t_<code>`, or `erp_t_<code>_mvyyMMddHHmm` when the name is taken), checked table by table, then the control plane switches. A failed check switches nothing and the
   customer is served from the source again. Exit 3 when not moved. An approval is good for 7 days (review L1).
4. `tenant move-list --tenant <code>` names the source database each move left; the product never drops it: drop it by hand after the retention you choose.
5. **If the `tenant move` process was killed** (lost session, crash), the customer stays in maintenance. Run `tenant move-abort --tenant <code> --reason <text> --as <you>`
   (review M3, R-1388): when the control plane already points at the target it records the move as switched; otherwise it gives the source its connections back, lifts
   maintenance, drops the copy on the target and ends the move `interrupted`; the approval can be used again within its 7 days. It refuses while the move still runs, in whichever process.

Only the production database moves (review L3): a UAT or sandbox copy stays on the source cluster, in its region. Retire it (`tenant environment retire`) and make it again after
the move if it must follow the customer.

### Field-key rotation on premises (FR-ADM-SEC-04, R-1265, R-1380, R-1382)
A tenant administrator asks on the keys page (`POST /api/iam/keys/field-key/rotation` with a reason); a second holder of `iam.keys.rotate` approves it in the approvals inbox.
The worker's job `kernel.field_key_rotation` adds key version n+1 in the secret store, waits until **every API and worker process acknowledges** that it reads the new
version (review M4, R-1389: each process records in the customer's `iam.field_key_hosts` what it reads and encrypts with, at least every minute; a process not seen for
3 minutes counts as gone), switches new values to it, waits until every process encrypts with it, and encrypts the existing values again in batches, with progress on the keys
page and in the job centre. If a process has not acknowledged within 30 minutes, the run stops with `errors.keys.hosts_not_ready` and the worker log names the processes behind:
restart or remove them, then the job resumes where it stopped. The re-encryption leaves `updated_at`, `row_version` and the change log as they were (review L9); the security
events carry the counts. Values it must leave (rows a table refuses
to change, case notes, values sealed inside documents, push tokens, upload chunks) are counted and stay readable: **never remove an older `field-key-v<n>` entry from the
secret store**. Back up the secret store after a rotation. In SaaS the vendor's operators rotate keys; the page shows status only.

## Failed sign-ins per address (S1.76b, R-1801)
- An address (an IPv6 /64) that gets 60 refused answers on one sign-in step within a minute of a customer is answered 429 "too many attempts" there until the next minute, **the right password included**. Who is signed in goes on working. It covers
  customers, the vendor console and `/api/iam/oauth/token`. Counted per API host. Attempts sent at the same moment hold a place each, so the limit is not passed by a burst; more right passwords than places wait a moment.
- **Who still gets in (R-2321, product owner 2026-12-26):** the people of every other customer, and a phone or browser the person has signed in from before, for that person's own account and up to 60 failures a minute of its
  own. So only **new** devices wait, for as long as somebody behind the same address (an office, a hotel, a mobile network) goes on failing. Find the address (below) and block it at the front proxy; an office's own address:
  find the machine. A phone reported lost is revoked or blocked and is not known any more. The browser's proof is the cookie `__Secure-erp_kb`; clearing the browser's data makes it a new device, and so do a new password, "sign out everywhere", a disabled user and
  ending that session as not wanted: after any of these the person signs in there once from an address that is not stopped, or in the next free minute. The vendor console has its own
  count and no such pass.
- Requests for a password link always answer the same, so each one counts: 20 a minute per address.
- Host settings `SignIn__FailuresPerAddressPerMinute` (default 60) and `SignIn__PasswordLinksPerAddressPerMinute` (default 20); 0 = off, only when the front proxy limits these paths itself.
- **The host must see the caller's address, not the proxy's** (R-2311, R-2320): see "The proxy in front" in `docs/runbooks/release-and-install.md`. Without it one attacker stops everybody's sign-in.
- **Who it was:** Audit, security events, `iam.sign_in.limit_reached`: one per address, step and minute, with the address. The sign-in log (`iam.login_attempts`) keeps each checked password with its address, but not wrong second
  factors, links or codes, and not the requests answered 429. The host's own log has one warning (event 6111) without the address; for the vendor console that is all there is.
