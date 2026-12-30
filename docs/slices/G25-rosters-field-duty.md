# G25. Rosters and field duty (Release 1; CR-258, R-3780 to R-3789)

Model: Opus, high effort. **Class B** (rights of managers, what a check-in is judged by): a fresh Opus review before the merge. Key of the generated files: `S1.125`.
Status: APPROVED by the standing ruling (R-3260, CR-083).
Requirements (Release 1): FR-HRM-ATT-07, -10, -14, -16, -28, -39, -70, FR-XM-26, FR-XM-32 (lines A19, A21, B102, B103, B104, B105, B106, B108 of `docs/release/release-1-gaps.md`).
Rulings it rests on: R-3418 (managers plan for their direct team, HR publishes), R-3239 (nobody plans their own days), R-3166 (one change of a roster at a time).
Builds on X1 (#517, joined), G2 (choosing people), G22 (the roster page), G10 (the site of a day).

## Checked in the code before building
All eight lines hold. Also found: the notice of a roster goes to the line manager too, who can open the roster as little as the employee; a roster published late changes days that are over, as a changed day does; a day
off that stands in two rosters is refused only by the database, without saying where.

## Build
1. **B103 Managers plan their team** (R-3780). The ready-made role "Line Manager" gets `hrm.rosters.read|create|update`, `hrm.roster_lines.read`, `hrm.shifts.read` (all shifts) and `hrm.field_duty_assignments.manage`; not `publish`, not `amend`. A roster is reached by who made it (a new
   place of `hrm.rosters`: the user who created it, scope "own"): a manager sees and changes the rosters they made, HR all. Whom a planner may put on a roster is asked with the planner's own right on rosters for that person, not with the right to read employees: for a manager the direct team.
   Every step asks its own right for the roster in hand. A planner says "ready to publish" (`POST /api/hrm/rosters/{id}/ready`); HR is told once and sees the mark; any change of the draft takes it back.
2. **B103 Field duty.** Managers enter and cancel field duty of their direct team, never their own (`OwnEmployment`). The page takes the names of the sites from a small address that asks the right to enter field duty.
3. **A19 Who gets a shift** (R-3781). The assign window offers: everyone, chosen people, a department with its sections, a grade, a value of an extra field; from and to; days off by the person's shift rule. A published roster takes people too, with a reason and the right to change published
   rosters: days that exist stay, so "everyone" adds whoever is missing.
4. **A21 A change of a day that is over** (R-3782). Changing, adding or publishing days that are over works these days out again by itself (`IAttendanceReprocessing`, in the same transaction). A day in a locked attendance period is refused with its reason; the checks name such days before publishing.
5. **B102 A draft can be thrown away** (R-3783): `DELETE /api/hrm/rosters/{id}?rowVersion=`, only a draft, and days can be taken out of a draft in the fill window. A copy made from it stays. A day of any kind that stands in another published roster is named by the checks.
6. **B108 Copy to the next month** (R-3784). A roster of whole calendar months copies to the same number of whole months; any other roster keeps its number of days. Days beyond the end of the shorter month are left out; days the longer month has more repeat the week before. The window shows both dates and they can be changed.
7. **B104 My shifts** (R-3785). `GET /api/hrm/shifts/planned?employment=&from=&to=` (the caller's own employment when none is named; right `hrm.shift_effective.read`), at most 62 days; page `/me/shifts`, where a manager also looks up a person of the team. The notice of a roster opens it, for the
   employee and for the manager. On the phone: the shifts of the coming days in the attendance function, if the size allows.
8. **B105 The place of a field duty request** (R-3786). A request of the kind field duty may name a site of the company. Its approval enters the field duty for its days, in the deciding transaction, with the approver as the person who allowed it. The approver reads the place on the card. Without a place the form says that HR or the
   manager still enters it.
9. **B106 At the place of the field duty** (R-3787). The punch keeps its verdict against the person's own sites and keeps beside it that it was at the place of a field duty; map, journey, own page, evidence, phone and counts say so and do not count it as "outside".

## Data design (D-35, expand only, key S1.125)
`hrm.rosters`: `ready_at`, `ready_by`; scope locator user = `created_by`. `hrm.duty_requests.site_id` (fk `hrm.attendance_sites`). `hrm.field_duty_assignments.duty_request_id` (fk, at most one per request). `hrm.location_evidence.at_field_duty` (bool, default false). New view `hrm.rpt_att_location_site_days` behind the report of sites: "outside" without
these, with the column `at_field_duty`; the older view `hrm.rpt_att_location_sites` stays as it is. No new permission, no new setting.

## Rulings (recommendations, CR-083)
- **R-3780 A manager's roster is the one they made.** HR's rosters stay HR's; HR sees, corrects, throws away and publishes the managers' rosters. A manager does not change a published roster: that is putting shifts in force, HR's step. "Direct team" is who reports to the manager today.
- **R-3781 A shift is given to people, a department, a grade or an extra field**; no named groups of people are kept.
- **R-3782 A locked day is refused, not warned about**: a plan that says something else than the result paid from it helps nobody; the way for such a day is the attendance adjustment (S1.31). It concerns days that are over; the plan of days still ahead stays changeable, also while their period is locked, as before.
- **R-3783 Throwing away a draft** asks the right to change drafts. A draft is in force for nobody, so days of one's own that somebody else wrote do not stand in the way.
- **R-3784 Whole months stay whole months.** The day a longer month has more takes the shift of the same weekday a week before; the person's rule of days off decides as for every copied day.
- **R-3785 One page of planned shifts**, own and team, instead of opening HR's roster to employees: a roster names colleagues.
- **R-3786 The place is a site of the company.** A place that is no site cannot be judged; HR or the manager makes a temporary site or enters the field duty. Whole days count, as for an assignment made by hand.
- **R-3787 The verdict is not rewritten**: "outside" stays the fact about the person's sites. Punches from before this part keep what they say.

## Acceptance
Each line has a test that names its FR; pages in English and Urdu, both directions, keyboard, 360 pixels, axe; pages are tested with answers of the server (R-3441); isolation cases of every address touched; year simulation.

## Not in this part
Shift swaps (Release 1.3). The personal PIN of the shared screen (G21). A roster for a named group kept for later use. A free area on a map for field duty (R-2925).

## After the review (2026-12-30, `docs/reviews/G25-review.md`)
All ten points are repaired: R-3807 to R-3816 in `docs/registers/risks-and-changes.md` say how. One question stays open (R-3815): whether approved leave is worked out again when the plan of its days changes. The nine rules whose planted faults no test
noticed have tests (`Rosters/RosterTeamTests.Review.cs`, `Tasks/TaskLocationTests.cs`).
