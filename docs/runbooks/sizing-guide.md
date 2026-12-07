# Sizing guide, Release 1.0 (S1.53b; R-201, R-527, ruling R-570 (3))

Figures measured by the load test (`docs/performance/release-1.0-load-report.md`, synthetic customers of 10,000 and 50,000 employees on the reference
machine) and the restore drill (`docs/security/release-1.0-restore-drill.md`). They are a starting point; the first large customer is measured again on its
own servers (go-live checklist item 6).

## Database size
| What | Per 1,000 employees and month at rest |
| --- | --- |
| Attendance day results (30 days, indexes included) | about 30 MB for rows written since S1.52b (compact explanation, about 1,015 bytes a row); about 37 MB for older rows |
| Monthly attendance totals | about 0.4 MB |
| Payroll snapshots and traces | about 9 MB |
| Payroll results and lines | about 1 MB |
| **Total, roughly** | **40 to 47 MB** |

**A 50,000-employee customer keeping 24 months needs about 70 GB of database before backups** (ruling R-570 (3)). A 10,000-employee customer with six
months measured 3.0 GB in the restore drill. Add the change log and the documents' metadata, which grow with activity rather than headcount.
Retention and archival of day results (spec 01 section 5.8) are not part of 1.0: plan disk for the whole period the customer keeps.

## Files and backups
- File store: the customer's documents, letters, payslips (one PDF per employee and month), exports; all encrypted. Plan from the customer's document habits;
  payslips alone are about 30 to 60 KB each.
- Per-customer backup: about 5 percent of the database size after compression and encryption (3.0 GB gave 143 MB). Keep the hosting's base backups and WAL
  archive (RPO 15 minutes) beside it.

## Time
- Restore of one customer: about 25 MB of database a second on the reference machine, so 70 GB in under an hour (target 4 hours).
- Payroll calculation: about 6 ms of work per employee; 50,000 employees used two lanes on four processors; more lanes on more processors shorten it.
- Nightly attendance run: 21.5 minutes at 50,000 (R-529, watch at go-live).
- Upgrade: the S1.52b migration holds the day table 42 to 49 s at 9.1 million day rows; upgrade large customers in a maintenance window (R-572).

## Machines (starting point for a 50,000-employee customer)
Database on its own machine (8 processors, 32 GB memory, fast SSD for 70 GB plus growth and WAL); two API hosts (4 processors, 8 GB each) behind a load
balancer; one or two worker hosts (4 processors, 8 GB) separate from the API hosts (spec 01; the neighbour-isolation miss on one shared machine, R-528).
Connections: each customer pool (`Tenancy__MaxPoolSizePerTenant`, 20) plus its settings companion pool (3) per API and worker host; keep the sum under
the server's `max_connections`.
