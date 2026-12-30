# Review of G30: the exit form on the web and the probation review form (pull request #524)

Fresh review, class B, Opus, high effort. Reviewed head `66190732f062a4485951168078853cf198b364d7` against `main` `ba07a7f131172b39b4488af690af474e347427cb`. The branch also holds the commits of #514, which are in `main`; read was the difference that is G30 (74 files).
Numbers R-3701 to R-3709. Measured against `docs/slices/G30-joining-leaving.md`, the rulings R-3660 to R-3667, FR-HRM-ONB-05, FR-HRM-ONB-12, FR-HRM-PRF-03, FR-XM-05, FR-XM-32, R-1742, R-1748, R-1753, R-1754, R-2810 and the page rules of R-3080 to R-3090.
**Run** means reproduced with throwaway tests on the real API with PostgreSQL 16 and the shipped roles, or on the real page component with a scripted server. **Read** means from the code alone. No product code was changed and no throwaway test is in the repository.

**The latest verdict is in the re-check at the end of this page: MERGE for `4bb5dd8a34dcdb07ffb3f2143d00132a71ce8cfa`.**

**Verdict of the first round (`66190732`): DO NOT MERGE YET.** High 0, Medium 5, Low 3, and one entry with the coordinator. The confidentiality of the exit form holds. What has to change is about proposals that get stuck, what the manager really signs, and one way the person learns of "not confirmed" too early.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3701** | Medium, run | `Forms/ProbationForms.cs` `Proposed`; `EmploymentTermsService.ProbationAsync` | **A probation extended by a review and then once more directly waits for ever.** An approved extension is told from a waiting one only by the two dates being the same. When HR later extends directly to another day, the dates differ: the finished proposal counts as waiting again. The list shows it under "waiting", a new proposal is refused ("a proposal is already waiting") and its request is long closed, so it cannot be withdrawn. If the company then names a form in its policy, nothing is left: beginning the form, proposing, confirming directly and extending directly are all refused. Only taking the form out of the policy again helps. R-3666 says that this defect is repaired "also for probations extended before". | Clear the proposal (outcome, date, comments, proposer, time, request) when the extension is approved, as every other end does, or keep an explicit "decided" mark. For rows of the past: a proposal waits only while its request is open. Test: extend by review, extend directly, propose. |
| **R-3702** | Medium, run | `ProbationReviewHandler.OnOutcomeAsync`; `EmploymentTermsService` (extend, confirm, not confirm) | **A direct decision while a proposal waits leaves a request that nobody can end.** The direct ways never look whether a proposal waits. (a) The manager proposes an extension to a day, HR extends directly to the same day: approve, reject, send back, withdraw and the administrator's cancel are all refused with "not waiting"; the request stays in HR's inbox for good. Before G30 approving it worked. (b) A proposal with a form waits, the policy drops the form, HR confirms directly: the same dead request, and the form stays "sent" for ever, neither a draft nor signed. | Refuse the three direct ways (and a confirmation entered as a job change) while `ProbationForms.Waits` or `SentBack` is true, whether a form is named or not, with the text "a proposal is waiting". In the handler let reject, withdraw and cancel end a request whose probation has moved on, and put a form that was only sent back to draft. |
| **R-3703** | Medium, run | `FormResponseService.SaveAsync`; `ProbationReviewService.ProposeAsync`, `SignedFormAsync` | **The manager signs answers somebody else wrote, without seeing it, and the same person approves them.** The manager filled in marks 4 and 2 and a recommendation. HR then opened the manager's draft and changed all of it to 1 and 1 with another recommendation. The manager proposed with the version of the probation read before: accepted. The locked form names the manager as its writer, with HR's marks (score 1.00 instead of 3.50), and the same HR person approved. R-3662 lets HR write, but a signature has to stand under what the signer saw, and the second signature has to be somebody else's (FR-XM-32). | The proposal carries the version of the form the manager read; another one is refused with "the form was changed; read it again". While the form is a manager's draft, HR writes only HR's part, or whoever changed the manager's part may not approve. Test both. |
| **R-3704** | Medium, run | `ProbationForms.UntoldAsync` (list and detail) | **The person learns of "not confirmed" because a form they could read is gone.** After an extension the person reads the signed form of the first review, as intended. The second review ends "not confirmed"; the exit is not accepted yet. From that minute the first form is missing from their list and answers 404. Nothing else makes it disappear, so its going says what R-1748 keeps back. `UntoldAsync` hides every form with the id of the probation, not only the one of the last review. | Hide only the response the probation names now (`review_form_response_id`); forms of earlier reviews stay as they were. Test: extend, read, not confirm, read again. |
| **R-3705** | Medium, run | `probations.tsx` `ProposeDialog` | **When the answer to the proposal is lost, the page says that it was not done.** With a 502 the window says "Something went wrong. Try again.", without a connection "The server could not be reached. Try again."; nothing is read again. The proposal, which signs the form, may have gone through; the second press then answers with a conflict. The other two steps of the page use the right way. The window is older than G30, but G30 makes it the signature. | `useChange` with `useAnswerWords` as in the same file for "Open the review form": "not known", read the list again, close or keep the window by what it shows. |
| **R-3706** | Low, run | `forms-response.tsx` | Two ways to lose typed text. (a) What is typed between pressing "Save" and the new reading is gone: "one" was saved, "one two" stood in the field, afterwards "one". (b) When somebody else changed the draft (HR and the manager may both write it), "Save" is refused with a plain "could not be done, try again", every further press names the same old version and is refused again, and only leaving the page helps, which throws the text away. The new comment in the code promises this for a lost answer only. | (a) Take the answers of the server only for questions not changed since the press, or shut the fields while saving. (b) After a refusal for the version read the form again, keep what was typed and say what changed (`Meanwhile`), and let a second press save. |
| **R-3707** | Low, run | `ProposeAsync` (`ResubmitAsync`) | **A proposal HR sent back can be stuck when the line manager changes.** The new manager begins and completes a form of their own; the proposal is refused, because only the person who proposed may send it again. HR is refused too, the former manager no longer finds the probation, and HR may not cancel the request (403). The direct ways are shut by the form. Out of it leads only the former manager, who can withdraw the request without seeing the probation, or an administrator who cancels it. The page offers "Propose outcome" all the time. | When somebody else with the right to propose does so for a proposal that was sent back, end the old request and start a new one in the same step. |
| **R-3708** | Low, run | `FormResponseService.StartCoreAsync`; `PolicyWriter.CheckActivationAsync`, `FormService.RetireAsync`; `ProbationReviewHandler.SignFormAsync` | Three smaller things of the server. (a) `POST /api/hrm/form-responses` with context `probation` still starts a second form for the same review, which is sent alone and signed off by the ordinary route, against R-3661; no page offers it. (b) A form named by a policy is retired without a word, and a copied draft that names it can be activated unchanged; then every open review of the company is refused until the policy is changed (the refusals say so well). (c) When HR saves an answer in the moment another person approves, the approval can end in an unhandled error of the server (seen once in three rounds; nothing is lost, the second try works). | (a) Refuse the context `probation` in the ordinary start. (b) Check the form again at the activation, and name the policy when a form in use is retired. (c) Answer the concurrency conflict in the handler with the usual refusal. |
| **R-3709** | - | | Details with the coordinator (R-2640). | |

## What was tried and holds

- **Exit answers** (the tests of S1.71c and G30, run here). The line manager, HR without the right for exit data and other roles find neither the form nor whether one was begun; the leaver sees only that it was sent. `actionDone` is said to the leaver alone. "Mark done" without a sent form is refused by the server and not offered by the page. The answers are not in the page after sending, also when the answer to the sending was lost.
- **Probation answers.** The manager above the line manager, payroll officer, manager and approver, finance approver, auditor, recruiter, executive and tenant administrator get no answer of the form: 403 or 404 on the form, not in their lists, not in the change history, and no word of it in the search of the change log for those who may use it. A stranger who is a line manager elsewhere gets 404.
  The auditor reads that a form exists and how far it is, no answer.
- **HR's part** never reaches the manager, on any of six addresses, also when HR filled it in before the manager signed. The manager cannot write it, before or after signing; HR cannot change the manager's part once it is signed. HR's marks leave the score alone.
- **The person** finds nothing on the form's own addresses, the lists of probations and both histories, also with the shipped role of HR, before the exit is accepted (apart from R-3704).
- **States.** Refused, sent back, withdrawn, extended and a second review work as described. Approval waits for HR's required questions and locks form and probation together. A form that is retired or no longer named after it was begun can still be finished.
- **At the same time.** Six beginnings at once give one form. Of three proposals at once one is taken, the others get a clear conflict and nothing is mixed. Of two approvals one counts.
- **Nobody decides their own:** the proposer cannot approve, the person cannot propose or begin the form.
- **English and Urdu:** the text gate has 0 failures; the new Urdu texts say the same as the English ones (read; a native reader has not seen them).

## Faults put in on purpose

Nineteen faults, one at a time, against the tests of G30 and of the exit form. Sixteen are noticed: approving without HR's answers, HR's marks changing the score, signing another person's draft, the person reading the form (page and list), a form left "sent" after sending back, the direct ways and the job change past the form, being HR for oneself, the histories of the probation, the lists and the state of one's own probation, `actionDone` told to others, sending the form alone, "done" without a sent form, the number of the probation told to the person.
**Three are not noticed, and should get a test with the repairs:** the link to the form put back into the person's data copy; the gate on the history of the form (`ProbationFormHistoryGate`; today another check refuses first); somebody with the role of HR beginning the form about themself (`StartFormAsync`).

## Run here

- Solution build: 0 warnings. Unit 2,927 and architecture 102 passed.
- Integration, on the head as it is: `Separations`, `Forms`, `Policies`, `Checklists` 70; `Employments`, `Privacy` 84; phone gate, reviews, anonymity, baseline roles and dependencies 19. No failure.
- Tenant isolation: every address of forms, probations, checklists, separations and policies, 79 passed.
- Web: text gate 0 failures; 2,322 unit tests: 2,318 passed in the full run and four on pages G30 does not touch (labels, approval routes, early salary) failed while other suites used the machine; run alone all 35 tests of these three files passed. Browser file `separations.spec.ts` passed with the new scenario; its screenshots were looked at.
- Not run here: the other browser files, the other isolation shards, the whole of `Devices` (started, 47 passed, then stopped for time) and the year simulation. The head carries `[skip ci]`: no check of GitHub has run on it.

## Notes, not findings

- `GET /api/hrm/probations` works out the policy of every person on the page one by one (read). With 25 rows of the page that is not felt; 200 rows were not measured.
- A question open only to the employee can be required in a form for probation reviews; nobody can answer it and nothing says so when the policy names the form (read). The slice leaves the employee's part out.
- A new line manager can read the former one's draft until they begin their own. R-3662 says only that the old draft goes.

# Re-check of `4bb5dd8a34dcdb07ffb3f2143d00132a71ce8cfa`

**VERDICT: MERGE.** High 0, Medium 0, two new low points that do not hold the merge, and one entry with the coordinator. All eight findings of the first round are repaired.

Compared with `main` `32c6e2ef2331cfc8f1afd5ace2b768ca2f2bb4a8`. The repairs (`39a8b047`, `224352ea`) were read in full, and every case of the first round was run again on this head, with further ones for what the repairs could have broken.

## The findings of the first round

| No | State | How it was checked |
|---|---|---|
| R-3701 | Repaired | The approval of an extension clears its proposal. The builder's test extends by review and directly, also with a row of the old kind, and reviews again. |
| R-3702 | Repaired | While a proposal waits or was sent back, the three direct ways and the job change answer "a proposal is not decided yet", also when the policy has dropped the form meanwhile. A request whose probation moved on (tried with a transfer) is rejected and withdrawn, its form becomes a draft; approving and sending back stay refused. |
| R-3703 | Repaired, by the ruling R-3668 | HR can answer only HR's own questions in somebody else's draft. The proposal is refused without the version of the form, with an old one, and by anybody but the writer. HR takes over openly with a form of its own; the second signature is another person's. A manager cannot use that way against the other manager or HR. |
| R-3704 | Repaired | The first signed form stays readable, the second stays hidden until the exit is accepted. |
| R-3705 | Repaired | With a 502 and without a connection, once with the proposal gone through and once not: "not known", the list is read again. If a proposal waits now, the window says so and offers only "Close"; what was typed stays. |
| R-3706 | Repaired | What is typed while a save is under way stays, and an emptied field is saved empty. After somebody else's change the page says what they wrote, and the second press saves on the new version. |
| R-3707 | Repaired | The new line manager or another person of HR proposes; the old request ends and a new one starts. Tried also with HR beginning a form of its own after the sending back. |
| R-3708 | Repaired | A second form by the ordinary start is refused; a form in use is not retired and the policy is named; a draft that names a form not in use is not activated; an approval waits for an answer that is being saved. |
| R-3709 | - | Details with the coordinator. |

The three tests that were missing are there, and each looks at the thing itself (the gate, the data copy, beginning the form about oneself).

## New, low, for a follow-up number

1. **A form cannot be retired on the day the policy lets go of it** (run; `FormService.PoliciesNamingAsync`). A new version of the policy without the form starts today; retiring the form today is refused with "A probation policy names this form", although none does any more. From the next day it works. Repair: compare with the day of the company, as the reviews do, or leave out a version whose last day is over today.
2. **HR beginning a form of its own in the very moment the manager proposes** can end in an unhandled error of the server for one of the two or both (run; seen in two of six rounds made for it; the database stops two steps that wait for each other). Nothing is lost or mixed and the next try works. `ProposeAsync` changes the form first and the probation after it, `StartFormAsync` the other way round. Repair: let `ProposeAsync` lock the row of the probation first, as `StartFormAsync` does.

## Whether the repairs broke something

- Two proposals, HR's takeover and HR's saving at once, six rounds, then approve, send back and two savings at once: always one result, form and probation in step (apart from point 2).
- A company that drops the form while a proposal waits or was sent back goes on without it; the draft left behind is seen by nobody it is not for.
- When HR answers in the manager's draft, the manager's window with the outcome is refused once ("the form was changed; read it again") and has to be opened again. That is what the ruling asks for.
- **The join with `main`** touches only the seven files that really collided; both sides are kept, no line of `main` is lost, and the generated code has no drift.

## Run on this head

- Solution build 0 warnings; unit 2,966 and architecture 102 passed; text gate and its self-test, scope ledger.
- Integration: `Separations`, `Forms`, `Policies`, `Checklists` 85; `Employments`, `Settlements`, `Workflow` 172; `PrivacyTests`, reviews, phone gate, dependencies and roles 23. No failure.
- Tenant isolation, every address of forms, probations, separations and checklists: 46, no failure.
- Web: 2,372 unit tests, no failure; `separations.spec.ts` passed in the browser.
- Not run here: the other browser files and shards, licence gate, secret scan, the year simulation. The head carries `[skip ci]`: the full check has to run on the joint pull request or on the merge.
