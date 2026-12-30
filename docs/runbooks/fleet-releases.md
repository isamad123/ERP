# Fleet releases: migrating many customers safely (S1.63a)

A new release changes every customer's database. A **fleet run** does that in batches: a few chosen **canary** customers first, the rest only if
they succeed, and a customer whose migration fails is put aside in **maintenance** while every other customer goes on working (FR-KRN-TEN-11,
FR-ADM-PLT-05; rulings R-670 to R-680 in `docs/registers/risks-and-changes.md`). Nothing is rolled back automatically.

## Before a release
**Databases first, hosts after (corrected by S1.76d, R-2392).** This runbook used to say that new hosts keep serving customers whose database is not migrated yet. They do not: every request of such a customer
fails (500). The other direction works, because migrations only add: **the old hosts keep serving everybody while and after the databases are migrated.** So the customers stay on the old hosts until the run is
over. Rehearsed with data on 2026-12-26: `docs/release/rehearsal-1-round-1.md`.

1. Install the new release beside the old one without starting it: `deploy/install.sh --profile saas --env ... --start no --control-plane-only yes` (keep copies of the old settings files first).
   Its settings files and units are in `<ERP_STATE>/release-<version>/`; the files of the old hosts are not touched, so an old host that restarts during the run comes back as it was. **After the run** the hosts change by installing the units
   of that folder. **When the old hosts are out of service, run `cluster credentials` once with the new `migrator.env`:** the first release with the operator's store (X2, R-3340) leaves the database administrators'
   credentials beside the old hosts' other secrets while these still need them, and this command takes them out. The step brings the control plane up to date and touches no customer; a plain `migrate` would migrate every customer at once, without canaries. The old hosts keep running.
2. Start **one API host of the new release for the vendor's console only** (its own address, `ASPNETCORE_URLS`; the proxy sends it the console's host name and no customer's). The run is planned, approved and
   carried out there. Do not start the new worker yet; the old one keeps running (tried on an upgraded database: its jobs succeed).
3. Mark canaries: `update cp.tenant_databases set is_canary = true where ...` (or name them in the plan). Non-production copies (S1.63b) go first anyway.
4. Backups: the API host and the migrator need the same backup folder (`Backup__Folder` / `ERP_BACKUP_FOLDER`), key (`ERP_BACKUP_KEY`) and
   PostgreSQL 16 tools (`Backup__PostgresBin` / `ERP_PG_BIN`). A rollback reads the backup a run took, so the folder must be the same place.
5. Set `Platform__OnCallEmail` on the API host for the on-call notices (R-678).

## Plan and start
- Console: **Fleet → Plan a release** (role provisioning). Required: **failure limit** (percent, 0 to 100, up to six decimals) and **customers at once**
  (1 to 32); neither has a default (R-671). Optional: batch size (10), canaries by code, also flagged databases (on), only these customers,
  backup first (on), go on after a canary fails (off).
- Command line: `fleet plan --limit 10 --parallel 4 [--batch-size 10] [--canaries acme,beta] [--tenants ...] [--backup yes|no] [--continue-after-canary yes|no] --as <email> --otp <code>`.
- Only customers whose installed module versions are older than this release are taken. A customer **in maintenance is taken only when you name it**.
- One run is open at a time: finish or abandon it before planning another.
- **Start**: a run that holds a production database waits for **a second platform person** (request `fleet_run` on the Requests page; a platform admin
  who did not ask). The approval starts it in the API host's background. Without production databases it starts at once.

## While it runs
- Batches run in order; within a batch up to "customers at once" are migrated together. Each customer's row is the checkpoint.
- **Canary failed** (and "go on" off): the run stops before any other customer (status *Stopped*, reason *a canary customer failed*).
- **Failure limit**: after each batch the run stops when failed × 100 > limit × finished (exact decimal, whole run).
- A failed customer is in **maintenance**: every request of that customer answers 503 `errors.tenant.maintenance` (with `Retry-After: 300`) and its
  pages say "under maintenance"; every other customer is served. The reason is on the database row (`fleet run N: migration_failed`).
- The error recorded is the migration file, the SQLSTATE and the constraint, never the database's own words (they can quote customer data, R-675).
  To see the full message, run `migrate --tenant <code>` yourself: the terminal shows it.
- **Pause** stops between customers. **Abandon** skips the customers not yet started.
- **Interrupted** (no heartbeat for 5 minutes: the API host restarted): **Resume** in the console or `fleet resume --run N` on the migrator host. A customer
  left half done is migrated again (checksums: nothing applied twice; the customer's own migration lock still applies). One process works on a run at a time:
  the executor writes its heartbeat through the connection that holds the run, and stops when that connection is lost; a resume of a run whose heartbeat
  is fresh answers "busy" (R-684).
- **Pending** means the customer's database has not run every migration file of the release, compared as a set of file names, not by the highest name
  (file names sort by slice, not by date; R-681). Versions recorded before release 1.1 show as pending until that customer's next migration.
- While a customer is backed up and migrated it keeps being served (migrations are expand-only). What it writes after its backup's snapshot is not in that
  backup: see Roll back below.

## A customer in maintenance
- **Retry** (role provisioning): migrates it again (the release corrected, or a passing cause). Allowed when the run is stopped, finished or abandoned.
  The customer **stays in maintenance while the retry runs** and is served again only when it succeeds (R-682). A retry takes no new backup: the row keeps
  the one taken before the run first touched the database. Then **Resume** the run if it was stopped.
- **Hold**: keep it in maintenance on purpose (a later retry is still possible).
- **Roll back**: asks a second platform person; on approval the run's backup taken just before the migration is restored into a new database
  `erp_rb_<code>_<time>`, compared table by table with the backup, given the customer's logins, and the customer is switched to it. The customer **stays in
  maintenance** (the hosts run the new release): retry once the cause is fixed. The replaced database is kept and named on the row; drop it yourself
  after your retention period (`drop database "<name>"` as the cluster administrator).
  **What a rollback loses** (R-683): anything the customer wrote between the backup (its time is on the row, the request and the dialog) and the start of
  maintenance is not in the restored copy. It is still in the replaced database: before dropping that database, decide with the customer whether those
  changes must be entered again or copied over.
- **Maintenance by hand** (Fleet → Customers and versions, or `fleet maintenance --tenant <code> --on yes|no --reason ...`): asked by provisioning, approved by
  another platform admin. Taking a failed customer out of maintenance this way marks its row *released by two people*: it no longer counts as failed.
- A plain `migrate` (without a fleet run) also migrates customers in maintenance, including one an operator put there by hand, and serves them again when
  it succeeds. Name the customers with `--tenant` when some must stay off (review L3; R-686).

## After the run
**Change the hosts now, not before:** when `fleet status --run N` ends with exit code 0, start the new API and worker hosts for the customers and stop the old ones. Stop the old worker before you start the new one.

`fleet status --run N` (exit 3 when anything is not migrated) or the console's run page: each customer's outcome, versions, attempts. The platform audit
holds every step (`platform.fleet.*`, `tenant.migrate`, `tenant.migrate.failed`).
**Look at the role notes of each customer (S1.81c):** `fleet status` and the run page do not show them. Open the console's audit page with the action `tenant.migrate`; the details hold
`grants_revoked` (permissions taken from shipped roles that no longer include them), `roles_holding_excluded` (the customer's own roles that hold a permission reserved to others: tell its
administrator, who removes it or keeps it on purpose), `roles_lacking` (edited or copied roles without rights their pages need, `REVIEW role ... lacks ...`, G1) and `warnings` (the Tenant Admin role lacks a mandatory permission). A plain `migrate` prints the same as `REVIEW role ...` and `WARNING ...`. `import_templates_leaving_out` (`REVIEW import template ...`) names a shipped import template the customer changed that does not read a column of its import type: its administrator adds the column in the template designer, else its values are left out of every file (S1.87, R-2549).

## The customer's view
Customers see their versions on **Settings → Version** (`/settings/version`, permission `cfg.licence.read`): installed and shipped module versions, whether an
update waits, the change log with the maintenance cover and, on premises, the check of the installation against its `release-manifest.json` (every file
listed, every checksum equal). The package writes that manifest unsigned on purpose (the archive's `SHA256SUMS.sig` is checked before unpacking), so the page
passes such a folder with a neutral note; a manifest that carries a signature must verify (R-685).
Each release adds its line to `src/Platform/Erp.Kernel.Infrastructure/ControlPlane/Releases/release-catalogue.json` with its notes in English and Urdu
(`Erp.Kernel.Contracts/Releases/Localization/releases.{en,ur}.json`). The on-premises check needs the vendor's release key in `cp.signing_keys` with
purpose `update` (`signing-key add --key-id <id> --public-key <pem> --purpose update`).

## UAT and sandbox copies (S1.63b)
- A fleet run plans each customer's masked UAT and sandbox copies with the other databases; they are not production, so they go first and a run of
  copies only needs no second person (R-671). Their rows show the customer code and the kind (`uat`, `sandbox`).
- Plain `migrate` also migrates every masked copy, by its runtime code (`acme-uat`), after production (R-757); `--tenant acme` names production only.
- A copy being made (not masked yet) or a sandbox past its date is never planned or migrated. See `docs/runbooks/environments.md`.

