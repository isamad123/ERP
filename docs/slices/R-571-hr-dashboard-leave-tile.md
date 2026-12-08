# R-571 HR dashboard: leave tile shows units, the value is worked out on request
Status: APPROVED (product owner, 2026-12-08, on the register's recommendation; CR-083). Reserved numbers: R-584, R-585.
Class: C        Model: **Sonnet 5.5, medium effort**. No fresh review needed (no design, tenancy, permission, payroll, audit or licensing change).
Requirements (release 1.0): FR-HRM-RPT-01, FR-HRM-RPT-04 (dashboard tiles, counts equal lists), NFR-01 (a standard page answers at p95 under 2 s), GHR-06 (salary class on money), R-199 and R-502 (the leave value stays; only where it is worked out moves).
Decisions and findings: R-571 (the dashboard's leave liability tile values everyone in scope by the encashment formula, about 3 ms each, up to 5,000 people: 6 to 15 s for customers of 2,000 to 5,000 employees), R-199, R-502, R-570.
Depends on: S1.51b, the leave liability value (2026-12-03), S1.52b.

## Goal
The HR dashboard answers within the page target for any customer size. The leave tile keeps showing balances by leave type in their own units; the value of unused leave is no longer worked out while the dashboard loads.

## Build (the register's recommendation, taken as the ruling)
1. `HrReportService.Dashboard.cs`: the leave tile no longer calls `ILeaveLiabilityService`; the answer has no `valuation`. `valuationDrill` stays (code `leave_liability`, same filters) so a screen can open the valuation.
2. The valuation itself is unchanged: `GET /api/hrm/leave/liability` (`LeaveLiabilityService`, permission `hrm.leave_reports.read`, salary class on money, access log, 5,000-person engineering limit) and the panel on the leave balance report screen (`/time/leave-admin/reports`).
3. Web: the tile shows the units and a note with a link to the leave report where the value is asked for; the unused texts are removed and the new one is added in English and Urdu (`hrReports.{en,ur}.json`).
4. Tests: the tile test says no `valuation` is answered and the drill is present; the web tile test; the existing leave liability tests keep proving the valuation. Tenant isolation: no endpoint was added or changed in access, so the suite is run unchanged.
5. Measure the dashboard at 2,000 and 5,000 employees (`docs/performance/R-571-hr-dashboard-leave-tile.md`).

## Not built
No set-based valuation in the database (the fallback in the register): not needed once the tile stops valuing. The valuation endpoint's own speed for a large filter is unchanged and is the user's explicit request.

## Acceptance
The HR dashboard p95 is under 2 s at 2,000 and 5,000 employees on the reference machine; the leave tile equals its balance report; no pay or salary figure is in any tile; English and Urdu texts present.
