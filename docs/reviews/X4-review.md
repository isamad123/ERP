# Review of X4: one's own employment is asked of the person (pull request #542, CR-264)

Fresh review, class B, Opus, high effort. Reviewed head `f1aaeae9da2fe2b56bac24a5d47cce75f91231af`, read as the difference to `main` (merge base `5272402a`).
Numbers R-3952 to R-3959. Measured against `docs/slices/X4-own-employments.md`, the rulings R-3890 to R-3895, FR-XM-32, FR-HRM-PAY-13, FR-HRM-EMP-13 and FR-KRN-WFL-03.
**Run** means reproduced with throwaway tests on the real API with PostgreSQL 16. **Read** means from the code alone. No product code was changed and no throwaway test is in the repository.
Findings about protection are named here only by number (R-2640); their details are with the coordinator.

**VERDICT: DO NOT MERGE YET.** High 0, Medium 4 (one of them is not of this part and need not hold the merge), Low 4.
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
