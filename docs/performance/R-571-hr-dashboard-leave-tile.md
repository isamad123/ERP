# R-571 HR dashboard after the leave tile stopped valuing (measured 2026-12-08)

Change: the dashboard's leave tile shows leave units only; the value of unused leave is worked out on request (`GET /api/hrm/leave/liability`, unchanged). Slice `docs/slices/R-571-hr-dashboard-leave-tile.md`.

## After the change: existing test `HrDashboardPerformanceTests` (Release build, same method as `S1.51b-hr-dashboard.md`)
| Employees | Dashboard median | Dashboard p95 |
| --- | --- | --- |
| 2,000 | 108 ms | 132 ms |
| 5,000 | 154 ms | 178 ms |

Target (architecture reference section 12): p95 under 2 s. Met.

## Before the change (recorded, not re-measured)
S1.52b load run (R-571): p95 9.5 s, median 6.2 s at 2,000 employees; 4.1 s p95 at 50,000.

## What this does and does not prove
- The 2026-12-08 figures come from a customer without leave balances, so the old tile would also have been quick on that data. The "before" figures are the S1.52b load run's, which had balances. The cause is removed by construction: the dashboard no longer calls the valuation (test `S151b_..._R_571` asserts no `valuation` in the answer).
- The full load scenario (`LoadScaleTests`, which has leave balances) could not be re-run today: it stops in its nightly attendance step with 3,333 days against the `>= 2 x clones` assertion at 2,000 employees (run on a Tuesday; the last two days include the weekly off). I did not weaken it. Recorded as R-586 for the coordinator.
