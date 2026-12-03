# 2026-12-03 Leave liability value (R-199, R-502)
Build session of the coordinator (CR-082). Model: Sonnet 5.5, medium effort (class D, no fresh review: no pay rule, ledger or table changed). Rulings R-519 to R-522; R-199 closed.

## Built
The dashboard's "leave liability" tile and the leave report now put a money value on unused leave. Each person in the balance summary (same filters and data scope, so counts equal lists) is **valued**, **not paid out** (policy lets none be paid) or **cannot be valued** with the reason; nobody is dropped and a missing rule is never zero.
The value is the final settlement's own leave formula over the units the leave policy pays out. Money shows only with the salary class (totals only when every valued person is visible) and is access-logged; units and counts always show.

## Files to open next
`Erp.Hrm.Application/Leave/{LeaveValuationRules,LeaveLiabilityContracts}.cs` (pure rules; `LeaveEncashmentRules.Decide` is now shared with `LeaveEncashmentCalculator`), `Erp.Hrm.Infrastructure/Leave/Reports/LeaveLiabilityService.cs`, `Reports/HrReportService.Dashboard.cs` (`LeaveTileAsync`: `valuation`, `valuationDrill`),
`Erp.Hrm.Api/Leave/LeaveEndpoints.cs` (`GET /api/hrm/leave/liability`, permission `hrm.leave_reports.read`), web `hrm/leave-liability.tsx` (panel under the balance summary), `hr-dashboard-tiles.tsx` (`LeaveValue`), `api/leave-reports.ts`, `api/hr-reports.ts`.

## Tests added
Integration `Leave/LeaveLiabilityTests` (3), `HrDashboardTests` (leave tile and the no-pay-figure guard updated, 7), `HrmProbe` (+1 route, shard 1). Unit `LeaveValuationUnitTests` (4). Web `leave-reports.test.tsx` (+2), `hr-dashboard.test.tsx` (tile updated).

## Decisions and numbers
No table, migration, setting, job, event or package. Not an `ILiabilityCalculator` (R-519): no accrual and no journal fact. Server text `errors.hrm.leave.value.no_leave_policy`; web texts in the lazy `leave-reports` and `hrReports` catalogues. Shell 276.8 KB.

## Open
R-522 (5,000-person limit, today's pay, Urdu review), R-062, the payroll practitioner's confirmation of the formula in the customer's `final_settlement` policy.
