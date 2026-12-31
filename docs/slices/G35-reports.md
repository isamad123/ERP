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
   - `place_days`: people present, late, absent, on leave, on duty and so on per day and place, and the people who checked in away from their place (remote) or on field duty. Counts only and located by the company alone, as `location_sites`: a grant for a team sees nothing.
5. **B167** (R-3947). HR Administrator gets `itg.report_schedules.manage`. Whoever manages schedules without the right to read all of them (`itg.report_schedules.read`, tenant administrator) sees, changes, pauses and ends only schedules of reports they may read themselves for that company. Each file is still made with the rights of the person who gets it (R-1595).
6. **B171** (R-3948, R-3949). Ready-made role `map_viewer` with `hrm.location_map.executive` and `hrm.tasks.map_executive`, its own account and its own notices as every ready-made role, and nothing else. Giving it (to a person or a group) always waits for a second person, also when the customer switched that rule off or the giver holds the role. The two pages open with these rights alone: counts for each place, and the names of the places come with the answer.

## Data design (D-35)

No table and no column. Views: `hrm.rpt_hr_movement_days`, `hrm.rpt_att_corrections`, `hrm.rpt_att_field_duty`, `hrm.rpt_att_place_days`. No new permission.

## Not in this part

Personal details in reports and files (X3, #539), the words for coded values in files (B176), internal numbers on the recruitment page (C194), roles beside `map_viewer` (G26).

## State

Built on 2026-12-31, with `main` as of `c2286d64`. Handoff: `docs/handoff/2026-12-31-G35.md`.
