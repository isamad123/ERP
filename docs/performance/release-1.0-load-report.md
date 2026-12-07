# Release 1.0 load and scale test (slice S1.52)

GHR-01, NFR-01, NFR-02, NFR-09, FR-HRM-PAY-34, invariant 10. Rulings Q0 to Q6 (CR-083, CR-107); fixes and follow-up CR-128; risks R-523 to R-530.

## In plain language
A synthetic customer of 50,000 employees can run its whole payroll, from calculation to lock, in under seven minutes, and 10,000 employees in under three:
the target is 15 minutes for 10,000. The attendance month of 500 people on three shifts is worked out in two minutes (target five), 10,000 punches pushed by
twenty devices at a shift start are stored in under ten seconds (target fifteen minutes), and the approver of 1,000 open requests sees the inbox in a third of a
second. No answer ever crossed from one customer to another while the load ran (4,350 probes at 50,000).

The test found and fixed four defects that would have hurt a large customer: a pile-up of database connections at a punch peak (R-523), monthly attendance
reports that read every month of history (R-524), payroll result and report reads that read every line of the history (R-525), and a lock that posted
loan recoveries one by one (R-526).

What does not yet meet the 2-second page target at 50,000 employees: the two monthly attendance reports (about 7 s) and most payroll reports of a whole run
(8 to 15 s); at 10,000 employees they are within it or close. The neighbour customer's response time under load was 1.8 to 2.2 times its quiet value against a
limit of 1.5 on a four-processor machine that also runs the database and the payroll worker. These are written up as R-524, R-525 and R-528 with a follow-up
slice (S1.52b) recommended in CR-128 and wait for the product owner's decision (slice acceptance: "each miss is written up with the decision of the product owner").

**S1.52b (2026-12-07).** After the follow-up slice, at 50,000 employees the two monthly attendance reports answer in under 1 second and every payroll report in
about 1 second or less (they took 7 s and 3 to 15 s before), the run page reads 200 people at a time, and new day results are a fifth smaller. Four pages still
miss 2 seconds at 50,000 on this four-processor machine: the HR dashboard (4.1 s, because of the leave liability tile added after S1.52, R-571), the variance view
(5.6 s), the attendance dashboard (2.3 s) and the whole-run results answer that no screen uses any more (10.4 s); these are R-571 and R-573 for the coordinator and
the product owner. What must be measured again on the production servers before a large customer goes live is listed in the S1.52b section.

## Reference machine (ruling Q1) and settings
- The build session's container: 4 logical processors (Intel Xeon @ 2.30 GHz), 15 GiB memory (10 GiB visible to .NET), one disk, Linux 6.18.
- PostgreSQL 16.15 on the same machine, with: `shared_buffers` 4 GB, `effective_cache_size` 10 GB, `work_mem` 16 MB, `maintenance_work_mem` 1 GB,
  `max_wal_size` 8 GB, `max_connections` 300, `synchronous_commit` on, `random_page_cost` 4, `jit` on (changed from the defaults with `alter system`).
- .NET 10.0.15, Release build. Both API hosts (customer A and neighbour B), customer A's job worker and the test itself run in one process; production puts
  workers on hosts of their own (spec 01).
- Application settings: production refresh interval of settings (1 s), per-customer pool 20 connections per host, payroll lanes 2 (`hrm.pay.max_parallel_chunks`,
  the customer default) and chunk 200 (`hrm.pay.chunk_size`, default), worker slots 4, two per customer. No setting was changed to reach the figures.
- Results are quoted only with this machine. A production server with the database on its own machine should be faster, not slower; a smaller machine is not
  (R-201, sizing below).

## Method
- **Data** (Build item 1, `tests/Load/README.md`): the real API makes a company with twenty units, three shifts (06:00, 14:00 and 22:00 across midnight),
  the attendance, leave, loan and a TEST ONLY income tax policy, a structure of ten components and income tax, three template employees (one per shift)
  hired, paid, rostered, punched, with a leave balance, a payout account, a loan (one of them) and a device user number, and the month before the payroll month
  calculated, approved and locked for them through every stage. Bulk SQL (`tests/Load/sql`) copies the templates to the customer's size: every key and every
  varied value (basic pay, date of birth, gender, unit, lateness, absence) comes from the seed; one employee in five has a loan; 500 are in the sample unit;
  1,000 have the same line manager; 10,000 are device users. Day results and payroll results at rest cover the history months. The data hash
  (`90-hash.sql`) is the same for the same seed on the same day (the determinism test in the normal suite builds two customers and compares).
- **Scenarios** (Build item 2, `tests/Erp.IntegrationTests/Load/LoadScaleTests.cs`, `Suite=Load`): in order on customer A: the punch peak, the attendance month of the
  sample unit and the nightly run through the real job, 1,000 regularization requests and the manager's inbox, every catalogued report and dashboard and the main
  lists (20 timed calls after a warm-up each; the ten slowest are named), then the payroll of everyone through every stage. Each page target is the p95.
- **Isolation under load** (Build item 3, rulings Q2 and Q3): neighbour B (200 employees, its own database on the same server) keeps asking for its employee list,
  attendance dashboard, pay runs, HR dashboard and its own profile, quiet just before A's calculation and then throughout it; once a round B asks on its own host
  for A's employee and payroll run, shows its token to A's host, and A asks for B's employee. A run with the tenant-isolation suite's payroll shard against the
  same server at the same time is listed below.

## Results

### 50,000 employees, 6 months at rest (after the fixes)
Customer database 17 GB after generation (9.1 million day results, 250,000 pay results, 2.5 million pay lines); generation 13.7 minutes.

| Area | Measure | Result | Target | Met |
| --- | --- | --- | --- | --- |
| Punch peak (NFR-02) | 10,000 punches, 20 devices, batches of 50 | 8.8 s (a push of 50: median 852 ms, p95 1,082 ms) | 15 min | yes |
| Attendance (GHR-01) | Month of 500 employees on three shifts (15,000 days) | 119 s | 5 min | yes |
| Attendance | Nightly run, last two days of 50,000 employments | 21.5 min (26 ms each) | within the night | yes |
| Approvals | Inbox with 1,000 open tasks / counts, p95 | 339 ms / 23 ms | 2 s | yes |
| Payroll (GHR-01, PAY-34) | Calculation of 50,000 | 318 s (6.4 ms each) | | |
| Payroll | Validation, variance, review, approval | 21.9 s, 4.7 s, 9.8 s, 7.0 s | | |
| Payroll | Lock and finalize (10,000 loan recoveries, event) | 36.5 s | | |
| Payroll | **All stages, 50,000** | **6.6 min** | 75 min (15 per 10,000) | yes |
| Payroll | Stored per employee and month: snapshot / trace | 3.6 KiB / 5.5 KiB | | |
| Pages (NFR-01) | HR dashboard, six tiles, p95 | 834 ms | 2 s | yes |
| Pages | Attendance dashboard / daily muster / late and early, p95 | 1,826 / 1,629 / 992 ms | 2 s | yes |
| Pages | Allowance report / leave balance summary, p95 | 1,297 / 463 ms | 2 s | yes |
| Pages | The other 18 pages (HR reports, lists, workspaces, inbox), largest p95 | 138 ms | 2 s | yes |
| Pages | Monthly muster / absenteeism, p95 | 7,168 / 6,865 ms | 2 s | **no** (R-524) |
| Payroll pages | Register / tax summary, p95 | 1,630 / 1,818 ms | 2 s | yes |
| Payroll pages | Cost centre and department costing, employer cost, component and statutory summary, p95 | 10.8 to 14.8 s | 2 s | **no** (R-525) |
| Payroll pages | Headcount reconciliation / variance (largest 200), p95 | 3,058 / 3,912 ms | 2 s | **no** (R-525) |
| Payroll pages | Results of the whole run, unpaged (off-cycle page only) | 8,134 ms | 2 s | **no** (R-525) |
| Isolation (NFR-09, Q3) | Neighbour B p95: A quiet / during A's calculation | 55 ms / 120 ms (median 27 / 37 ms) | within 1.5 times | **no** (R-528) |
| Isolation (invariant 10) | Answers that crossed customers | 0 of 4,350 | none | yes |

### 10,000 employees, 24 months at rest (ruling Q5; before the fixes of R-524 to R-526)
Customer database 14 GB (7.3 million day results, 230,000 pay results, 2.3 million pay lines); generation 11 minutes.

| Area | Measure | Result | Target | Met |
| --- | --- | --- | --- | --- |
| Punch peak | 9,997 punches (with the R-523 fix) | 9.6 s | 15 min | yes |
| Attendance | Month of 500 on three shifts / nightly run of 10,000 | 121 s / 247 s | 5 min / night | yes |
| Approvals | Inbox with 1,000 open tasks, p95 | 375 ms | 2 s | yes |
| Payroll | **All stages, 10,000** (calculation 62 s, lock 93 s before R-526) | **2.7 min** | 15 min | yes |
| Pages | Monthly muster / absenteeism before R-524, p95 | 15.2 / 15.5 s | 2 s | no, fixed by R-524 |
| Payroll pages | Results before R-525 / five line reports before R-525, p95 | 20.1 s / 2.5 to 3.0 s | 2 s | no, fixed by R-525 |
| Isolation | Neighbour B p95 quiet / loaded | 56 / 101 ms | 1.5 times | no (R-528) |
| Isolation | Answers that crossed | 0 of 900 | none | yes |

### 10,000 employees, 3 months at rest, with the fixes and the tenant-isolation payroll shard running at the same time (2026-12-07, after the rebase on the leave liability slice)
The tenant-isolation suite's payroll shard (`--filter-display-name "*/api/hrm/pay*"`, 90 cases) ran against the same PostgreSQL server during this run and
**passed all 90** (7.6 minutes). Because that suite shared the four processors, the neighbour's "quiet" sample was taken while it ran (p95 413 ms), so this run's
neighbour comparison is not a quiet-versus-loaded measure; the 50,000 run above is.

| Area | Measure | Result | Target | Met |
| --- | --- | --- | --- | --- |
| Punch peak | 9,997 punches, 20 devices | 10.0 s | 15 min | yes |
| Attendance | Month of 500 on three shifts / nightly run of 10,000 | 114 s / 292 s | 5 min / night | yes |
| Approvals | Inbox with 1,000 open tasks, p95 | 448 ms | 2 s | yes |
| Payroll | Calculation / lock (2,000 loans, after R-526) | 49.5 s / 6.9 s | | |
| Payroll | **All stages, 10,000** | **65 s** | 15 min | yes |
| Pages | Monthly muster / absenteeism after R-524, p95 | 1,467 / 1,526 ms | 2 s | yes |
| Pages | The other pages, largest p95 | 978 ms (HR dashboard) | 2 s | yes |
| Payroll pages | Results of the whole run after R-525 / variance, p95 | 1,789 / 1,011 ms | 2 s | yes |
| Payroll pages | Statutory summary / employer cost, p95 | 1,885 / 1,803 ms | 2 s | yes |
| Payroll pages | Component summary, department and cost centre costing, p95 | 2,208 / 2,062 / 2,054 ms | 2 s | **no**, by 3 to 10 % with the isolation suite on the same processors (R-525) |
| Isolation | Answers that crossed customers | 0 of 275 | none | yes |

### S1.52b: 50,000 employees, 6 months at rest, after the performance fixes (2026-12-07; slice S1.52b, CR-130, R-570)
Same seed (`s152`), same size, same machine type and settings as the 50,000 run above; Release build of the final S1.52b code (including the costing fix found by the
first of two S1.52b runs, below). Data hash `7776d85af91bbe4ab474aed66050458a`. **The machine was slower on this day than on the day of the S1.52 run** for work
S1.52b did not touch: the payroll calculation took 395 s against 318 s (+24 %), the nightly attendance run 32.7 min against 21.5 min (+52 %), the punch peak 14.3 s
against 8.8 s. Figures below are therefore conservative for the pages S1.52b changed, and pages S1.52b did not change are slower by about the same factor.

| Area | Measure | Before (S1.52, p95) | After (S1.52b, p95) | Target | Met |
| --- | --- | --- | --- | --- | --- |
| Pages (R-524) | Monthly muster / absenteeism | 7,168 / 6,865 ms | **910 / 861 ms** | 2 s | yes |
| Payroll pages (R-525) | Cost centre / department costing | 10.8 to 14.8 s | **1,062 / 1,026 ms** | 2 s | yes |
| Payroll pages (R-525) | Component / statutory summary / employer cost | 10.8 to 14.8 s | **791 / 746 / 161 ms** | 2 s | yes |
| Payroll pages (R-525) | Register / tax summary / headcount reconciliation | 1,630 / 1,818 / 3,058 ms | **120 / 861 / 286 ms** | 2 s | yes |
| Payroll pages (R-525) | Run results, a page of 200 (what the run page asks for now) | (no page: 8,134 ms whole) | **89 ms or less** | 2 s | yes |
| Payroll pages | Run results, the whole run unpaged (no screen asks for it) | 8,134 ms | 10,428 ms | 2 s | **no** (R-573) |
| Payroll pages | Variance (largest 200) | 3,912 ms | 5,648 ms | 2 s | **no** (R-573) |
| Pages | Attendance dashboard | 1,826 ms | 2,332 ms | 2 s | **no** (R-573) |
| Pages | HR dashboard, six tiles | 834 ms | 4,147 ms | 2 s | **no** (R-571: the leave liability tile, merged after S1.52) |
| Pages | Daily muster / late and early / allowance / leave balance | 1,629 / 992 / 1,297 / 463 ms | 1,265 / 1,180 / 1,707 / 665 ms | 2 s | yes |
| Pages | The other 18 pages, largest | 138 ms | 130 ms | 2 s | yes |
| Approvals | Inbox with 1,000 open tasks / counts | 339 / 23 ms | 555 / 32 ms | 2 s | yes |
| Payroll | All stages, 50,000 | 6.6 min | 8.2 min (calculation 395 s, lock 41.8 s) | 75 min | yes |
| Attendance | Month of 500 on three shifts / nightly run of 50,000 | 119 s / 21.5 min | 184 s / 32.7 min | 5 min / night | yes |
| Punch peak | 10,000 punches, 20 devices | 8.8 s | 14.3 s | 15 min | yes |
| Isolation (NFR-09) | Neighbour B p95 quiet / during A's calculation | 55 / 120 ms | 713 / 872 ms (median 37 / 47 ms) | 1.5 times | yes (see below) |
| Isolation (invariant 10) | Answers that crossed customers | 0 of 4,350 | 0 of 1,780 | none | yes |
| Data | Day result row; its explanation | about 1.3 KB; about 1 KB | **1,015 bytes; 784 bytes stored** (1,056 in the full form) | | |
| Data | Monthly totals | | 349,983 rows, 126 MB after the scenarios | | |

The neighbour's p95 met "within 1.5 times" this time, but only because its quiet p95 was high (713 ms: its own HR and attendance dashboards, which are slower since
S1.52 for the reasons above); its median moved from 37 to 47 ms under load. This is not evidence that R-528 is resolved: the go-live re-measure below still applies.

**First S1.52b run (same day, before the costing fix and the review fixes).** The costing reports answered in 3,945 / 4,091 ms: they added up lines by the whole
cost allocation, which names each employee's assignment, so 50,000 employees made about 350,000 groups. They now add up by `hrm.pay_allocation_key` (one share or
none: without the assignment and branch; two or more shares: whole, so the rounding is exactly as before and as the finalized run's totals), test
`S152b_R_525_FR_HRM_PAY_29_FR_HRM_PAY_30_costing_...`. Every other figure of that run was within about 15 % of the final run.

#### Connection sizing with the settings companion pools (R-523, review S1.52b finding 6)
Each customer pool (20 connections per customer, login and host) now has a companion of at most 3 connections for settings reloads and user-value loads, closed
after 30 seconds idle. With the production refresh interval (1 s) a customer with traffic keeps about one companion connection open per host. Plan
`max_connections` (or the pooler's limit) as customers × hosts × (20 + 3) at the peak, with the worker hosts counted as hosts.

#### Upgrade note (R-572)
The S1.52b migration fills the monthly totals from every current day result in the same transaction that creates the day trigger, so attendance processing and
punch-to-day writes of that customer wait until it commits. At 50,000 employees and 6 months (9.1 million day rows) the same fill took 42 to 49 s on the reference
machine (the load generator's step 35); 24 months is about four times that. Run the upgrade of a large customer in a maintenance window. After any later step that
writes or removes day rows around the trigger (an archival that drops day partitions, a repair), the owner runs `select hrm.rebuild_attendance_month_totals(null)`.

#### What must be measured on the production topology at go-live for a large customer (R-528, ruling R-570 (2))
Before a customer of more than 10,000 employees goes live, on its production servers (database on its own machine, API and worker hosts separate), with the
customer's own data or this generator at its size and the same seed:
1. Neighbour isolation (NFR-09, ruling Q3): a neighbour customer's p95 quiet and during the large customer's payroll calculation; target within 1.5 times.
2. Every catalogued report and dashboard, the main lists and the run results page (NFR-01): p95 under 2 s; the pages this report names as missed first.
3. The payroll of everyone through every stage (GHR-01, PAY-34) and the nightly attendance run (R-529).
4. The punch peak by the customer's devices (NFR-02).
5. Peak server connections (customer pools plus the settings companions) against `max_connections`.
6. Database size per month at rest against the sizing advice (R-527).
The load test (`tests/Load/README.md`) produces all six in one report; the results go into this file with the topology named.

## Findings and what was done (Build item 4)
| Finding | What the test showed | Done |
| --- | --- | --- |
| R-523 | Settings reloads waited for a pooled connection while every connection waited for the reload: pushes failed at the pool timeout | Fixed: a read with a snapshot serves it while another read reloads (30 s at most past its interval); cold start fixed in S1.52b (a companion pool of 3 for the reload) |
| R-524 | Monthly reports added up every month before filtering | Fixed for the history (range functions, partition pruning); S1.52b monthly totals: 0.9 s p95 at 50,000 |
| R-525 | Results matched every result with every line; report lines read through a list of every key | Fixed; S1.52b totals and pages in SQL: every payroll report at most 1.1 s p95 at 50,000; the run page reads pages of 200 |
| R-526 | Loan recoveries posted one by one at the lock | Fixed: one set; lock of 50,000 with 10,000 borrowers 36.5 s |
| R-527 | Day results 1.3 KB a row; 24 months for 50,000 is about 70 GB | S1.52b compact explanation: new rows 1,015 bytes; archival stays out of scope (spec 01 section 5.8) |
| R-528 | Neighbour p95 1.8 to 2.2 times quiet on one shared four-processor machine | Product owner to rule; re-measure on production topology |
| R-529 | Nightly attendance run is one job: 21.5 min at 50,000 | Watch at go-live |
| R-530 | Harness limits (copies of three templates, same-day hash, smaller CI runner) | Stated here |
| R-571 | HR dashboard: leave liability tile values every person when 5,000 or fewer (9.5 s at 2,000); 4.1 s at 50,000 | Coordinator to schedule |
| R-572 | S1.52b migration fills the monthly totals while holding the day table | Upgrade note above |
| R-573 | At 50,000: variance 5.6 s, attendance dashboard 2.3 s, the unpaged run results 10.4 s | Coordinator to schedule; product owner to rule |

## Sizing advice (R-201, R-527)
Per 1,000 employees and month at rest: about 37 MB of day results (30 days of 1.3 KB with indexes; about 30 MB for rows written since S1.52b, whose explanation is stored compact, plus 0.4 MB of monthly totals), 9 MB of payroll snapshots and traces and 1 MB of results and
lines. A 50,000-employee customer keeping 24 months needs about 70 GB for the database before backups. The payroll of 50,000 used two lanes on four processors;
more lanes on more processors shorten it (the payroll is about 6 ms of work per employee).

## How to run it again
`tests/Load/README.md`; manual workflow `load-test.yml` (Actions → load-test → Run workflow; default 10,000 employees and 3 months, which the default runner's
disk holds; the report is the artifact `load-report`).
