# R-582: read-only list of loaded return and certificate objects (G2, ruling R-581)

Built: `GET /api/hrm/compliance/template-objects` and the tab "Loaded layouts" in `/payroll/compliance`. It lists the `hrm.statutory_return_templates` rows of kind return and certificate per company and version with status, pack of origin, the pack object's validation record (from the pack item view, R-580) and whether the document layout it names is ready in English and Urdu.

Not built, by ruling: any editor, any new table, any change to R-550/R-560. Reading validation needs `cfg.installed_packs.read`; without it the list still shows, without origin and validation, and the screen says so.

Files: `Erp.Hrm.Infrastructure/Compliance/ReturnObjectCatalogue.cs`, `ComplianceEndpoints.cs`, `web/apps/web/src/modules/payroll/compliance-objects.tsx`, `api/compliance.ts`, texts `compliance.{en,ur}.json` (keys `cpl.obj.*`, `cpl.tab.objects`).
Tests: `tests/Erp.IntegrationTests/Packs/ReturnObjectListTests.cs`, `HrmProbe` (+1 route), `compliance-objects.test.tsx`.
