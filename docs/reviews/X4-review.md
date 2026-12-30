# Review of X4: one's own employment is asked of the person (pull request #542, CR-264)

Fresh review, class B, Opus, high effort. Reviewed head `f1aaeae9da2fe2b56bac24a5d47cce75f91231af`, read as the difference to `main` (merge base `5272402a`).
Numbers R-3952 to R-3959. Measured against `docs/slices/X4-own-employments.md`, the rulings R-3890 to R-3895, FR-XM-32, FR-HRM-PAY-13, FR-HRM-EMP-13 and FR-KRN-WFL-03.
**Run** means reproduced with throwaway tests on the real API with PostgreSQL 16. **Read** means from the code alone. No product code was changed and no throwaway test is in the repository.
Findings about protection are named here only by number (R-2640); their details are with the coordinator.

**VERDICT: DO NOT MERGE YET.** High 0, Medium 4 (one of them is not of this part and need not hold the merge), Low 4.
**The latest verdict is in the re-check at the end of this page.**

The core holds: the approval engine and the held changes ask the person at the start and again at every decision, and a request left with the person alone goes on to somebody else or waits; it never approves itself. What is missing are a few places beside the engine, and one step that now looks for its approver by the wrong sign-in.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3952** | Medium, run | HR | Details with the coordinator (R-2640). | |
| **R-3953** | Medium, run; new with this part | `WorkflowEngine.StartAsync` (`about`), `ApproverResolution.AboutPerson`; every service that now sends `OwnEmployment.UsersAsync` | **A step "head of department" may find nobody for a person with two sign-ins.** The engine takes the first person named as the one whose department (or manager) is meant. The services used to name one sign-in; now they name all, and the engine sorts them by their id, so which one comes first is chance. Run with the same request twice: named as before, the head is found; named as now, the head is found only when the employment's own sign-in happens to have the lower id, otherwise the task has no approver and waits for an administrator. No shipped route uses this step, but a customer can choose it for every type. The step "line manager" is safe where the type names its employment (`subject_employment_field`); types without it (leave, overtime, loans, tax declaration, employment changes, settlement) are affected when a customer chooses that step, and then the manager of the other employment may be asked. | Keep the order in which the module names the people (it already puts the employment's own sign-in first) and add the other accounts after them; or let the modules name the employment's own sign-in only, since the engine adds the others itself. One test with both orders of the ids. |
| **R-3954** | Medium, run (engine) and read (payroll) | Kernel, payroll | Details with the coordinator (R-2640). | |
| **R-3955** | Low, run | Kernel | Details with the coordinator (R-2640). | |
| **R-3956** | Low, run | Tests | **Two faults put in on purpose are not noticed** (see below): the engine no longer asking whose document it is, and the hiring manager missing from the people of an offer. | One test in which the engine alone finds the person through the document (the sign-in is given to the bare employment after the start), and the second half of the query of an offer in the test of the types. |
| **R-3957** | Low, read | `WorkflowEngine.Reading.cs` (`changes`), `WorkflowEngine.Monitor.cs` (`canCancel`) | **Two displays still ask one account.** The number of waiting changes counts those the person asked for by another account, and the list of requests offers "cancel" where the server then refuses. Nothing can be decided by it. | Ask the same accounts as the inbox does. |
| **R-3958** | Low, read | Kernel, HR | Details with the coordinator (R-2640). | |
| **R-3959** | Medium, read; stands in `main`, not of this part | HR | Details with the coordinator (R-2640). A part of its own; it need not hold this merge. | |

## Faults put in on purpose

Three faults at once, against the 48 cases of this part named "X4": one is noticed (a held change decided by another account of whoever asked), two are not (R-3956).

## What was tried and holds

- **Every way to decide** (read, and run for claim, approve, reject, return and the inbox by the cases of the part): single and bulk approval, delegation, taking from a queue, reassignment, escalation, sending again and cancelling go through one check that knows every account of the person. A delegate who is the person is refused too.
- **A sign-in given while the request runs** counts at the next decision. Nobody changes the sign-in of an employment of their own.
- **Nobody left:** the step goes to a later step, a level up, its fallback, else to an administrator. A company whose only HR administrator is the person concerned waits; the request is shown as one that cannot be assigned. That is FR-XM-32 as written.
- **Whom the contract does not know:** an account without an employment is a person of its own. The kernel cannot know better, and the runbooks need not promise more. An error of the contract stops the decision, so it fails closed.
- **The list of types:** the 39 queries name the right table and person, and the five reasons for "about nobody" are right (a lock or reopening of a month, a comparison, a place, a confidential case whose people are judged when they are named). For payroll runs the three kinds that pay chosen people are the right ones; a regular run pays everybody.
- **Read one by one, without a finding:** bonuses, tax elections, earlier employer, checklists, offers and hiring, reviews and calibration, improvement plans, the reviewer of a task, headcount plans, HR requests, the manager's team and its day.
- **Boundaries:** the kernel asks a contract and knows no HR table; both hosts register HR's answer beside the approver directory; the operator command for escalation knows no HR type and therefore touches none.
- **Speed** (read): one more short query for the inbox and its counts, one or two for each decision; none for each task of the list.
- **One employment:** nothing changes; subjects, notices and approvers are the same.
- **The architecture test** passes on the reviewed head and finds the four usual ways of writing. What it does not see is with the coordinator.

Not repeated here: the long suites the builder ran. No run of the required checks was listed by GitHub for this head at the time of the review; they must be green before the merge.

---

# Re-check of the repairs, head `973ecfbb3e088639e9a33b68560fd692f0eed7e4`

Read: the two commits of X4 after the join of `claude/pensive-thompson-5rhpe1` at `49ca7999`; of the join itself only the one place both sides changed (the registration of the services), which is right.
Asked again: all findings of the first round and the ruling of the coordinator on R-3959. **Run** and **read** as above; the throwaway test is not in the repository.

**VERDICT: DO NOT MERGE YET.** High 0, Medium 2, Low 1 new; every other finding is repaired.

| No | Now |
|---|---|
| R-3952 | **Repaired**, run. The architecture test sees a sign-in that is read into a name first and compared later. |
| R-3953 | **Repaired**, run. The engine keeps the order of the module; every service names the employment's own sign-in first, the raise and the settlement too. |
| R-3954 | **Repaired**, run, in all the places named. |
| R-3955 | Open, Low; may wait. |
| R-3956 | **Repaired**, run. Both faults of the first round have a test. |
| R-3957 | The list of people is gone from the answers, as asked. **It breaks something else, see below: Medium.** The count and the button are as they were (Low, may wait). |
| R-3958 | **Repaired** where it was done (run); the rest is Low and may wait. Details with the coordinator. |
| R-3959 | **Repaired in part**, run: what was built holds for an employment with and without a sign-in and for merged records. **Medium: something is left.** Details with the coordinator (R-2640). |

## What holds the merge

- **R-3957, Medium, run: the frozen contract of the phone app 1.1 is broken.** Two frozen scenarios fail against this head, `leave_draft_send_and_manager_decides` (steps 8 and 14) and `leave_question_is_asked_and_answered` (steps 3, 8 and 10): `$.request.subjectUserIds: gone`, for `GET /api/wf/tasks/{id}` and `GET /api/wf/instances/{id}`. The test `FR_HRM_ROA_02_the_frozen_calls_of_the_released_app_get_the_answers_they_got` is part of the required check `build-and-test`, so it would be red. The app itself does not read the field. Repair: 1.1 is open until its release is tagged (`tests/Contracts/mobile/README.md`), so record these two scenarios again and say so in the report and the contract register; or keep the field with an answer that names nobody new.
- **R-3959, Medium, run:** details with the coordinator.

## Faults put in on purpose, second round

Four faults at once: three are noticed (the order of the people named, two accounts as two payroll approvers, a merged candidate record). **One is not noticed** (Low, R-3956): the escalation of a step where every approval counts may again pick another account of somebody who approved already. The approval itself is still refused, so nothing is decided wrongly; the task would wait with the wrong account. One case in the test of R-3954 is enough.

## Run on this head

The classes of approvals together, escalation, own employments, offers and pipeline: 97 passed. The cases of the other repaired places (case export and hold, field duty, check-in, payroll approvers, company fund, benefit claims, payments, retention of a case): 10 passed. The whole architecture suite passed. The frozen calls of leave: 2 of 4 failed, as said above. No CI was started.

---

# Second re-check, head `61b4497dd007e24d214f36e0dd1276a5140bc18b`

Read: the one commit after the join `b8ce0c3b`, and in the join a glance at the five files both parts had changed.

**VERDICT: DO NOT MERGE YET.** High 0, Medium 1, Low as before.

| No | Now |
|---|---|
| R-3957 | **Repaired**, run. The field is back, each person once by the account the module named first, and empty for a confidential request. The four frozen calls of the phone app 1.1 for leave pass; their files were not touched. |
| R-3959 | **Repaired as ruled**, run: everything on the list of the last round refuses now, for one's own application and a rival's; a list leaves out what is not for the person. **One road is left: Medium.** Details with the coordinator (R-2640). |
| R-3956 | **Repaired**, run: the escalation has its case. |
| R-3955, the rest of R-3957 and R-3958 | Low, may wait. |

**The join:** in the five files the person is asked everywhere (`OwnEmployment`), and the refusal of R-3903 stands behind both the change and the transfer of one's own.

**Faults put in on purpose:** two, both noticed (the people of a request missing from the answer; staff erasing without the new question).

**Run on this head:** offers, hiring from an offer, pipeline, retention, checks and tools, internal jobs, the feed and the review of cases: 90 passed; the cases of X4 for R-3953 to R-3959 and the frozen calls of leave: 11 passed. No CI was started.

---

# Third re-check, head `1d07967367d9c93c48a2fbd96837ebe43cc6156c`

Read: the one commit after `68ecf8a2`, and every route of recruitment one by one against the rule.

**VERDICT: MERGE.** High 0; Medium 1, which goes beyond the ruling, stands in `main` and need not hold the merge; the rest is Low.

| No | Now |
|---|---|
| R-3959 | **Repaired as ruled**, run: the last road and the two smaller gaps are closed. An approval of an offer is refused at every step, a rejection and a sending back too, also through a delegate; the bulk check never lets an offer through. Interviews, the waiting merge and the talent pools ask the same question. Nobody else is told anything. |
| R-3959, beyond the ruling | Medium, run; stands in `main`. Details and the repair (one place) with the coordinator (R-2640). |
| R-3955, the rest of R-3957 and R-3958, small rests of R-3959 | Low, may wait; details with the coordinator. |

**The change in the kernel** (`IWorkflowApprovalCheck` with the person a delegate acts for) is additive: a module without it answers as before.

**Faults put in on purpose:** two, both noticed (a waiting merge rejected without the question; a pool that shows whom it should leave out).

**Run on this head:** offers, pipeline, checks and tools, interviews and scorecards, talent pools, recruitment, who sees a job, and its forms: 76 passed. No CI was started; the required checks must be green before the merge.
