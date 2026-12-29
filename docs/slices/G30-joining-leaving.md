# G30 Joining and leaving: the exit form and the probation review (CR-254, Release 1)
Status: **APPROVED** (standing ruling CR-083; part G30 of `docs/slices/release-1-gaps-parts.md`, lines B123 and B124). Register numbers R-3660 to R-3669. Review `docs/reviews/G30-review.md`, dispositions R-3669.
Release: 1.        Class: **B** (the answers of a leaver, and what a manager and HR write about a person). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: FR-HRM-ONB-05, FR-HRM-ONB-12 (with FR-HRM-PRF-03, GHR-02, GHR-06, FR-XM-05, FR-XM-32).
Builds on: S1.25a (checklists), S1.25b (probation outcome), S1.48a/b (forms), S1.71c (exit form, R-1742, R-1748 to R-1755), S1.73b (items with an action).

## Goal (plain language)
1. Somebody who leaves opens and sends the exit form in the web program, so the task can be closed and the final settlement is not held up. Nobody without the right for exit data reads the answers, and the leaver does not see them again.
2. A company can say in its probation policy: "review with this form". The line manager fills in the questions and marks and proposes the outcome; HR reads the form, answers HR's own questions and signs. After that the form never changes.

## Build
**Exit form on the web (B123)**
1. "My checklist tasks" offers "Open the form" for the person's own form and survey tasks, and the way to the paper, policy or bank details for the others. "Mark done" is offered once the thing is really there; the server says so for the person's own tasks only (`actionDone`; for everybody else it is empty, so nobody learns from the list whether a leaver has written).
2. The form page: after sending, the way back is the tasks, where the task is marked done. Nothing of the form is kept in the browser's memory once the page is left. The page says whose form it is (employee number), for HR who reads several.

**Probation review with a form (B124)**
3. **Policy.** The policy type `probation` gets the optional parameter `reviewForm`: the code of a published form of the purpose "probation review" of the same company. Without it everything stays as it is. The form page of the policy offers the forms by name.
4. **Fill in.** `POST /api/hrm/probations/{id}/review-form` starts the form of this review or opens the one begun; `GET` says how far it is. One form per review; after an extension the next review starts a new one. `?anew=true`: HR begins a form of its own in place of somebody else's draft (R-3668). It is the field `review_form_response_id` that the design has had since S1.20: no new table or column.
5. **The manager signs with the proposal.** Proposing the outcome needs the form with every required question answered, written by the person who proposes, in the version that person read; the same step sends it. It cannot be sent by itself.
6. **HR signs with the approval.** While the proposal waits, the manager's part is fixed and HR can answer the sections that are HR's alone. The approval is refused while a required question of HR is open. The approval locks the form in the same step. Refused or withdrawn: the form is a draft again.
7. **Sent back.** A proposal that HR sends back can be corrected and sent again (until now it could only be withdrawn), also by a new line manager or by HR; the form is a draft meanwhile.
8. **No way round.** Where the policy names a form, and whenever a proposal is open, a direct extension, a direct "not confirmed" and a confirmation entered as a job change are refused and point to the review.
9. **Approvals page.** The card of the request opens the form.

## Rules
- The policy in force on the day of the review decides whether a form is needed, not the one of the first day: a company that starts with forms starts with all open probations. The longest extension stays that of the first day (S1.25b). A form that was begun stays the form of that review.
- Who writes and signs the manager's part: one person, who began the form (R-3668). HR answers HR's own questions, or begins a form of its own. If the line manager has changed, the new one begins anew and the old draft goes. HR's draft is not taken over by a manager, nor a manager's by another manager while the first is still the line manager.
- The marks give the score when the manager signs; HR's own section never changes it, because the manager may see the score and not HR's section.
- What the person sees (S1.48 rule: a signed review, in the sections open to the employee): for "not confirmed" only once the exit that follows is accepted (R-1748); a form of an earlier review that the person could read stays (R-3704). Before, no list, page or data copy shows that a form exists. Nobody writes or reads a form about themself as HR.
- The exit form keeps every rule of R-1742 and R-1753.
- The forms belong to the licence key `hrm.performance`. Without it no form can be made, so none can be named; when it ends, HR takes the form out of the policy.
- No question, mark or period is shipped: they are the company's.

## Acceptance
- With the shipped roles: an employee whose resignation was accepted opens the exit form on "My checklist tasks", sends it and marks the task done; the clearance no longer names it. The line manager finds neither the form nor whether it was begun.
- With the shipped roles `line_manager` and `hr_admin`: a proposal without the form, and with a required question open, is refused; with it, HR reads the answers and marks, cannot approve before HR's own required question is answered, then approves; the form is locked. The manager never sees HR's section.
- Refused, withdrawn and sent back: the form can be corrected and the proposal made again. Extended: the second review starts a new form and the first stays.
- "Not confirmed": the employee finds no trace before the exit is accepted.
- A company without a form in its policy works as before.
- Every text in English and Urdu.

## Not in this part
A form the employee fills in about themself in the probation review; a reminder of its own for the form (the reminder of the probation's end stays); the probation review on the phone.
