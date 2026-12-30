# Review of G25: rosters and field duty (pull request #533)

Fresh review, class B, Opus, high effort. Reviewed head `058369e5f6789a4e67d7399f0994fa440dcfb7c1`. The branch also holds #517 (X1) and the joint merge #532, which others review: read was the difference of the three commits named "G25" (`92c2cbd8`, `341b8019`, `058369e5`).
Numbers R-3807 to R-3816. Measured against `docs/slices/G25-rosters-field-duty.md`, the rulings R-3418, R-3239, R-3166 and R-3780 to R-3788, FR-HRM-ATT-07, -10, -14, -39, -70, FR-XM-26 and FR-XM-32.
**Run** means reproduced with throwaway tests on the real API with PostgreSQL 16, the manager with the shipped role. **Read** means from the code alone. No product code was changed and no throwaway test is in the repository.

**VERDICT: DO NOT MERGE YET.** High 0, Medium 5 (one of them with the coordinator), Low 5.
The rights hold: a line manager plans the direct team only, never themselves, and only HR publishes. A locked day is never touched. What has to change: two ways in which somebody who joins later gets a wrong plan or none, a version check that lets a month of planning be thrown away unseen, and a browser scenario that is now wrong and passes only by luck.

**The latest verdict is in the second re-check at the end of this page: MERGE `24461121b2dfed6bababe0f496e93104050c0c12`.**

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3807** | Medium, run | `RosterService.CopyLockedAsync` (the test `reason is null` before the person's rule of days off) | **Whoever came onto a published roster gets the wrong days off in the next month, without a warning.** The copy takes a day that has a reason as "set by hand" and repeats it by its place in the month. Until now single days had a reason. Since G25 every day of a person added to a published roster has one ("Joined the team"). Run with a shift rule "Sunday off", April to May 2031: the person planned in the draft has the four Sundays off; the person added later has 6, 13, 20 and 27 May off (Tuesdays) and works on all four Sundays. The checks of the copy find nothing, because a working day on a day off is only named when it has no reason. The reason "Joined the team" also stands on 30 of the 31 days of May. | A day counts as set by hand only when it differs from what the person's rule says for the day it is copied from. All others follow the rule in the new period and leave the reason behind. Test: a person added with a reason, copied from a month of 30 days to one of 31. |
| **R-3808** | Medium, run | `RosterService.ResolvePeopleAsync` (`a.ValidFrom <= from`) | **"Everyone", a department, a grade or an extra field misses exactly the person who joined later.** The group is made of the people employed on the first day of the stretch, and the window proposes the first day of the roster. Run: roster from four days ago, a person joins today, HR gives the shift to "everyone" on the published roster: three people are taken, the new one is not, and the answer does not say so. The page promises "People and days that have no plan yet are added" and R-3781 says the same. Choosing the person by name works. The person left out has no shift and no plan. The rule is older for drafts, where it has the same effect. | Take whoever belongs to the group on any day of the stretch, from the day they belong to it (days before the joining day are left out already). Test: everyone and a department on a published roster with somebody who joined after its first day. |
| **R-3809** | Medium, run; loss of data | `RosterService.NotReadyAnyMore`, `DeleteLockedAsync`, `PublishLockedAsync` | **The version of a roster says nothing about its days.** Changing days raises the version only when the draft was marked as ready. Run: (a) HR opens a manager's empty draft; the manager plans 56 days; HR presses "Throw away" with the version read before: accepted, all 56 days are gone. (b) HR opens a draft, the manager changes a day, HR publishes with the version read before: accepted, and a plan HR never saw is in force. A draft marked as ready is protected in both cases. Throwing away is new with G25, and so is that two roles work on one draft. | Raise the version of the roster at every change of its days, also when it was not marked as ready. Tests: throw away and publish with the version read before a change of days, both 409. |
| **R-3810** | Medium | | Details with the coordinator (R-2640). | |
| **R-3811** | Low, run | `WorkOutAgain`; `AttendancePeriodQueries.OpenItemsAsync` | **A change just before the lock is lost without a word.** The change is saved and the day is worked out again a little later. When the period is locked in between, the engine leaves the day alone: the plan says the late shift, the result paid stays "late". The lock counts days without a result, not days that wait to be worked out again. With one person that is a matter of seconds; after a change for hundreds of people it can be minutes. The same is true of approved leave and corrections, also in `main`. The lock at the very same moment is right (see below). | Count the days that wait to be worked out again among the open items of the lock. |
| **R-3812** | Low, run | `ChangeDaysLockedAsync` (taking days out), `ReadyLockedAsync`, `CopyDialog` | **Whoever left the team stays in the manager's draft.** After a person got another manager, the first one cannot take their days out ("not found or outside your access"), the checks say nothing, the draft can be marked as ready and is published with them. The copy does leave the person out and says so in its answer (`skipped`), but the page does not show it. The same number also holds days that were entered as a holiday: they have no line in the copy, so nothing is planned there. | Let the planner take out days in a draft they may change. Name people the planner may no longer plan. Show on the page how many people and days the copy left out. |
| **R-3813** | Low, run | `DutyRequestHandler` | **An approval that opens nothing looks like one that does.** When the place was closed between the request and the approval, the approval is accepted and no field duty is entered. The card named the place, and neither the approver nor the employee is told; the check-in there is then flagged. | Tell the approver in the answer, or refuse with the reason, so that a place can be entered by hand. |
| **R-3814** | Low, run and read | `RaisePublishedAsync`; `navigation.ts`, `ShiftsScreen` of the app | **The notice misses or misleads the manager.** The manager is looked up on the first day of the roster. For somebody who joined later there is none, so the manager is not told (run). On the phone the message about a person of the team opens the manager's own shifts, and with two employments always the main one, because the address's person is dropped (read). | Look up the manager on the first day concerned. On the phone read the person of the link, or say whose shifts are shown. |
| **R-3815** | Low, run | `RosterService`, `RosterChecks` | **A changed day inside approved leave.** A free day inside the leave that becomes a working day is worked out as "absent"; a leave day that becomes a free day stays used up. Neither the change nor the checks say that the person has approved leave there. `main` gives the same results once the days are worked out again; since G25 that happens by itself. | Name approved leave on a day in the checks and in the answer to a change. Whether the leave is worked out again needs a ruling. |
| **R-3816** | Medium, run | `e2e/attendance-days.spec.ts` line 75; `RosterChecks`; tests | **A browser scenario no longer fits the new rule, so the required check `web` is red or green by luck.** The scenario of G22 corrects a second shift by making the day "Weekly off" and expects the finding to go. Since G25 a day of any kind that stands in another published roster is an error, so the finding stays. Run as it is written it failed once and passed once. With a pause before the last look the finding was still there for everybody, the corrected person included. It passes only when it looks while the list is being read again. The page also still says "Two shifts on the same day" about a day that is now off, which sends the planner the wrong way: the day has to be taken out. **Also not tested:** the rules named under "Faults put in on purpose". | Take the day out ("no day") in the scenario and wait for the list to be read before looking. Give a day off that another roster already has its own words. Add the missing cases. |

## Faults put in on purpose

Eighteen faults, one at a time, against the tests of rosters, field duty and location that concern them. Nine are noticed: a late publication that works nothing out again, a locked day (added, and in a draft), a day that another roster has, the right for the roster in hand (changing and publishing), a planner's own days in a copy, throwing away without the days, and a faked position called field duty.
**Nine are not noticed:** a planner who may *read* more people plans them, by name and as a group (two faults); the day after a changed day is not worked out again; giving a shift leaves the mark "ready"; ending one's own field duty; field duty for one's own second employment; the place of a day that is only in a draft shown among the planned shifts; a closed place still opened by an approval; the extra days of a longer month keeping somebody's reason. The code is right in all nine (the first two, the sixth, the eighth and the ninth run, the others read).

## What was tried and holds

- **Only the direct team.** A manager with a second role that reads everybody still gets nobody else onto a roster: by name, by single days, by "everyone" and by department; field duty the same.
- **Never themselves.** Also not a second employment of the same person that reports to them: by name 403, in a group left out and said, single days, taking days out and field duty 403.
- **One company.** With the role for company A, and people of their own in company B: making a roster in B, B's people on A's roster, field duty for them, the names of B's sites and B's planned shifts are all refused.
- **Only HR publishes**, and a right to publish in another company does not help. A manager finds neither HR's rosters nor those of another manager.
- **The lock at the same moment** (FR-XM-26). While a lock is being written the change waits; once the lock stands it is refused, and when it is given up the change goes through. Days of a locked period are refused for a changed, an added and a late published day.
- **Overtime and lateness** follow the new result of the day (read): approved overtime is never paid beyond the minutes that remain, penalties of the month are planned again, used compensation stays.
- **Many at once.** Ten changes and marks together with a publication and a throwing away: one after the other, clear conflicts, no lost or doubled day.
- **Copy.** Whole months in both directions, February, a leap year, the turn of the year and freely chosen dates; a shift version that begins later is taken for the days from its start (read).
- **Reading.** The page and the phone show one's own shifts and, for a manager, the direct team; strangers are 404. The names of sites come without boundaries. No position is in a new answer, notice or log line (read; the tests that catch the log lines passed).

## Run here

- Solution build: 0 warnings. Unit 3,088 and architecture 102 passed.
- Integration on the head as it is: `Rosters` and `Attendance` 139, `Location` and `Tasks` 111, all passed. Phone gate, shipped roles and privacy: 25 of 26; the one failure (`R2680`) names addresses of recruitment that came with the join, as the pull request says.
- Tenant isolation of the addresses of rosters, shifts, field duty and duty requests: 27 passed. Year simulation: 98 passed.
- Web: 2,456 of 2,472 passed while other suites used the machine; 16 ran out of time, and their files passed when run alone (167 tests). Browser file `attendance-days.spec.ts`: 4 of 5, see R-3816; its pictures of the new pages were looked at, two of them closely (English 1280, Urdu 360 pixels).
- Not run here: the phone's own tests, the other browser files and integration groups. The head carries `[skip ci]`: no check of GitHub has run on it.

## Notes, not findings

- The page of planned shifts reads a stretch by its first and last day (`ReadRangeAsync`). A rule of days off or a season assigned only in between is not seen. That is meant for projections; with 28 days it needs a rule that begins and ends within four weeks (read).
- A manager can read the days of HR's drafts for their own team through the list of roster days (read).
- When a draft is thrown away, a copy HR made of it gets a new version, also when it is published (run). Harmless.
- The plan of days still ahead can be changed while their period is locked (R-3782). The engine leaves these days alone, so nothing paid changes. No objection.
- Days copied by their place in the month move to another weekday unless the person has a rule of days off. That is R-3784 as ruled.

# Re-check of `37e71eb63121cc20158af389bff5c2bf9c933e60`

**VERDICT: DO NOT MERGE YET.** High 0, Medium 1 (the second part of R-3810, with the coordinator), one new low point. Everything else is repaired. What is left is small.

Compared with the reviewed head `058369e5`: the repairs are in `5bbe0f59`, `cf871c75` and `37e71eb6` and were read in full. The joint merge that came with them (R-3806) is reviewed elsewhere.

| No | State | How I know |
|---|---|---|
| R-3807 | Repaired | A copied day keeps its place and its reason only when it differs from the person's rule. Somebody added with a reason has the Sundays off in May; a day set by hand is repeated once (tests run). |
| R-3808 | Repaired | Groups take whoever belongs to them on any day of the stretch, from that day, also in a section; the days before are said (tests run). |
| R-3809 | Repaired | Every change of days raises the version. Throwing away and publishing with an older one are 409 (tests run). |
| **R-3810** | **Partly** | Details with the coordinator (R-2640). |
| R-3811 | Repaired | Days that wait to be worked out again count among the open items of the lock and go when they are done (tests run). |
| R-3812 | Repaired, one new low point below | Whoever left the team is named and can be taken out; the copy says who is missing (tests run). |
| R-3813 | Repaired | The approval of a closed place is refused with the reason while check-ins could still come; the request can still be rejected (tests run). |
| R-3814 | Repaired | The manager of the first day concerned is told; the phone opens the shifts of the person the message names (tests run). |
| R-3815 | Repaired as ruled | Approved leave is named in the checks and in the answer, only to whoever may read it. The leave itself stays as it is. |
| R-3816 | Repaired | The scenario waits for the checks and takes the day out; the day another roster has got words of its own. |

**New, low, run (belongs to R-3812): a publisher who is also a line manager cannot publish other people's rosters.** "You do not plan this person any more" is asked of everybody who may change *some* draft, not *this* one. Somebody with the ready-made role Line Manager and a role of the company's own that only publishes gets this error for every person outside their team in HR's draft, and publishing is refused. Without the role Line Manager the same person publishes it. The ready-made HR role is not touched, because it plans everybody. Repair: ask the right to change for the roster in hand first, and leave this finding out when publishing.

## Run in this round

- Solution build: 0 errors. Unit 3,091 and architecture 102 passed.
- Integration: `Rosters` 39, `Attendance` 107, `Location` with the location tests of tasks 72, lock and engine of payroll with the phone gate 23, all passed. The phone gate is green again.
- Tenant isolation of the addresses touched: 28. Year simulation: 98. All passed.
- Web tests of rosters, map, menu and page texts: 69. Phone tests of attendance and shell: 111. Browser file `attendance-days.spec.ts` passed in full, with the corrected scenario.
- **Faults put in on purpose:** the nine that no test noticed in the first round are all noticed now, and so is a tenth, that the version does not follow the days.
- Not run here: the other browser files and integration groups. The head carries `[skip ci]`: no check of GitHub has run on it.

# Second re-check, of `24461121b2dfed6bababe0f496e93104050c0c12`

**VERDICT: MERGE.** High 0, Medium 0. The one commit since `37e71eb6` was read in full.

| No | State | How I know |
|---|---|---|
| **R-3810** | Repaired | Run on the real API with PostgreSQL. Details with the coordinator (R-2640). |

The low point of the first re-check (a publisher who is also a line manager) is still open, for later.

Run in this round, all passed: solution build with 0 warnings, unit 3,092, architecture 102, `Location` 61, `TaskLocationTests` 12, tenant isolation of the addresses of field duty and location 25.
**Faults put in on purpose:** three in the changed rule, all noticed by the unit tests and by the integration tests.
Not run again: the suites whose code this commit does not touch (rosters, payroll, year simulation, web, phone, browser). The head carries `[skip ci]`: no check of GitHub has run on it, so the required checks come before the merge.
