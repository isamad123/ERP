# Release 1.1 load test: figures measured before the slice was moved (S1.76c)

**Not the finished report.** The slice was moved to Release 1.2 on 2026-12-24 before the final runs. These are the raw figures of the runs that ended. The findings behind them are in
`docs/handoff/2026-12-24-S1.76c.md`. Machine and PostgreSQL settings are named in each run; the API, the worker, PostgreSQL and the test clients share its four processors.

## 1. 10,000 employees, 3 months (2026-12-23, code of commit `435ccec3`)
The masked copy stopped here at the driver's 30 seconds; section 2 is the run after that fix.

### Run of 10,000 employees, seed `s152`, 3 months at rest

Environment: 4 logical processors (Intel(R) Xeon(R) Processor @ 2.30GHz), 10.0 GiB memory, Unix 6.18.44.5705, .NET 10.0.16 (Release build); API hosts, worker and PostgreSQL on the same machine; PostgreSQL 16.16 (Ubuntu 16.16-0ubuntu0.24.04.1); settings effective_cache_size=13107208kB, jit=on, maintenance_work_mem=1048576kB, max_connections=300, max_wal_size=8192MB, random_page_cost=4, shared_buffers=5242888kB, synchronous_commit=on, work_mem=16384kB. Measured 2026-12-23 (UTC).

| Area | Measure | Result | Target | Met |
| --- | --- | --- | --- | --- |
| Data | Generation of the 1.0 customer | 146.5 s |  |  |
| Data | What 1.1 adds: 9,997 registered phones, 49,985 tasks at rest | 15.4 s |  |  |
| Data | Data hash of the 1.1 part (same seed, same day: same hash) | `890c22b1d283155ec5bff7ca4bb44e4b` |  |  |
| Morning synchronisation (NFR-10) | First full pull of 200 rows, 1,000 phones (32 at a time): all / one phone median / p95 | 2.6 s / 64 ms / 196 ms |  |  |
| Morning synchronisation (NFR-10) | 1,000 phones back after the night, 32 at a time (4 queued actions, item status, delta of 30 rows, first screens) | 55.1 s (1,090 phones a minute) |  |  |
| Morning synchronisation (NFR-10) | One phone, everything: median / p95 | 1718 ms / 2127 ms |  |  |
| Morning synchronisation (NFR-10) | One queued action / one delta pull / one screen read, p95 | 445 ms / 32 ms / 84 ms |  |  |
| Morning synchronisation (NFR-10) | An unchanged list asked again is not sent again (304) | 1,000 of 1,000 | all | yes |
| Morning synchronisation (NFR-10) | 4,000 queued actions, 100 sent twice: accepted / punches / tasks started / progress notes stored | 4,000 / 1,000 / 1,000 / 1,000 | 4,000 / 1,000 / 1,000 / 1,000: nothing lost, nothing twice | yes |
| Resumable uploads | 200 photographs of 2 MB in pieces, 32 phones at a time, every second one cut off and resumed | 6.8 s (58.5 MB a second) |  |  |
| Resumable uploads | One photograph, all its pieces: median / p95 | 1066 ms / 1302 ms |  |  |
| Resumable uploads | One piece of 256 KB / putting the file together, scan and store, p95 | 85 ms / 451 ms |  |  |
| Resumable uploads | Photographs stored | 200 of 200 | each once | yes |
| A long queue (NFR-01) | 100 queued events of one phone (40 punches, 60 task notes), 20 phones at the same time: median / slowest | 13.0 s / 13.1 s | under 60 s | yes |
| A long queue (NFR-01) | Outcomes kept | 2,000 of 2,000 | one per event | yes |
| Phone punches with a position (NFR-02) | 9,997 punches in, as fast as they are taken (64 phones at a time), one in twenty sent twice | 119.0 s (84 a second) | under 15 min (10,000) | yes |
| Phone punches with a position (NFR-02) | One punch at that peak, on the server: median / p95 | 756 ms / 855 ms | p95 under 3 s (NFR-01, without the network) | yes |
| Phone punches with a position (NFR-02) | Punches / evidence rows / exceptions with a review stored | 9,997 / 9,997 / 1,000 | 9,997 / 9,997 / 1,000: nothing lost, nothing twice | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the punches come as fast as they are taken (4,022 requests) | 48 ms / 63 ms (median 11 ms / 16 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the punches come as fast as they are taken | 0 of 4025 | none | yes |
| Phone punches with a position (NFR-02) | One punch at the pace of NFR-02 (10,000 in 15 min; 1,333 punches out sent): median / p95 | 35 ms / 61 ms | p95 under 3 s (NFR-01, without the network) | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the punches come at the pace of NFR-02 (6,039 requests) | 40 ms / 41 ms (median 10 ms / 10 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the punches come at the pace of NFR-02 | 0 of 6040 | none | yes |
| Task updates | 2,000 tasks taken from assigned to submitted (8,000 updates), 32 phones at a time | 128.3 s (62 updates a second) |  |  |
| Task updates | acknowledge: median / p95 | 726 ms / 1190 ms |  |  |
| Task updates | start: median / p95 | 335 ms / 375 ms |  |  |
| Task updates | progress: median / p95 | 253 ms / 335 ms |  |  |
| Task updates | submit: median / p95 | 695 ms / 1226 ms |  |  |
| Task updates | Submitted tasks waiting for their review | 2,000 of 2,000 | every one | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the tasks are worked (5,332 requests) | 41 ms / 53 ms (median 10 ms / 12 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the tasks are worked | 0 of 5335 | none | yes |
| Push fan-out of an announcement | Events the scenarios before left waiting (12,322), delivered | 18.8 s |  |  |
| Push fan-out of an announcement | Publishing to 9,999 people (the request HR waits for) | 4.5 s |  |  |
| Push fan-out of an announcement | Notices written and push messages queued (9,999 events): work / with the worker's 2 s passes | 49.2 s / 3.3 min |  |  |
| Push fan-out of an announcement | Push messages handed over (provider answer assumed 50 ms): work in 1 runs / with a run every minute | 53.8 s / 1.0 min |  |  |
| Push fan-out of an announcement | From publishing to the last phone, with the worker's schedules | 4.4 min |  |  |
| Push fan-out of an announcement | Notices / push messages | 9,999 / 9,997 | 9,999 / 9,998: one each (one person of the data has no phone) | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the announcement goes out (5,486 requests) | 40 ms / 38 ms (median 10 ms / 9 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the announcement goes out | 0 of 5490 | none | yes |
| Pages of 1.1 (NFR-01) | task list, search by employee number: median / p95 | 770 ms / 1004 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | executive tile task_completion: median / p95 | 180 ms / 664 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | report tasks.completion_turnaround: median / p95 | 149 ms / 574 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | report tasks.department_performance: median / p95 | 173 ms / 569 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | report tasks.assignment_completion: median / p95 | 194 ms / 548 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | executive tile attendance_today: median / p95 | 301 ms / 544 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | executive drill-down: attendance today by location: median / p95 | 267 ms / 501 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | HR workforce workspace: median / p95 | 186 ms / 487 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | manager: today, a team of 1,000: median / p95 | 138 ms / 486 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | attendance dashboard with phone punches: median / p95 | 188 ms / 485 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | HR administrator: inbox with every task review: median / p95 | 386 ms / 446 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | executive tile absenteeism: median / p95 | 109 ms / 443 ms | p95 under 2 s | yes |
| Pages of 1.1 (NFR-01) | the other 48 pages: largest p95 | 436 ms | p95 under 2 s | yes |
| Maps (NFR-01) | map of today's punches, site precision: median / p95 | 101 ms / 131 ms | p95 under 3 s (1,000 markers) | yes |
| Maps (NFR-01) | map of today's punches, exact positions (decrypted, logged): median / p95 | 120 ms / 137 ms | p95 under 3 s (1,000 markers) | yes |
| Pages of 1.1 (NFR-01) | executive screen, its 11 tiles at once: median / p95 of the last tile | 799 ms / 1062 ms | p95 under 2 s | yes |
| Data | 49,985 applications to one posting, 4,998 people in a talent pool | 4.7 s |  |  |
| Recruitment at scale (NFR-01) | pool members: median / p95 | 352 ms / 607 ms | p95 under 2 s | yes |
| Recruitment at scale (NFR-01) | pool search by skill: median / p95 | 360 ms / 444 ms | p95 under 2 s | yes |
| Recruitment at scale (NFR-01) | recruiter candidates (search): median / p95 | 294 ms / 360 ms | p95 under 2 s | yes |
| Recruitment at scale (NFR-01) | board (first page of every stage): median / p95 | 108 ms / 126 ms | p95 under 2 s | yes |
| Recruitment at scale (NFR-01) | report: source effectiveness: median / p95 | 71 ms / 104 ms | p95 under 2 s | yes |
| Recruitment at scale (NFR-01) | the other 8 pages: largest p95 | 80 ms | p95 under 2 s | yes |
| Portable export (FR-ADM-DAT-09) | A database of 2.0 GB: 2,324,129 rows into 3 parts of 130 MB together | 0.7 min (52,016 rows a second) | within the job's time limit (4 h) | yes |
| Portable export (FR-ADM-DAT-09) | Largest growth of the process's memory while it ran | 608 MB |  |  |
| Portable export (FR-ADM-DAT-09) | Employments in the files / in the database | 10,003 / 10,003 | equal | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the export runs (1,616 requests) | 41 ms / 55 ms (median 11 ms / 11 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the export runs | 0 of 1620 | none | yes |
| Payroll comparison (FR-HRM-PAY-35) | Import of the old system's 20,000 lines | 2.8 s |  |  |
| Payroll comparison (FR-HRM-PAY-35) | Comparison of 10,000 employees | 153.1 s |  |  |
| Payroll comparison (FR-HRM-PAY-35) | Net pay differences found | 200 | 200, the ones put in | yes |
| Payroll comparison (FR-HRM-PAY-35) | tolerance report: median / p95 | 514 ms / 1267 ms | p95 under 2 s | yes |
| Payroll comparison (FR-HRM-PAY-35) | differences, a page of 100: median / p95 | 90 ms / 121 ms | p95 under 2 s | yes |
| Stopped | scenario copy | Exception while reading from stream | runs to its end | **no** |

## 2. 10,000 employees, payroll comparison and masked copy again (code of commit `fdc140e6`, before the audit anchor fix)

### Run of 10,000 employees, seed `s152`, 3 months at rest

Environment: 4 logical processors (Intel(R) Xeon(R) Processor @ 2.30GHz), 10.0 GiB memory, Unix 6.18.44.5705, .NET 10.0.16 (Release build); API hosts, worker and PostgreSQL on the same machine; PostgreSQL 16.16 (Ubuntu 16.16-0ubuntu0.24.04.1); settings effective_cache_size=13107208kB, jit=on, maintenance_work_mem=1048576kB, max_connections=300, max_wal_size=8192MB, random_page_cost=4, shared_buffers=5242888kB, synchronous_commit=on, work_mem=16384kB. Measured 2026-12-23 (UTC).

| Area | Measure | Result | Target | Met |
| --- | --- | --- | --- | --- |
| Data | Generation of the 1.0 customer | 123.4 s |  |  |
| Data | What 1.1 adds: 9,997 registered phones, 49,985 tasks at rest | 18.9 s |  |  |
| Data | Data hash of the 1.1 part (same seed, same day: same hash) | `890c22b1d283155ec5bff7ca4bb44e4b` |  |  |
| Payroll comparison (FR-HRM-PAY-35) | Import of the old system's 20,000 lines | 3.2 s |  |  |
| Payroll comparison (FR-HRM-PAY-35) | Comparison of 10,000 employees | 132.7 s |  |  |
| Payroll comparison (FR-HRM-PAY-35) | Net pay differences found | 200 | 200, the ones put in | yes |
| Payroll comparison (FR-HRM-PAY-35) | tolerance report: median / p95 | 449 ms / 1124 ms | p95 under 2 s | yes |
| Payroll comparison (FR-HRM-PAY-35) | differences, a page of 100: median / p95 | 88 ms / 128 ms | p95 under 2 s | yes |
| Masked test copy (FR-KRN-TEN-05) | A database of 2.1 GB copied and masked | 3.0 min |  |  |
| Masked test copy (FR-KRN-TEN-05) | of which register / backup / restore / rehome / keys / mask / admin / activate | 0.0 s / 25.1 s / 51.8 s / 0.8 s / 0.0 s / 99.9 s / 0.1 s / 0.0 s |  |  |
| Masked test copy (FR-KRN-TEN-05) | Original last names left in the copy | 0 | none | yes |

## 3. 4,000 employees, payroll comparison (before the audit anchor fix)
Half-second samples of the database during this run showed it mostly inside `aud.append_changes`.

### Run of 4,000 employees, seed `s152`, 2 months at rest

Environment: 4 logical processors (Intel(R) Xeon(R) Processor @ 2.10GHz), 10.0 GiB memory, Unix 6.18.44.5705, .NET 10.0.16 (Release build); API hosts, worker and PostgreSQL on the same machine; PostgreSQL 16.16 (Ubuntu 16.16-0ubuntu0.24.04.1); settings effective_cache_size=13107208kB, jit=on, maintenance_work_mem=1048576kB, max_connections=300, max_wal_size=8192MB, random_page_cost=4, shared_buffers=5242888kB, synchronous_commit=on, work_mem=16384kB. Measured 2026-12-24 (UTC).

| Area | Measure | Result | Target | Met |
| --- | --- | --- | --- | --- |
| Data | Generation of the 1.0 customer | 51.9 s |  |  |
| Data | What 1.1 adds: 3,997 registered phones, 19,985 tasks at rest | 9.4 s |  |  |
| Data | Data hash of the 1.1 part (same seed, same day: same hash) | `20f359e9442849e039181900939ab429` |  |  |
| Payroll comparison (FR-HRM-PAY-35) | Import of the old system's 8,000 lines | 1.9 s |  |  |
| Payroll comparison (FR-HRM-PAY-35) | Comparison of 4,000 employees | 31.5 s |  |  |
| Payroll comparison (FR-HRM-PAY-35) | Net pay differences found | 80 | 80, the ones put in | yes |
| Payroll comparison (FR-HRM-PAY-35) | tolerance report: median / p95 | 146 ms / 310 ms | p95 under 2 s | yes |
| Payroll comparison (FR-HRM-PAY-35) | differences, a page of 100: median / p95 | 25 ms / 34 ms | p95 under 2 s | yes |

## 4. 50,000 employees, 4 months: the executive workspace (`ExecutiveLoadTests`, Release build)
The test fails on two rows: the whole screen (p95 3,352 ms) and the one-answer dashboard no screen uses.

```
employees 50000, history 4 months
dashboard (executive): median 3454 ms, p95 4071 ms
dashboard (HR, with pay): median 4200 ms, p95 4616 ms
headcount by department: median 62 ms, p95 67 ms
attendance today by location: median 1476 ms, p95 1667 ms
absenteeism by department: median 921 ms, p95 1168 ms
absenteeism by region: median 803 ms, p95 1031 ms
leave utilisation by department: median 534 ms, p95 697 ms
compensation by department (HR): median 530 ms, p95 619 ms
one department's absenteeism by location: median 716 ms, p95 870 ms
definitions: median 4 ms, p95 4 ms
tile headcount (HR): median 61 ms, p95 67 ms
tile active_inactive (HR): median 66 ms, p95 71 ms
tile attendance_today (HR): median 1452 ms, p95 1634 ms
tile absenteeism (HR): median 819 ms, p95 994 ms
tile leave_utilisation (HR): median 533 ms, p95 683 ms
tile distribution (HR): median 55 ms, p95 63 ms
tile department_headcount (HR): median 64 ms, p95 68 ms
tile task_completion (HR): median 65 ms, p95 74 ms
tile field_activity (HR): median 685 ms, p95 772 ms
tile workforce_trend (HR): median 658 ms, p95 791 ms
tile compensation (HR): median 461 ms, p95 569 ms
attendance dashboard S1.30b (comparison, no target here): median 1134 ms, p95 1304 ms
screen, every tile in parallel (HR): median 3109 ms, p95 3352 ms
headcount 50001 = employee master 50001
```

## 5. 2,000 employees, before the fixes of commit `2058c44f`

### Run of 2,000 employees, seed `s152`, 3 months at rest

Environment: 4 logical processors (Intel(R) Xeon(R) Processor @ 2.30GHz), 10.0 GiB memory, Unix 6.18.44.5705, .NET 10.0.16 (Release build); API hosts, worker and PostgreSQL on the same machine; PostgreSQL 16.16 (Ubuntu 16.16-0ubuntu0.24.04.1); settings effective_cache_size=13107208kB, jit=on, maintenance_work_mem=1048576kB, max_connections=300, max_wal_size=8192MB, random_page_cost=4, shared_buffers=5242888kB, synchronous_commit=on, work_mem=16384kB. Measured 2026-12-23 (UTC).

| Area | Measure | Result | Target | Met |
| --- | --- | --- | --- | --- |
| Data | Generation of the 1.0 customer | 45.0 s |  |  |
| Data | What 1.1 adds: 1,997 registered phones, 9,985 tasks at rest | 9.1 s |  |  |
| Data | Data hash of the 1.1 part (same seed, same day: same hash) | `bc4759fe6f1679e3fc05560170921407` |  |  |
| Morning synchronisation (NFR-10) | First full pull of 200 rows, 1,000 phones (32 at a time): all / one phone median / p95 | 2.6 s / 65 ms / 179 ms |  |  |
| Morning synchronisation (NFR-10) | 1,000 phones back after the night, 32 at a time (4 queued actions, item status, delta of 30 rows, first screens) | 49.0 s (1,226 phones a minute) |  |  |
| Morning synchronisation (NFR-10) | One phone, everything: median / p95 | 1513 ms / 1991 ms |  |  |
| Morning synchronisation (NFR-10) | One queued action / one delta pull / one screen read, p95 | 315 ms / 78 ms / 197 ms |  |  |
| Morning synchronisation (NFR-10) | An unchanged list asked again is not sent again (304) | 1,000 of 1,000 | all | yes |
| Morning synchronisation (NFR-10) | 4,000 queued actions, 100 sent twice: accepted / punches / tasks started / progress notes stored | 4,000 / 1,000 / 1,000 / 1,000 | 4,000 / 1,000 / 1,000 / 1,000: nothing lost, nothing twice | yes |
| Stopped | scenario uploads | The connection pool has been exhausted, either raise 'Max Pool Size' (currently 20) or 'Timeout' (currently 15 seconds) in your connection string. | runs to its end | **no** |
| A long queue (NFR-01) | 100 queued events of one phone (40 punches, 60 task notes), 20 phones at the same time: median / slowest | 8.9 s / 9.0 s | under 60 s | yes |
| A long queue (NFR-01) | Outcomes kept | 2,000 of 2,000 | one per event | yes |
| Phone punches with a position (NFR-02) | 1,997 punches in, as fast as they are taken (64 phones at a time), one in twenty sent twice | 18.4 s (109 a second) | under 15 min (10,000) | yes |
| Phone punches with a position (NFR-02) | One punch at that peak, on the server: median / p95 | 478 ms / 1363 ms | p95 under 3 s (NFR-01, without the network) | yes |
| Phone punches with a position (NFR-02) | Punches / evidence rows / exceptions with a review stored | 1,997 / 1,997 / 200 | 1,997 / 1,997 / 200: nothing lost, nothing twice | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the punches come as fast as they are taken (321 requests) | 46 ms / 109 ms (median 10 ms / 26 ms) | within 1.5 times | **no** |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the punches come as fast as they are taken | 0 of 325 | none | yes |
| Phone punches with a position (NFR-02) | One punch at the pace of NFR-02 (10,000 in 15 min; 1,333 punches out sent): median / p95 | 37 ms / 66 ms | p95 under 3 s (NFR-01, without the network) | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the punches come at the pace of NFR-02 (5,549 requests) | 45 ms / 45 ms (median 11 ms / 11 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the punches come at the pace of NFR-02 | 0 of 5550 | none | yes |
| Stopped | scenario tasks | An exception has been raised that is likely due to a transient failure. | runs to its end | **no** |
| Push fan-out of an announcement | Events the scenarios before left waiting (2,824), delivered | 4.3 s |  |  |
| Push fan-out of an announcement | Publishing to 1,999 people (the request HR waits for) | 0.5 s |  |  |
| Push fan-out of an announcement | Notices written and push messages queued (1,999 events): work / with the worker's 2 s passes | 11.2 s / 0.7 min |  |  |
| Push fan-out of an announcement | Push messages handed over (provider answer assumed 50 ms): work in 4 runs / with a run every minute | 105.8 s / 4.0 min |  |  |
| Push fan-out of an announcement | From publishing to the last phone, with the worker's schedules | 4.7 min |  |  |
| Push fan-out of an announcement | Notices / push messages | 1,999 / 1,997 | 1,999 / 1,998: one each (one person of the data has no phone) | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the announcement goes out (5,589 requests) | 45 ms / 43 ms (median 10 ms / 10 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the announcement goes out | 0 of 5590 | none | yes |
| Stopped | scenario copy | The copy was not masked: iam.field_policies.field_key: a production value is still present after masking | runs to its end | **no** |

## 6. 2,000 employees, after them

### Run of 2,000 employees, seed `s152`, 3 months at rest

Environment: 4 logical processors (Intel(R) Xeon(R) Processor @ 2.30GHz), 10.0 GiB memory, Unix 6.18.44.5705, .NET 10.0.16 (Release build); API hosts, worker and PostgreSQL on the same machine; PostgreSQL 16.16 (Ubuntu 16.16-0ubuntu0.24.04.1); settings effective_cache_size=13107208kB, jit=on, maintenance_work_mem=1048576kB, max_connections=300, max_wal_size=8192MB, random_page_cost=4, shared_buffers=5242888kB, synchronous_commit=on, work_mem=16384kB. Measured 2026-12-23 (UTC).

| Area | Measure | Result | Target | Met |
| --- | --- | --- | --- | --- |
| Data | Generation of the 1.0 customer | 47.5 s |  |  |
| Data | What 1.1 adds: 1,997 registered phones, 9,985 tasks at rest | 9.5 s |  |  |
| Data | Data hash of the 1.1 part (same seed, same day: same hash) | `bc4759fe6f1679e3fc05560170921407` |  |  |
| Morning synchronisation (NFR-10) | First full pull of 200 rows, 1,000 phones (32 at a time): all / one phone median / p95 | 2.6 s / 68 ms / 179 ms |  |  |
| Morning synchronisation (NFR-10) | 1,000 phones back after the night, 32 at a time (4 queued actions, item status, delta of 30 rows, first screens) | 55.6 s (1,080 phones a minute) |  |  |
| Morning synchronisation (NFR-10) | One phone, everything: median / p95 | 1731 ms / 2131 ms |  |  |
| Morning synchronisation (NFR-10) | One queued action / one delta pull / one screen read, p95 | 452 ms / 40 ms / 94 ms |  |  |
| Morning synchronisation (NFR-10) | An unchanged list asked again is not sent again (304) | 1,000 of 1,000 | all | yes |
| Morning synchronisation (NFR-10) | 4,000 queued actions, 100 sent twice: accepted / punches / tasks started / progress notes stored | 4,000 / 1,000 / 1,000 / 1,000 | 4,000 / 1,000 / 1,000 / 1,000: nothing lost, nothing twice | yes |
| Resumable uploads | 200 photographs of 2 MB in pieces, 32 phones at a time, every second one cut off and resumed | 7.6 s (52.5 MB a second) |  |  |
| Resumable uploads | One photograph, all its pieces: median / p95 | 1129 ms / 1578 ms |  |  |
| Resumable uploads | One piece of 256 KB / putting the file together, scan and store, p95 | 88 ms / 489 ms |  |  |
| Resumable uploads | Photographs stored | 200 of 200 | each once | yes |
| Phone punches with a position (NFR-02) | 1,997 punches in, as fast as they are taken (64 phones at a time), one in twenty sent twice | 26.7 s (75 a second) | under 15 min (10,000) | yes |
| Phone punches with a position (NFR-02) | One punch at that peak, on the server: median / p95 | 830 ms / 957 ms | p95 under 3 s (NFR-01, without the network) | yes |
| Phone punches with a position (NFR-02) | Punches / evidence rows / exceptions with a review stored | 1,997 / 1,997 / 200 | 1,997 / 1,997 / 200: nothing lost, nothing twice | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the punches come as fast as they are taken (764 requests) | 48 ms / 74 ms (median 12 ms / 18 ms) | within 1.5 times | **no** |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the punches come as fast as they are taken | 0 of 765 | none | yes |
| Phone punches with a position (NFR-02) | One punch at the pace of NFR-02 (10,000 in 15 min; 1,333 punches out sent): median / p95 | 36 ms / 65 ms | p95 under 3 s (NFR-01, without the network) | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the punches come at the pace of NFR-02 (5,529 requests) | 47 ms / 45 ms (median 11 ms / 11 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the punches come at the pace of NFR-02 | 0 of 5530 | none | yes |
| Task updates | 1,997 tasks taken from assigned to submitted (7,988 updates), 32 phones at a time | 112.2 s (71 updates a second) |  |  |
| Task updates | acknowledge: median / p95 | 643 ms / 1038 ms |  |  |
| Task updates | start: median / p95 | 279 ms / 346 ms |  |  |
| Task updates | progress: median / p95 | 216 ms / 296 ms |  |  |
| Task updates | submit: median / p95 | 626 ms / 1070 ms |  |  |
| Task updates | Submitted tasks waiting for their review | 1,997 of 1,997 | every one | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the tasks are worked (4,507 requests) | 47 ms / 56 ms (median 11 ms / 12 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the tasks are worked | 0 of 4510 | none | yes |
| Push fan-out of an announcement | Events the scenarios before left waiting (10,710), delivered | 12.4 s |  |  |
| Push fan-out of an announcement | Publishing to 1,999 people (the request HR waits for) | 0.6 s |  |  |
| Push fan-out of an announcement | Notices written and push messages queued (1,999 events): work / with the worker's 2 s passes | 9.3 s / 0.7 min |  |  |
| Push fan-out of an announcement | Push messages handed over (provider answer assumed 50 ms): work in 1 runs / with a run every minute | 8.6 s / 1.0 min |  |  |
| Push fan-out of an announcement | From publishing to the last phone, with the worker's schedules | 1.7 min |  |  |
| Push fan-out of an announcement | Notices / push messages | 1,999 / 1,997 | 1,999 / 1,998: one each (one person of the data has no phone) | yes |
| Isolation (NFR-09, Q3) | Neighbour's p95 quiet / while the announcement goes out (964 requests) | 35 ms / 38 ms (median 9 ms / 9 ms) | within 1.5 times | yes |
| Isolation (NFR-09, Q3) | Answers that crossed customers while the announcement goes out | 0 of 965 | none | yes |
| Masked test copy (FR-KRN-TEN-05) | A database of 0.5 GB copied and masked | 0.8 min |  |  |
| Masked test copy (FR-KRN-TEN-05) | of which register / backup / restore / rehome / keys / mask / admin / activate | 0.0 s / 8.3 s / 18.6 s / 0.7 s / 0.0 s / 22.4 s / 0.1 s / 0.0 s |  |  |
| Masked test copy (FR-KRN-TEN-05) | Original last names left in the copy | 0 | none | yes |
