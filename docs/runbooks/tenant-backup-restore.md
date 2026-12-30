# Runbook: per-customer backup and restore drill (S1.03, FR-ADM-DAT-08)

Each customer has its own database, so each is backed up and restored on its own. Backups are encrypted with AES-256-GCM
(key `ERP_BACKUP_KEY`, base64 of 32 random bytes, kept in the operations vault, never with the backup files). Losing the key
means losing the backups.

Requirements: the settings of tenant-operations.md, and `pg_dump` and `pg_restore` of the SAME major version as the database
server (16 in Release 1.0) on `PATH`, or `ERP_PG_BIN` pointing at their folder. A newer tool writes archives the server cannot
restore, so the commands refuse a version mismatch before doing anything. `ERP_MIGRATOR` points at `Erp.Host.Migrator.dll` if it is not the local Release build.

## Back up the secret store too (S1.05, risk R-006)
A database backup alone is not enough. The secret store file (`ERP_SECRETS_FILE`) holds, for every customer, the
database logins, the field-encryption key (`tenants/<code>/field-key-v1`, needed to read authenticator-app secrets) and
the platform's access-token signing keys (`platform/token-signing/*`). Without it a restored database works, but every
enrolled authenticator app is unreadable (each user then needs an MFA reset) and the logins must be re-created.
- Copy `ERP_SECRETS_FILE` to the operations vault after every change: after `M migrate`, `M tenant provision`,
  `M cluster add` and `M auth-key rotate`. The file is already encrypted with `ERP_SECRETS_KEY`; keep that key in the vault
  as well, but never in the same place as the file copies or the database backups.
- The operator's store (`ERP_OPERATOR_SECRETS_FILE`, X2) holds only the credentials of the database servers' administrators. Keep it and its key in the vault; when it is lost, `M cluster add` with the
  administrator's password makes it again.
- A restore drill should also check that the restored customer's authenticator secrets can be read with the restored
  secret store (sign in with a test user that has an authenticator app enrolled).

## Back up
`deploy/tenant-backup.sh acme /backups/acme-2026-11-15.dump.enc --as <platform e-mail> --otp <authenticator code>`

In a release the scripts are in `deploy/` (in the repository: `scripts/`). Load the operator's settings first: `set -a; . <settings folder>/migrator.env; set +a`. The settings folder is the one the running servers read: `$ERP_STATE`, or
`$ERP_STATE/release-<version>` after an upgrade with `--control-plane-only yes`; the older file still names the older release (R-2502). The person needs the platform role `support`
(the role `provisioning` cannot take a backup). Before S1.76d the scripts were missing from the package and did not pass the two options on, so they were always refused (R-2393).

Runs `pg_dump` as the customer's own backup login (read-only), encrypts the stream into the file, and records
`last_backup_at` on `cp.tenant_databases` and a `tenant.backup` entry in `cp.platform_audit`. A failed backup leaves no file.
The output file must not exist: the command refuses an existing file and never changes or deletes it (S1.03 review finding 1).

In front of the dump the file holds a **manifest** (S1.03 review finding 2): the customer code and, for every table, its row
count and content checksum, taken in the same database snapshot that `pg_dump` dumps. The manifest is encrypted and
authenticated like the dump. The customer may keep working during the backup.

**A machine copied as a whole** (an image or snapshot, a copy of PostgreSQL's data folder) is not a restore of one customer: before its first start it gets a bucket and folders of its own (`file-store.md`), or it works on the original's files.

## Restore drill (do this regularly; the result is shown as "last restore test")
`deploy/tenant-restore.sh acme /backups/acme-2026-11-15.dump.enc erp_r_acme --as <platform e-mail> --otp <authenticator code>`

1. Creates the new database `erp_r_acme` (a restore never overwrites an existing database), owned by the customer's owner login.
   The name must not start with `erp_t_`, which is reserved for customer databases.
2. Decrypts and restores the file into it. A damaged, truncated or wrongly keyed file, a file of another customer, or a file
   without a manifest (made before 2026-11-19) is refused, and the new database is removed.
3. Compares every table of the copy with the backup's manifest (row count and content checksum) and prints the result.
4. If all tables match, records `last_restore_test_at` and a `tenant.restore_test` audit entry. Exit code 4 means a difference.

The drill compares with the backup as it was taken, not with the live database, so it can run at any time on a busy
customer. Drop the drill database when done: `drop database erp_r_acme with (force)`.

## When a customer must go back to a backup (S1.76d, R-2394, R-2404)
A restore makes a copy; it never replaces the database in service. The same steps serve after an upgrade that **failed**, after one that succeeded, and at any other time.
1. Tell the customer: **everything entered after the backup was taken is not in it.** Ask at once about two things that have already left the building:
   - **a bank file made after the backup and sent to the bank.** The restored copy does not know it, so the same people can be paid a second time. Write down its number, run and total; after the switch the payment is marked as paid by hand,
     never sent again.
   - **letters, payslips and other numbered documents handed out after the backup.** The restored copy gives their numbers out again. Write down the last number of each kind; the customer withdraws or replaces those documents.
2. Stop the API and worker hosts (all customers of these hosts are then offline).
3. Restore into a new database as above and wait for `N tables match the source`. Use the release the settings file in use belongs to: after a failed upgrade that is still the **old** release
   (`dotnet <old folder>/migrator/Erp.Host.Migrator.dll tenant restore ...`); the new one refuses an older on-premises settings file.
4. `ERP_PG_ADMIN_PASSWORD=... deploy/put-in-service.sh --code acme --restored erp_r_acme --pg-host <h> --pg-port 5432 --pg-admin-user postgres`, with the script of the **newest** release that touched the control
   database. `<h>` is the customer's database server as the control database names it. The script reads there which database the customer uses today; it refuses while a host is still connected, when a fleet run is
   working on the customer, or when the copy belongs to somebody else. It gives the copy the login rights and the name `erp_rb_<code>_<time>`, points the customer at it, ends the maintenance a failed upgrade left behind, and records which
   scripts the copy has run, so that **the next upgrade takes this customer again**. The replaced database is not touched; its name is printed.
   Exit code 0 = the customer is on the copy; 1, 2 or 3 = it is where it was. **4 = the connection to the control database was lost during the switch and nobody could be asked:** leave the hosts stopped and, when it answers again,
   run the same command with `--restored` and the name the message gives. It makes the switch, or says that this is the database in service; then the switch was made (R-2500).
5. Start the hosts. Which ones?
   - **Hosts of the release the backup belongs to:** nothing more to do.
   - **Newer hosts stay in service** (other customers are already on them): add `--maintenance yes` in step 4. The customer then stays closed (503) instead of getting errors, because new hosts do not work on an older
     database (R-2392). Upgrade the copy with `(set -a; . <settings folder>/migrator.env; set +a; dotnet <release>/migrator/Erp.Host.Migrator.dll migrate --tenant acme)`; it opens the customer when it has succeeded.
6. Check: sign in, open a payslip. `M audit verify` for the days before the backup must say `intact`. **If a day or more
   passed between the backup and the switch,** the daily check reports `audit.anchor_mismatch` (critical) from then on, and `audit verify` over those days says they differ: the control database keeps the seals of the days that are no longer in
   the copy, and they cannot be changed. Compare the days it names with your note of the restore; any other day is a real alarm (R-2404). Files stored after the backup stay in the file store without a record: harmless.
   **A customer who was deleted meanwhile** is back after a restore of the whole machine or of the control database: repeat the deletion with their certificate (`customer-leaves.md`, "After a restore").
7. Go through what was entered after the backup with the customer (it is in the replaced database). Drop that database only when they agree.

For a customer whose upgrade in a fleet run failed, **Roll back** of the run (`fleet-releases.md`) does the same from the console, with two people. The script is an operator's step: the platform audit gets an entry
`tenant.put_in_service` without a person, because the script cannot check who runs it. Note who did it, when and why.

## Evidence from the S1.03 drill (2026-11-15, local PostgreSQL 16)
```
acme: backup written to .../acme-2026-11-15.dump.enc (2339558 bytes before encryption)
acme: restored into erp_r_acme; 215 tables match the source
error: Database erp_r_acme already exists; a restore never overwrites a database.
```

## Release 1.0 drill (S1.53b)
`docs/security/release-1.0-restore-drill.md`: database, file store and secret store backed up and restored; audit chain, payroll totals and every file's
checksum verified; 3 GB restored in 2 minutes. It found and fixed two defects that stopped backups (R-538 numbering sequences unreadable by the backup
login; R-539 another session's temporary table). The automated drill `tests/Erp.IntegrationTests/Drill/RestoreDrillTests.cs` runs on every pull request; the
drill at size is `LoadRestoreDrillTests` (`Suite=Load`). Copy the customer's folder of the file store (`tenants/<code>/files/`) with each database backup.

## Not in Release 1.0
Scheduled backups, retention, point-in-time recovery and moving a customer between servers (FR-KRN-TEN-06, Release 1.1).
On the hosting side the server-level backups (base backups and WAL archiving, RPO 15 minutes) remain the operations team's job.
