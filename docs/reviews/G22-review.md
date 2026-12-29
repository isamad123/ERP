# Review of G22: pages that break or lock people out (pull request #508)

Fresh review, class B, high effort. Reviewed head `3a91bc361bf5798ab04915d11f058902a048445a`, compared with `main`: only what G22 adds. The coordinator's gap list, plans and `ci.yml` of R-3207 on the same branch were not reviewed. Numbers R-3510 to R-3518 (used: R-3510 to R-3514).
Measured against `docs/slices/G22-broken-pages.md`, lines A18, A22, A23 and A28 of `docs/release/release-1-gaps.md`, R-3440 to R-3445 and R-1748.
**Run** means tried on the real API host, PostgreSQL 16 and Chromium with throwaway scenarios and the **shipped roles** (HR administrator, tenant administrator, employee). **Read** means from the code alone. No product code was changed; the scenarios are not in the repository.

**Verdict: MERGE `3a91bc361bf5798ab04915d11f058902a048445a`**, once the coordinator has ruled on R-3510 (CR-052 Q8). High 0, Medium 1 (older than G22), Low 4. The full CI has not run on this head and must be green first.

## The four faults

| Line | What was tried | Result |
|---|---|---|
| **A18** | HR opens a roster that gives somebody a second shift, in English and Urdu, at 1280 and 360 pixels | Gone. The page opens, says "Also in the roster" with the link, the link opens the other roster. The builder's scenario corrects the day. The short rest is covered by the web test with the server's real answer, in both languages |
| **A22** | The administrator opens a user's phone that waits for approval, trusts it, blocks it; also in Urdu | Gone. A waiting and a blocked phone offer "Trust"; one whose request waits says so and does not. Nobody approves their own phone, as before |
| **A23** | The employee opens "My attendance" after a punch from the phone, in English and Urdu | Gone. "Phone app" and "Approved correction" have their texts |
| **A28** | HR opens the leaving checklist of somebody else, in English and in Urdu at 360 pixels, and sets the manager's task aside | Gone. HR sees both tasks. After the last working day HR can still set the last one aside, and the clearance then says "complete": the final settlement is no longer blocked |

**Nobody sees or closes more than before through A28.** The server is unchanged; only the page's question is. The page "Onboarding" stays closed to employees and to line managers (it needs the right to start checklists). While an exit that HR recorded waits for approval there is no checklist: the person's own requests for all tasks and for their checklists answered nothing, and they appeared only after the acceptance (R-1748, run).

**Neighbouring places.** The six repairs follow the same rule. All texts that the web pages build from a word of the server were compared by script with the lists in the data design and in the code: no further page was found that lacks a word. The checklist address is the only one with a switch that is on when left out.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3510** | Medium, run; older than G22 | | Details with the coordinator (R-2640). | |
| **R-3511** | Low, read; older than G22 | | Details with the coordinator (R-2640). | |
| **R-3512** | Low, run; older than G22 | | Details with the coordinator (R-2640). | |
| **R-3513** | Low, read; older dialogs that A28 makes reachable | `my-tasks.tsx` `NoteDialog`; `onboarding.tsx` `DetailDialog` | (a) The window "Waive the task" shows the task's English title also to a reader of Urdu (`task.title.en` first). (b) When HR sets the last open task aside, the checklist is finished, but the open window still offers "Cancel the checklist"; pressing it is refused. | (a) `textIn(task.title, lang)`, as in the list. (b) Take the checklist from the list that was read again, or offer "Cancel" only while a task is open. Can go to G30 |
| **R-3514** | Low, read | `WebWordTests.cs`, `WebAnswers.cs`, `MyAttendanceTests.cs` | The check is good, with three limits. (a) A list is compared only when somebody enters it: a new page with a new list is not noticed, and one missing text still stops the whole page (R-3444). (b) `WebAnswers.Same` takes true and false for the same; the server test of the checklist does not name `mine` or `overdue`. (c) The new test of "My attendance" does not keep away from midnight, as the checklist tests do. | (a) Do R-3444 soon; it removes the cause. (b) Compare true and false when the field is among the named words, and name `mine`. (c) `ReportOrg.AvoidMidnight` |

## Would the tests notice?

Yes, run. With the old web files the new tests of A18 (both languages), A23 and A28 fail and the other 38 tests of these files pass. With the old server code the phone test fails (every phone names a request) and the pack test fails (release date of the year 1). The answer files hold no personal data: made-up names and ids.

## Run here

- Solution build without warnings; unit 2,918; architecture 99; web lint, types and 2,294 tests; text gate 0 failures.
- Integration: rosters and checklists 25, "My attendance" and packs 23, isolation 32 (checklists, rosters, phones, my day, packs): all passed. Phones: 20 passed, none failed, the rest still running when this was written.
- Browser: `attendance-days`, `checklists` and the reviewer's three scenarios.
- Production build: attendance 113.9 of 114 KB, no allowance changed. The next part that touches attendance pages needs the product owner's decision (R-1820).
- Not run: the whole integration, isolation and browser suites (left to CI); the phone app.
