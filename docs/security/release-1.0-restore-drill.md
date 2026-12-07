# Backup and restore drill, Release 1.0 (slice S1.53b, Build item 7; NFR-17, PRV-07)

Date: 2026-12-07. Runbook followed: `docs/runbooks/tenant-backup-restore.md` (per-customer encrypted backup and restore into a new database, compared with
the backup's manifest), with the file store and the secret store backed up beside the database as `docs/runbooks/file-store.md` and the runbook require.

## In plain language
A customer was backed up and restored and the copy was checked the way an auditor would check it: every table against what the backup recorded, the audit
hash chain against the anchors kept in the control plane, the payroll totals of a locked run, and every stored file opened with the customer's own key and
compared with its checksum. Everything matched. Restoring took 9 seconds for a small customer and 2 minutes for a 10,000-employee customer with six months of
history (3 GB). At the measured rate a 50,000-employee customer with 24 months (about 70 GB, the sizing guide) restores in under an hour, inside the
**4-hour recovery time**. The **15-minute recovery point** is not met by the product's own daily per-customer backup: it needs the hosting's server-level
WAL archiving (continuous log copies), which is an operations task in Release 1.0 (point-in-time restore of one customer is Release 1.1). The drill found
**two defects that stopped backups** (R-538, R-539); both are fixed in this release and the drill is now an automated test.

## What was run
| Drill | How | Result |
| --- | --- | --- |
| Automated drill, every CI run | `tests/Erp.IntegrationTests/Drill/RestoreDrillTests.cs` (`S153b_NFR_17_PRV_07_R_538_R_539_...`): a customer with a locked payroll run of 4 employees, payment batches and 3 stored files; a second session holds a temporary table during the backup; daily audit anchors copied to the control plane first | Passed (below) |
| Drill at size, by hand | `tests/Erp.IntegrationTests/Load/LoadRestoreDrillTests.cs` (`Suite=Load`) on the load test's synthetic customer: `ERP_LOAD_EMPLOYEES=10000 ERP_LOAD_HISTORY_MONTHS=6` | Passed (below) |
| Restore into a new database | The restore goes into a **new database on the same server** that holds the customer (its logins exist there); each CI job's server is itself new. A restore onto a server that has never seen the customer is not done in 1.0 (below, R-542). | Passed on every CI run |

Machine: the cloud session's machine (4 processors, 15 GB memory, PostgreSQL 16.15 on the same machine; a release build ran at the same time, so the figures are
on the slow side).

### Results
```
drill rdae86df: backup 3308282 bytes in 0.83 s; files copied in 0.00 s; restored and 249 tables compared in 8.71 s; chain 116 rows over 1 day(s) intact
  (control plane compared: True); payroll 4 results, net 203503.0000; 3 files decrypted and matched; checks in 0.09 s; recovery time 9.63 s
load drill: 10000 employees, 6 months; database 3049 MB; backup file 143 MB in 36 s; restore and 249 tables compared in 120 s (25.4 MB of database a second);
  chain 467 rows checked in 0 s; 70 GB at this rate: 0.8 h
```
(The synthetic customer's history rows are bulk copies made below the application, so its change log holds only what the API wrote: 467 rows. The chain
check reads every row of the log, so its time grows with the log; the automated drill proves the check on a chain written by the application.)

## Checks of the copy
| Check | How | Result |
| --- | --- | --- |
| Every table | Row count and content checksum of each of the 249 tables, taken in the backup's own snapshot, against the restored copy (`TenantBackup.RestoreAsync`) | Equal |
| Audit chain (FR-KRN-AUD-03) | `ChainVerifier` over every day of the copy's change log, each row's hash and link recomputed in the application, each finished day's anchor compared with the control plane's copy | Intact; anchors compared |
| Payroll totals | Count, net and gross of the locked run's results, live against the copy | Equal |
| Files (PRV-07: evidence files under tenant keys) | Every clean file row of the copy: the stored bytes read from the copied file store, decrypted with the customer's file key from the secret store, SHA-256 compared with the row's `checksum` | All match |
| Encryption of the backup | AES-256-GCM with `ERP_BACKUP_KEY`; a damaged file, another customer's file and a file without a manifest are refused (S1.03 tests) | As before |

## Recovery time and recovery point (NFR-17, spec 01 section 3.7)
| Objective | Target | Measured or provided | Verdict |
| --- | --- | --- | --- |
| Recovery time (RTO) | 4 hours | 9.6 s (small customer); 2 min 36 s for 3 GB (backup 36 s, restore and compare 120 s); about 0.8 h for 70 GB at the measured rate, plus the file store copy (files are already encrypted; copy time depends on storage) | **Met**, with margin; to be re-measured on the production servers for the first large customer (go-live checklist item 6) |
| Recovery point (RPO) | 15 minutes | The per-customer backup is taken on demand (operator command, console, or a scheduled job of the hosting): its recovery point is the time since the last backup | **Not met by the product alone.** Meets the target only with the hosting's server-level WAL archiving (base backup plus WAL every 15 minutes), as the runbook already says; restoring one customer to a point in time from WAL is Release 1.1 (FR-KRN-TEN-06). Recorded as R-542. |

## Defects found and fixed
| R | Defect | Fix | Test |
| --- | --- | --- | --- |
| R-538 | The backup login could not read the gap-allowed numbering sequences that `cfg.numbering_next` creates at run time (`permission denied for sequence numseq_…`): **any customer that had issued a document number could not be backed up**. The S1.03 test used a customer that had issued none. | Migration `V202611151420__kernel__functions_s1_53b.sql` (rules.yaml `functions`, slice S1.53b): `grant select on all sequences in schema cfg to backup` and default privileges of the owner login for sequences it creates later | `RestoreDrillTests` (the customer issues numbers) |
| R-539 | The backup's table fingerprints listed other sessions' temporary tables and failed on them (`permission denied for schema pg_temp_7`): **a backup failed whenever any session held a temporary table** (found at size: the load generator's session) | `TenantBackup.FingerprintAsync` leaves temporary tables out (`relpersistence <> 't'`), as `pg_dump` does | `RestoreDrillTests` (a second session holds a temporary table during the backup) |

## Not covered here
- Restoring one customer onto **another** server (moving it, or disaster recovery on a new server with the customer's logins): Release 1.1 with the
  cross-region recovery automation (slice "Not built here"); today the operator provisions the logins first and restores with `pg_restore` by hand.
- Server-level WAL archiving and its restore: the hosting's tooling, tested by operations at go-live (checklist item 14).
- The secret store copy: the drill read the customer's file key from the same secret store; a drill on a new machine must restore the secret store file first.
