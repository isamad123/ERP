# CR-201: Early salary release (a full early payslip, balanced at month end)

Status: **APPROVED by the product owner on 2026-12-25 ("Yes, write the change request and go ahead for it's development").** Release 1 (one release, CR-200). Class B (payroll, payslips, journal). Numbers reserved: CR-201, R-2090 to R-2109.

## Why
Employers sometimes pay the whole month's salary early (Eid, Christmas; for all staff or a few) with a payslip on that date, e.g. on the 17th, 21st or 25th, and pay the rest on the normal date at month end. Today the system has the advance run (S1.39b: a one-off payment recovered by the month-end run) but no full early slip, and a regular run cannot be calculated before month end because attendance locks for the whole period at calculation (FR-XM-26).

## What is built
A new off-cycle run kind **early_salary** (`PayRunKinds`), made for a pay period that is still open, for chosen employees (named, by S1.23 rule or by unit, with the same company and data scope as other runs):
1. **Projection:** the engine calculates the period from facts known on the release date: attendance, leave, overtime and adjustments up to that date; **days after it are assumed as the shift plan says (present on working days)**; the snapshot says so (`projectedFrom`). Statutory calculators (tax, contributions) run unchanged over the projected month; their amounts are marked **provisional**. No statutory value or rule in code.
2. **Share paid early:** HR states a percentage (up to 100%) or a fixed cap of the projected net, per run, no default. Amounts are exact decimals, rounded as the run's rounding rule says.
3. **Slip:** a payslip is produced on locking, marked "early payment, provisional", with the projected lines and the amount paid. Payment batch and bank file as for other runs.
4. **Locking:** locks the run only. **It never locks attendance** (FR-XM-26 stays: attendance locks once, at the regular run's calculation). The early run's results are frozen as for any locked run (FR-XM-05).
5. **Month end:** the regular run of the same pay period calculates the true month and shows, for each person who had an early payment, a line **"already paid (early release)"** equal to what was paid early, taking it off the net. A positive remainder is paid; a negative one (overpaid, e.g. unpaid days after the release) is carried forward and shown on the slip, and later regular runs recover it in part, month after month, up to what the existing recovery cap leaves after loan installments (R-2096, R-2097), or up to the month's net when the company set no cap (R-2098); the net is never negative. Tax and contributions are calculated once, finally, in the regular run; the early slip's provisional figures are never added again (a reader that sums by year leaves early_salary runs out for tax and contribution totals, as for pass_through runs).
6. **Journal:** the early payment is its own payment fact (FR-XM-27: one summarised payroll journal per company at month end, netted against it).
7. **Separation before month end:** the final settlement recovers any early payment not yet balanced (open item), as for loans.
8. **Controls:** nobody approves their own early release, the people paid are subjects of the approval (FR-XM-32), approval by a second person with the run's normal route, a reason and dates recorded, every step audited; the window opens only when the pay group's setting `hrm.pay.early_release_enabled` is on (off by default; changing it is a held change); a person can have at most one early release per pay period (database rule); early run cannot be reopened; correction by reversal only.
9. **Screens (web):** create, preview (who, projected net, share, provisional tax and contributions), approve, lock, payments; the month-end run page shows the balancing line; texts English and Urdu.

## Rulings (recommendations, pre-approved by CR-083)
- R-2090: early slip shows tax and contributions as provisional amounts from the same calculators; month end is final.
- R-2091: a negative final balance is recovered up to the existing recovery cap and carried forward; the net never goes negative. (In part, one cap shared with loans, loans first: R-2096 to R-2098, coordinator 2026-12-25.)
- R-2092: attendance locking and the regular run are unchanged; the early run never locks attendance.
- R-2093: setting `hrm.pay.early_release_enabled` per pay group, off by default, held to change. (The settings service has no pay-group level, so it is the pay group's field `early_release_enabled`: R-2099.)
- R-2094: one early release per person per period; separation recovers an unbalanced one.
- R-2095 (for the payroll practitioner, not code): whether employers want the provisional tax shown or hidden on the early slip; a presentation setting `hrm.pay.early_slip_show_provisional_tax` (default shown) is allowed.

## Not in scope
Statutory rules, a different early date per person within one run, partial days, bank-specific file layouts beyond the existing template mechanism.

## Order
One part server (engine kind, projection, balancing line, rules, tests, isolation, journal fact), then screens. Fresh Opus review of the server part.

## Rulings after the fresh review (2026-12-25)
R-2170 to R-2179 in `docs/registers/risks-and-changes.md`: only a month that has begun may be paid early, on a day from today to its last day; one early release a person and day whatever the pay group; a reversal that leaves
nothing to pay marks the run paid; a write-off never forgives more than was asked for; the approver is told when the maker is paid, and a run that pays every approver is refused before review; comparisons use the net before
"already paid"; the shipped month-end slips show what was paid early and what is carried.
