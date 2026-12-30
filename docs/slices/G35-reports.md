# G35. Reports: files, delivery and missing reports (Release 1; CR-267, R-3941 to R-3950)

Model: Opus, high (class B: rights, positions and what a file holds). Fresh review before merging.
Requirements: FR-HRM-RPT-01, -02, -05, -06, FR-HRM-ATT-19, FR-HRM-LVE-10, FR-HRM-TFA-54, -58, FR-HRM-REC-14, FR-HRM-WSP-30, FR-ADM-DAT-04, FR-ADM-OPS-10 (lines B167, B168, B169, B171, B172, B173 of `docs/release/release-1-gaps.md`).
Rulings: R-3260 (A and B are built in Release 1), R-3476 (the map role), CR-083 (recommendations stand).
Migrations: slice code S1.135 (views only).

## Checked in the code before building

All six lines hold.

## Build

1. **B168** (R-3941). A file of an attendance or leave report shows the names of department, branch and place in the language of the file, and its times in the company's own time; the heading of such a column names the time zone. One helper does it (`Reports/ReportFiles.cs`) and the files of the task and recruitment reports use it too. The rows, the data scope and the field rules stay those of the page: the helper only puts a name in the place of an identifier the row already had.
2. **B169** (R-3942). "Export" on the task reports and the recruitment reports, for exactly the filter on show. Only for who may save files (`itg.exports.run`), as on every other report; a report that names people still needs the right to see individuals.
3. **B172** (R-3943). An exit is counted on the last working day: in the list of movements, on the HR dashboard, in the attrition and on the executive dashboard, which all read the same rows. New view `hrm.rpt_hr_movement_days` (the older one stays). The headcount of a day does not change: somebody is counted on the last working day.
4. **B173** (R-3944 to R-3946). Three attendance reports with file and schedule:
   - `corrections`: every correction request with its state, who decided it (employee number), and the hours from the request to the decision; for one that waits, its age in days.
   - `field_duty`: every field-duty assignment and every request for field duty that has not become one, with its state, its places and the days attended and absent by the day results. No position.
   - `site_days`: people present, late, absent, on leave, on duty and so on per day and place, and the people who checked in away from their place (remote) or on field duty. Counts only and located by the company alone, as `location_sites`: a grant for a team sees nothing.
5. **B167** (R-3947). HR Administrator gets `itg.report_schedules.manage`. Whoever manages schedules without the right to read all of them (`itg.report_schedules.read`, tenant administrator) sees, changes, pauses and ends only schedules of reports they may read themselves for that company. Each file is still made with the rights of the person who gets it (R-1595).
6. **B171** (R-3948, R-3949). Ready-made role `map_viewer` with `hrm.location_map.executive` and `hrm.tasks.map_executive`, its own account and its own notices as every ready-made role, and nothing else. Giving it (to a person or a group) always waits for a second person, also when the customer switched that rule off or the giver holds the role. The two pages open with these rights alone: counts for each place, and the names of the places come with the answer.

## Data design (D-35)

No table and no column. Views: `hrm.rpt_hr_movement_days`, `hrm.rpt_att_corrections`, `hrm.rpt_att_field_duty`, `hrm.rpt_att_place_days`. No new permission.

## Not in this part

Personal details in reports and files (X3, #539), the words for coded values in files (B176), internal numbers on the recruitment page (C194), roles beside `map_viewer` (G26).

## State at the pause (2026-12-30, until Monday 4 January)

The branch holds a beginning that **has not been compiled or tested since the changes below**; the joined branch it started from built without warnings.

- **Written:** the four views and functions in `rules.yaml` with their generated migration (`V202612240542__hrm__functions_s1_135.sql`, sorts after S1.125, which it needs; not yet applied to a database). B172: the movements read `hrm.rpt_hr_movement_days`. B168: `Reports/ReportFiles.cs`, called by the file readers of the attendance, leave, task and recruitment reports; `ExportColumn.TimeZone` and `ExportQuery.CompanyId` (additive) and the zone in the heading (`ExportJobs.cs`).
- **Next for B168 and B172:** `using Erp.Hrm.Infrastructure.Reports;` is still missing in the leave and recruitment readers; build; a unit test that reads the row classes against `ReportFiles.Records` and `Moments`; tests of the files; the texts that say "on the last working day" (`reports.hr.movements.description`, `hrDash.attrition.explain`; not the executive definitions, which the phone carries); release note on what older figures change (an exit on the last day of a month moves to that month).
- **B173, not begun in C#:** codes `corrections`, `field_duty`, `place_days` in `AttendanceReportCodes`; row classes that implement `INamedRow` (X3 then shapes their names by itself); `field_duty` is a function with the company's zone, so `ResolvedFilters` needs it, and its rows from `hrm.duty_requests` are judged by the scope of that table, the others by that of the assignments; `place_days` located by the company alone; `report-catalogue.json`, `reports.{en,ur}.json`, `reports.tsx` (KNOWN, VALUE_TEXTS, STATUSES), the words of the day results for the counts.
- **B169, not begun:** `ExportButton` in `task-reports.tsx` and `recruitment-reports.tsx`. By the ruling of G1 recruiters and managers with a ready-made role do not hold `itg.exports.run`, so they see no button.
- **B167, not begun:** the right for `hr_admin` with `announced`; the rule of item 5 in `ReportScheduleService` (list, one, change, pause, end, runs, failures); whether HR may use the picker of recipients on the form.
- **B171, not begun:** the role, both rights on the list `reserved`, `BaselineWildcardTests`; a module names rights whose giving always waits for a second person (`NeedsSecondPersonAsync`); `/time/map` opens with `hrm.location_map.executive` alone; the answer of the task map carries the names of its places.
- **Overlap seen:** X3 (#539) changes `AttendanceReportService`, `ReportDefinitions`, `ReportRows`, both file readers, `LeaveReportService`, `HrReportService`, `ReportScheduleService` and `ReportDelivery`; the readers will conflict in a few lines, both sides are kept. X3 also leaves the names of people out of files that are sent by themselves, which opens the HR reports to B167.
