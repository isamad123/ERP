# Review of G33: reviews and dashboards that do not open or mislead (pull request #515)

**Verdict after the repairs: MERGE `32688ca077386a1edfe44fb440e6c5f7a4ba21a4`**, once its full CI is green (none has run on it). Open: High 0, Medium 0, Low 1 (R-3589). The first look is below, unchanged but for its title.

## Second look: the repairs (2026-12-29)

Reviewed: `32688ca077386a1edfe44fb440e6c5f7a4ba21a4`, what changed since `73e5ff63`, compared with `main` (`32c6e2ef`), which is joined in. The tests ran on `5e41e56d`; the last commit after it changes one line of the handoff note only. The scenarios of the first look were repeated on this head, and new ones were tried at the repaired places. No product code was changed; the scenarios are not in the repository.

| No | Then | Now |
|---|---|---|
| **R-3581** | High, closed | Still closed, run again |
| **R-3582** | Medium | **Closed**, run with four roles. Details with the coordinator (R-2640) |
| **R-3583** | Medium | **Closed**, run. A department, a location and a region without a payroll say "No payroll is finished yet for these people" and name the pay group concerned, or count it when it is smaller than the smallest group. No 0 and no empty line about pay periods. Narrowed to another department, a pay group of others is not named any more. Roles without the salary right still see nothing, also not that a payroll is missing. A small rest: R-3589 |
| **R-3584** | Low | **Closed**, run. Details with the coordinator (R-2640) |
| **R-3585** | Low | **Closed**, read: the window uses the shared rule for answers that are not clear, stays open and cannot be closed while it runs |
| **R-3586** | Low | **Closed**, read: "Not shown", "Not used" or the number |
| **R-3587** | Low | **Closed.** The three lists named then are entered. The rule itself still misses about as many single words as before (233 of 1,299), but with R-3444 a missing text no longer stops a page at a customer: only the production build goes on and shows the key; tests and development still stop |
| **R-3588** | Low, of G11 | **Closed**: `PayGateTests` is green |

**The two new columns** (`hrm.review_participants`, when a combined result was first shown): twelve first readers at once all got their answer, and one change was written. The time is in no generated record. A signed-off review and a closed round are read without a write, and "Stop asking" still works in a closed round. The migration only adds; the check of frozen migrations is green.

**The join with `main`** (`32c6e2ef`): against `main` the branch differs in 100 files, and each of them was changed by a commit of G33 itself. No conflict mark is left, and every other file is exactly that of `main`.

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3589** | Low, run | `ExecutiveIndicatorService.cs`, `IndicatorAsync` | A company pays in two currencies. For a department without a payroll the dashboard says "no payroll is finished yet" and names the pay group; the drill-down of the same department says "Pay in different currencies is never added up" (reason `mixed_currency`, without `about`). The register says that the drill-down gives the same reason. No figure is wrong and nothing is shown that should not be. | Ask the same question in the drill-down before the reason of the currencies. Can wait for the next change there |

**Run on this head**

- Solution build without warnings; unit 2,998; architecture 102; web types, lint with the text gate, and 2,372 tests; production build within the allowances (performance 82 of 82 KB; no allowance changed): all passed.
- Integration: performance, reports and talent 88; `PayGateTests` and `BaselineMaskingTests` 19: all passed. Field tasks, data design and portable exports 1,075: all passed.
- Tenant isolation: 47 addresses of performance, 12 of the dashboards, task reports and feedback: all passed.
- Browser: `hr-dashboard` and `talent`: passed.

Not run: the other tenant-isolation shards, the phone contract, the speed tests, the full CI.

# First look (`73e5ff63`)

Fresh review, class B, high effort. Reviewed head `73e5ff63d594495aeb30e899b41a8c6e364e9e19`, compared with `951f31a8` of the coordinator's branch: only what G33 adds. The review began on `91712c2a`; the head moved while it ran (R-3557), and every check below was repeated on the new head unless a line says otherwise. Numbers R-3581 to R-3589 (used: R-3581 to R-3589).
Measured against `docs/slices/G33-reviews-dashboards.md`, CR-246, R-3548 to R-3557 and the ruling R-3571.
**Run** means tried on the real API and PostgreSQL 16 with throwaway scenarios and, unless said, the **shipped roles**. **Read** means from the code alone. No product code was changed; the scenarios are not in the repository.

**Verdict: DO NOT MERGE YET `73e5ff63d594495aeb30e899b41a8c6e364e9e19`.** Open: High 0, Medium 2, Low 5. One High finding of the first head is closed by the second. Before the merge: R-3582 and R-3583 repaired or ruled on (CR-052 Q8), and the test of R-3588 green.

## The points asked for

| Point | What was tried | Result |
|---|---|---|
| Combined answers open once (R-3571) | Three peers with a smallest number of 2 and of 3; one silent, one proposal waiting; decline; stop asking; sign-off while one is asked; a closed round | The results, the page of the reviewers and the team list say nothing before. After the sign-off nothing opens by itself. "Stop asking" also works in a closed round, so no result is lost for good. Its answer names and counts nobody. See also R-3582 and R-3584 |
| The group is complete once shown (R-3557) | The line manager and the person reviewed try to add somebody after it opened | Refused with 409, the same words for a new person and for one asked before |
| Exports, history, phone | Generated lists and exports of the two tables, history of one record for four roles, change log as tenant administrator, portable copy, personal data copy, client code of the phone | Lists and exports (the test of S1.49b, green) and the history of a record are closed to everybody. The change log shows a tenant administrator that a record changed, with every value hidden and the system as actor. The copies hold a person's own answers only, and the phone reads no combined result (both read) |
| The person reviewed before the sign-off | Results, page of the reviewers; the fields of the approval (read) | No answer, no score, no form. The page of the reviewers says who the named reviewers are and, once the peers' result is open, how many answered. No answer can be read from it |
| Pay figure | Three pay groups, two companies, one person in two payrolls, three currencies | The newest finished payroll of every pay group, each person once, one figure per currency, no sum anywhere. **What is missing is not always said: R-3583** |
| Who sees no pay figure | `executive`, `hr_admin`, `payroll_manager`, `payroll_officer`, `executive` with `line_manager`, with `finance_approver` | No tile and 404 for the drill-down, or 403. The figure appears only when a role that reads every amount is held as well: `executive` with `payroll_manager`, `payroll_approver` or `auditor`, and `hr_admin` with `payroll_officer` |

## The new entry in `PlainFigureTests`: confirmed

`ExecutiveIndicatorService.Sources.cs` counts people per pay group without the field rules of the job. That is right here, for three reasons that were checked:
1. The count is worked out only after the salary right was asked for every result that is added; whoever fails it is answered before.
2. The answer holds the name and code of a pay group and never a number of people, a person or an employment. A group under the smallest number is counted, not named.
3. The people counted are those of the caller's own executive scope. The other use, "is this pay group still in use", decides only which payrolls count and is in no answer.

One limit: the entry covers the whole file. A later indicator in it that reads a title, a grade or a pay group is not noticed by this test. Whoever adds one asks the field rules or gives the reason in its own review.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3581** | High on `91712c2a`, run; **closed** on `73e5ff63`, run again | | Details with the coordinator (R-2640). | |
| **R-3582** | **Medium**, run; older than G33 | | Details with the coordinator (R-2640). | |
| **R-3583** | **Medium**, run | `ExecutiveIndicatorService.Sources.cs:370-390`; `executive.tsx:227` | (a) The dashboard is narrowed to a department whose five people belong to a pay group without a finished payroll. The answer is gross 0, net 0, 0 people, and `notYetPaid` is empty: **a zero stands where nothing was paid yet, and nobody is told.** The company counts as "visible" only when at least one payroll stands behind the figure. The page then says "Different pay periods are added up here, the newest finished payroll of each pay group: ." with nothing behind the colon, in both languages. (b) Narrowed to another department, the page says that this pay group is "not in these figures", although nobody of that department belongs to it: the groups are never narrowed to the place. | Narrow the waiting people to the place asked for; decide what is visible by the people in view, not by the payrolls shown; when nobody was paid and somebody waits, show "no finished payroll yet" instead of 0; write the line about periods only when there is one. A test for a department without a payroll |
| **R-3584** | Low, run | | Details with the coordinator (R-2640). | |
| **R-3585** | Low, read | `reviews-participant.tsx:77-82` | "Stop asking" cannot be undone, but its window follows the old pattern: when the answer is lost it closes and shows an ordinary refusal, although the requests may have ended. The rule of S1.97 (`useChange`, `useAnswerWords`) asks for "not known" and a fresh reading. | Use the shared parts of `app/answer.tsx` |
| **R-3586** | Low, read | `reviews-team.tsx:89` | In the team list the number of peers is empty when it is withheld. An empty cell looks like a fault. | Say in the cell that it is not shown |
| **R-3587** | Low, run | `WebWordTests.cs:157-166` | The test of words has blind spots, see below. | See below |
| **R-3588** | Low, run; **not of G33**, but the full CI is red until it is repaired | `PayGateTests.cs` | `…R2680_every_hand_written_HR_address_asks_the_gate_or_was_judged…` fails: the five addresses `task-recurrences` and `task-activities` of G11 are not on its list. The builder named it in the pull request. The coordinator's branch has the same gap. | G11 adds its entries with the reason |

## Would the two general tests notice?

**Texts a page loads itself (`page-texts.test.ts`, tried on `91712c2a`; the test is the same): yes.** Without the import in `forms-fill.tsx`, `import-employees.tsx` and `loan-transfer.tsx` the test fails each time and names the page and the text. Without the one in `task-map.tsx` it passes, rightly: the same texts come with `tasks-parts.tsx`.

**Words of a list (`WebWordTests`): mostly.** Taking away `tf.map.result.not_validated`, `rev.type.360` or `hrDash.leave.unit.half_day` fails it. The rule was then worked out by script for every group of texts that holds a whole list, taking away one word at a time: **1,087 of 1,319 are noticed (82 percent), 232 are not.** Three of these were confirmed with the real test (on `91712c2a`; the test is the same), which stays green without `loc.result.not_validated`, `ast.status.retired` or `form.response.status.locked`. The first is the very fault that G33 repaired on the task map, on another page. The reasons:
- a list of two words of which one is missing is skipped (one word left);
- what is left is exactly another list, or holds another list whole, and is taken for that one.

No page lacks a word today. Two cheap improvements: name the list in `Lists` for the pages that show results of a position, assets and answers; and do R-3444, which stops one missing text from stopping a whole page.

## Run here

- Solution build without warnings; unit 2,953; architecture 102; web types, lint (with the text gate) and 2,324 tests; production build within the allowances (performance 82 of 82 KB): all passed.
- Integration: performance, reports, field tasks and talent 130: all passed. `PayGateTests`: 6 of 7 (R-3588; on `91712c2a`, nothing of it changed since).
- Tenant isolation of the performance, executive, task report and HR dashboard addresses: 53, all passed. The staff directory on `91712c2a`: passed.
- Browser: `hr-dashboard` and `talent` (the performance scenarios): passed.

Not run: the other tenant-isolation shards, the phone contract, the performance tests, the full CI. The pay scenarios put finished payrolls into the database directly, as the builder's tests do; no payroll was calculated through its stages.
