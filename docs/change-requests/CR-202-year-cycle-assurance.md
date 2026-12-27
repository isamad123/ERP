# CR-202: Year-cycle assurance (year simulation suite and monthly tie-out report)

Status: **APPROVED by the product owner on 2026-12-25 ("Yes, raise the change request and start the year simulation suite").** Release 1 (CR-200). Class B (payroll, tax, leave, loans). Numbers: CR-202, R-2110 to R-2129.

## Why
Tests today check one date or one case at a time. The product owner needs evidence that month-end and year-end calculations (salary disbursement, tax, year-end tax certificates, leave quota, loan paid and pending, provident fund, journal) stay correct when the clock moves across many months.

## Part 1: year simulation suite (this build)
An automated suite (`Suite=YearCycle`, run in CI on a schedule and manually, never a required check) that runs a deterministic synthetic company through at least 14 months with the injected clock moved month by month (Asia/Karachi company dates, same seed gives identical results, no wall-clock dependence):
- people: hires, leavers (before and after month end), transfers, salary revisions with backdating, unpaid leave, paid leave, overtime, lateness penalties;
- money: loans (flat and reducing, skips, early settlement), advances, bonuses, early salary release (CR-201, when merged), expense claims, held salary, off-cycle corrections, provident fund contributions and profit allocation;
- statutory: **only fictional test tables and rules** (`test.*`, no real rate in code or tests);
- cycles: monthly runs through every stage, attendance locks, a tax year-end with certificates, a leave year-end with carry-forward and expiry, a retro true-up, a reopen and correction by reversal.
After every month and at each year-end it asserts **invariants** (each failing names the employee, month and figure):
1. every payslip: lines add up to net; gross, deductions and net recompute from the stored snapshot by the pure engine (oracle);
2. payment files add up to the run's net and every paid line matches its result;
3. loans: principal outstanding + paid = original for every loan every month; ledger never negative; installments on schedule;
4. leave: opening + accrued − used − expired − encashed ± adjustments = closing for every type; carry-forward lots keep their expiry;
5. tax: year-to-date at each month equals the sum of that year's lines; tax paid over the year equals the year's liability by the rule; each certificate equals the sum of its payslips (provisional until the year is closed);
6. contributions and provident fund ledger agree with the payslips; company fund liability agrees;
7. the journal of each month adds up to the payroll totals and nets early payments;
8. a locked run, a closed period, a locked attendance period and a finalized document never change (hash of stored rows before and after later months);
9. a second run of the whole simulation with the same seed produces the same results hash.
A readable report (`docs/performance/` style: a table per month and invariant with pass or fail and the figures) is written as a build artifact so the product owner can read it, not only see green ticks.

## Part 2: monthly tie-out report (separate small part, after part 1)
**Left out of Release 1 for now by the product owner on 2026-12-26 (R-2641).** The simulation has tie-out tables of its own (S1.83c, R-2370).

A read-only report for payroll and finance: for a chosen month and company the totals that must agree (payslips, bank file, journal, loan ledger movement, leave ledger movement, tax withheld, contributions) with differences listed and a status word; permission and salary-class rules as for payroll reports; export; English and Urdu; web page.

## Not in scope
Statutory values (the payroll and tax professional validates the pack; the parallel run S1.62a remains the proof against the current system); real customer data.

## Order
Part 1 server/test-only (class B review of the oracle design and the invariants), then part 2.
