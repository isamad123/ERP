# Load and scale test (slices S1.52 and S1.76c)

The release 1.0 load test: a deterministic synthetic customer of up to 50,000 employees, the scenarios that measure it against GHR-01, NFR-01, NFR-02 and
NFR-09, and a small neighbour customer on the same PostgreSQL server. Results and the reference machine: `docs/performance/release-1.0-load-report.md`.

The Release 1.1 scenarios (S1.76c) use the same customer, give everybody a registered phone and add tasks, applications and a neighbour of their own; results:
`docs/performance/release-1.1-load-report.md`.

## What is where
- `sql/` the bulk copy steps of the generator, run in file order by `tests/Erp.IntegrationTests/Load/LoadGenerator.cs` as the server's administrator with
  triggers off (`session_replication_role = replica`). Every step copies rows the real application wrote for three template employees (one per shift), with new
  keys made from the seed (`md5(seed:kind:number)`) and varied values made from the same hash. `90-hash.sql` is the data hash.
- `tests/Erp.IntegrationTests/Load/LoadGenerator.cs` drives the API for what a customer's people would make (company, units, shifts, policies, components,
  structure, TEST ONLY tax rule, template employees with pay, rosters, punches, leave, a loan, devices, the month before the payroll month locked through every
  stage), then runs `sql/`.
- `tests/Erp.IntegrationTests/Load/LoadScaleTests.cs` the scenarios (`[Trait("Suite", "Load")]`; the normal integration run leaves them out).
- `sql/50-phones.sql`, `60-tasks.sql` and `95-hash-1-1.sql`, `tests/Erp.IntegrationTests/Load/Release11World.cs` what 1.1 adds: a user, a phone with a device-bound session, an accepted location
  notice and a sealed push token per employee, an attendance site with its boundary, tasks at rest and fresh ones; its own data hash.
- `tests/Erp.IntegrationTests/Load/Release11LoadTests.cs` (phones) and `Release11LoadTests.Office.cs` (push, pages, recruitment, export, payroll comparison, masked copy) the 1.1 scenarios. A
  scenario that stops is written in the report as a miss and the ones after it still run; its whole error is in the log beside the report.
- `tests/Erp.IntegrationTests/Load/LoadNeighbour.cs` the neighbour's people at work and the probes across customers; `LoadMeasure.cs` timings, the report and the host settings
  (`ProductionHost`: the caches and connection pools of production, which the other tests switch off).
- `tests/Erp.IntegrationTests/Load/LoadGeneratorTests.cs` builds a small customer twice with the same seed in the normal suite and compares the data hashes.
- `.github/workflows/load-test.yml` the manual workflow (ruling Q4).

## Run it
From the repository root, with PostgreSQL 16 as in `CLAUDE.md` (local server, `ERP_TEST_PG` set) and a Release build:

```
dotnet build tests/Erp.IntegrationTests -c Release -v q
ERP_LOAD_EMPLOYEES=50000 ERP_LOAD_HISTORY_MONTHS=24 ERP_LOAD_REPORT=$PWD/load-report.md \
  dotnet test --project tests/Erp.IntegrationTests --no-build -c Release --filter-class "*.LoadScaleTests"          # the 1.0 scenarios
ERP_LOAD_EMPLOYEES=50000 ERP_LOAD_HISTORY_MONTHS=6 ERP_LOAD_REPORT=$PWD/load-report.md \
  dotnet test --project tests/Erp.IntegrationTests --no-build -c Release --filter-class "*.Release11LoadTests"      # the 1.1 scenarios: load-report.1.1.md
```
`--filter-trait "Suite=Load"` runs everything (four customers one after another, the executive dashboard and the restore drill included): plan the disk for it.

| Variable | Meaning | Default |
| --- | --- | --- |
| `ERP_LOAD_EMPLOYEES` | employees of customer A (three are the API's templates) | 2,000 |
| `ERP_LOAD_HISTORY_MONTHS` | months of attendance days and payroll results at rest, the payroll month included | 24 |
| `ERP_LOAD_SEED` | seed (letters and digits) | `s152` |
| `ERP_LOAD_PAY_LANES`, `ERP_LOAD_PAY_CHUNK` | `hrm.pay.max_parallel_chunks` and `hrm.pay.chunk_size` for the measured payroll run | the customer's defaults |
| `ERP_LOAD_CLOCK_HOURS` | hours to move the harness clock forward before building (to run the scenario at another weekday or time of day; R-586) | 0 |
| `ERP_LOAD_REPORT` | file for the Markdown results (also written to the temporary folder); the 1.1 scenarios put `.1.1` before its extension and write `.1.1.log` beside it | none |
| `ERP_LOAD_ONLY` | the 1.1 scenarios to run, comma separated: `sync`, `uploads`, `queue`, `punches`, `tasks`, `push`, `pages`, `recruitment`, `export`, `parallel`, `copy` | all |
| `ERP_LOAD_PUSH_MS` | the wait of the push provider's double before it answers (an assumption, not a measurement of the real provider) | 50 |

The data is built around the payroll month of the run's date (last month), so the same seed gives the same data hash on the same day; another day moves the
windows of rosters and punches. Disk: about 0.6 GB per 1,000 employees and 24 months (50,000 employees and 24 months: see the report).

## Not here
The network and the phone themselves (times here are the server's; screens and cold start are the manual emulator workflow `mobile-device-test.yml`), the push provider's own speed, the disaster
recovery drill (S1.53). k6 (spec 01 section 5.8) is not used: it is AGPL (D-09);
the scenarios drive the real API in process instead.
