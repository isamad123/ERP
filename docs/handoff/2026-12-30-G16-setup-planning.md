# Handoff: G16, set-up, planning and saved reports (2026-12-30)

**Built** (lines B83, B84, B64, B13, B14; slice `docs/slices/G16-setup-planning.md`; CR-260, R-3847 to R-3854). No migration.
- **B83** HR items in `Access/setup-tasks.json`, checks in `Erp.Hrm.Infrastructure/Setup/HrmReadinessChecks.cs`; approvers through the new kernel `IApproverDirectory`; a task may name a licence `feature`.
- **B84** `IOwnFieldDemand` (API host: not a phone session; worker: never) and `CustomWrite.Sent`; web `app/own-fields.tsx` on hire, rehire, employee page (`PUT /api/hrm/employments/{id}/custom`), leave apply, change and view.
- **B64** `modules/hrm/hr-report-views.tsx` on `/people/reports`.
- **B13** `modules/hr/positions-restructure.tsx`; the preview names a second change of one position (R-3854).
- **B14** picker in `headcount-plans.tsx`; `ReplaceLinesAsync` takes only the plan company's requests.

**Watch.** Tests that take a company live for payroll now send `overrideReason` (the rigs are not fully set up). `EmploymentTermsContracts`, `EmploymentService.Moves`, `RestructureService`, `employee-hire*`, `employee-moves`, `employee-profile` and `api/employees.ts` also change on G3's branch: merge by keeping both.

**Page sizes.** Leave is at its allowance (69 of 69 KB) and administration at 283.8 of 284 KB: the next text there needs a trim.

**Not done.** The phone shows no own fields (R-3849). A transfer between companies does not carry employment own fields; HR fills them on the employee's page.

## Joined with the shared branch (2026-12-30)
`claude/pensive-thompson-5rhpe1` (PR #538) is merged in, both sides kept. Size budgets: the shared branch alone is inside every allowance; with G16 four groups are over. A builder raises none (R-1820, R-3568), so the budget file is unchanged and `web-checks` stays red on this until the coordinator decides.

| Group | Shared branch | With G16 | Allowance |
| --- | --- | --- | --- |
| shell-and-design-system | 81.1 | 82.1 | 82 |
| people-organisation | 212.2 | 217.6 | 215 |
| self-service-reports | 69.7 | 71.4 | 70 |
| administration | 287.1 | 288.1 | 288 |
