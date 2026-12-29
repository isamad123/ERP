# G10. Attendance pages and reports (Release 1; CR-248, R-3299, R-3558 to R-3567)

Model: Sonnet (class C).
Requirements: FR-HRM-ATT-06, -12, -18, -19, -28, -61, FR-HRM-RPT-02, FR-HRM-WSP-02 (lines A20, B19 to B22, B63, B66, B107 of `docs/release/release-1-gaps.md`).
Ruling: R-3260.

## Checked in the code before building

All eight lines hold.

## Build

1. **B66** (R-3299). Choosing a department in the attendance dashboard, the attendance, leave and HR reports and the HR dashboard takes the department and its sections (`IOrgStructure.SubtreesAsync`, as of today), as the executive dashboard does.
2. **A20** (R-3558). One rule for lateness: on a flexible shift the live page and "My team" count from the start of the core hours, as the day's result does.
3. **B20**. The shift page has the parts of a shift (from, to, work or break).
4. **B21**. The roster's day dialog chooses the site of a working day, or takes it away.
5. **B22** (R-3559). The person whose turn it is to approve overtime can first set fewer minutes (never more than asked or worked). The approval then allows at most that; sent back or rejected, the figure is cleared. A later step may set it again within what was asked. New column `hrm.overtime_entries.allowed_minutes`.
6. **B19** (R-3560). The exception list filters by department (with its sections) and site. Several open location exceptions can be ticked and accepted or rejected at once where HR may decide them one by one today; each is decided by the same call, and each refusal is named. A review that runs stays in Approvals, where deciding several works when the company switched it on.
7. **B63** (R-3561). An overtime report: every entry with worked, asked and approved minutes and its state; "not claimed" is a state to filter by. Same rights, scope and export as the other attendance reports.
8. **B107**. Reports name their columns and values in words; identifiers are not columns; status and source are choices.

## Data design (D-35)

One column: `hrm.overtime_entries.allowed_minutes` (int, optional, more than 0). One view: `hrm.rpt_att_overtime`. No new table and no new permission.

## Not in this part

Reports chapter lines B167 to B173 (G35). Phone screens.
