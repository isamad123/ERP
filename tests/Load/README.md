# Load and scale test (slice S1.52)

The release 1.0 load test: a deterministic synthetic customer of up to 50,000 employees, the scenarios that measure it against GHR-01, NFR-01, NFR-02 and
NFR-09, and a small neighbour customer on the same PostgreSQL server. Results and the reference machine: `docs/performance/release-1.0-load-report.md`.

## What is where
- `sql/` the bulk copy steps of the generator, run in file order by `tests/Erp.IntegrationTests/Load/LoadGenerator.cs` as the server's administrator with
  triggers off (`session_replication_role = replica`). Every step copies rows the real application wrote for three template employees (one per shift), with new
  keys made from the seed (`md5(seed:kind:number)`) and varied values made from the same hash. `90-hash.sql` is the data hash.
- `tests/Erp.IntegrationTests/Load/LoadGenerator.cs` drives the API for what a customer's people would make (company, units, shifts, policies, components,
  structure, TEST ONLY tax rule, template employees with pay, rosters, punches, leave, a loan, devices, the month before the payroll month locked through every
  stage), then runs `sql/`.
- `tests/Erp.IntegrationTests/Load/LoadScaleTests.cs` the scenarios (`[Trait("Suite", "Load")]`; the normal integration run leaves them out).
- `tests/Erp.IntegrationTests/Load/LoadGeneratorTests.cs` builds a small customer twice with the same seed in the normal suite and compares the data hashes.
- `.github/workflows/load-test.yml` the manual workflow (ruling Q4).

## Run it
From the repository root, with PostgreSQL 16 as in `CLAUDE.md` (local server, `ERP_TEST_PG` set) and a Release build:

```
dotnet build tests/Erp.IntegrationTests -c Release -v q
ERP_LOAD_EMPLOYEES=50000 ERP_LOAD_HISTORY_MONTHS=24 ERP_LOAD_REPORT=$PWD/load-report.md \
  dotnet test --project tests/Erp.IntegrationTests --no-build -c Release --filter-trait "Suite=Load"
```

| Variable | Meaning | Default |
| --- | --- | --- |
| `ERP_LOAD_EMPLOYEES` | employees of customer A (three are the API's templates) | 2,000 |
| `ERP_LOAD_HISTORY_MONTHS` | months of attendance days and payroll results at rest, the payroll month included | 24 |
| `ERP_LOAD_SEED` | seed (letters and digits) | `s152` |
| `ERP_LOAD_PAY_LANES`, `ERP_LOAD_PAY_CHUNK` | `hrm.pay.max_parallel_chunks` and `hrm.pay.chunk_size` for the measured payroll run | the customer's defaults |
| `ERP_LOAD_CLOCK_HOURS` | hours to move the harness clock forward before building (to run the scenario at another weekday or time of day; R-586) | 0 |
| `ERP_LOAD_REPORT` | file for the Markdown results (also written to the temporary folder) | none |

The data is built around the payroll month of the run's date (last month), so the same seed gives the same data hash on the same day; another day moves the
windows of rosters and punches. Disk: about 0.6 GB per 1,000 employees and 24 months (50,000 employees and 24 months: see the report).

## Not here
Mobile network targets (Release 1.1), the disaster recovery drill (S1.53), geo-attendance peaks (1.1). k6 (spec 01 section 5.8) is not used: it is AGPL (D-09);
the scenarios drive the real API in process instead.
