# CR-230 Leave: repairs after the leave test chapter (Release 1)

Ruling numbers R-3230 to R-3249. Class B (leave ledger, workflow title in the kernel, final settlement): fresh Opus review before the merge. Model: Opus 5.5 or newer, high effort.
Mandate: coordinator 2026-12-28, after the chapter "Leave and holidays" of the test plan (26 differences D1 to D26; cases in `docs/testing/cases/leave.csv`). Status: APPROVED (standing ruling CR-083).

## Build
Requirement IDs: FR-HRM-LVE-03 to -06, -09 to -11, -16, FR-HRM-ATT-15, FR-HRM-MOB-51, FR-XM-29, FR-XM-30, FR-XM-32. No table, migration, permission, setting or change of a role.

1. **HR prepares the year end, and starts grants and expiry by hand, with its leave rights** (D1, R-3231): a leave address checks the leave right for the company and queues the job; the job centre stays as it is.
2. **Approved leave is made longer or shorter on the web, with the right balance** (D2, D3, R-3232): the preview knows the leave it changes and judges exactly as the save does.
3. **A returned request** shows why it came back, is corrected, sent again or withdrawn on My leave and on the phone (D4).
4. **Approved leave still to come** stands beside today's balance on My leave, on the phone and in HR's ledger (D5, R-3235).
5. **Hours are shown as hours** in the title of a request and in the report of waiting requests (D7, R-3236).
6. **A refused file is told once**, with the reason; the request stays a draft (D9).
7. **A move to another company** takes leave with a last day along with that day, and a move or a leaving recorded late never leaves the account below zero (D10, R-3233, R-3234).
8. **Entries made by hand in the leave ledger** are made for others only, as for pay and loans (R-3230).
9. **Punches entered by HR and days of a roster** follow the same rule: for others only (R-3239, product owner 2026-12-28). A shift given to a group, or a roster copied, leaves the planner out and says so; another planner adds them.
10. **Leave that has begun is cancelled only with an approval**, whatever the policy says and whoever asks (R-3240, product owner 2026-12-28, also R-3460).
11. Small ones: D11 to D15, D17 to D21, D23 to D26 (R-3237, R-3238).

12. **After the fresh review** (R-3430 to R-3438, `docs/reviews/leave-repairs-review.md`): leave moved to an earlier day gives its days back once and on the right day, everywhere entries are added up to a day; a change that can never be approved is not sent; **notice counts only for days the approved leave does not already hold** (R-3437), so coming back earlier needs none; a late move leaves the lapse of later leave alone; a year-end preview that waits for approval is not replaced; the figures of a change add up; the user of one's own employment is somebody else's to change. With #501 joined, its list of leave figures holds the new ones too (R-3433).

## Not built, with the reason
- D6 (leave types and rules of Pakistan in the pack): statutory content needs the payroll and tax professional (AS-4, R-002). The mechanism works; `FR-HRM-LVE-12` is "mechanism only" in the findings.
- D8 (export of leave reports by HR and managers): as designed. The right to export (`itg.exports.run`) is a role of its own, Business User (CR-072 c); a customer gives it beside HR Admin. No role was changed here; the right for the ready-made roles is settled with part G1 (R-3241).
- D16 (notices name no person): as designed for approval notices of every document type; the number opens the request.
- D22 (home tiles for the balance and for who is away): the phone has the balance card; the web tiles are left for Release 1.3.
