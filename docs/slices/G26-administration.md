# G26. Administration: approvals, roles and alerts (Release 1; CR-265, R-3921 to R-3930)

Model: Opus, high effort. **Class B** (who may make and give roles, who may pass an approval on): a fresh Opus review before the merge. Key of the generated files, if any: `S1.126`.
Status: APPROVED by the standing ruling (R-3260, CR-083).
Requirements (Release 1): FR-KRN-WFL-01, -07, FR-XM-32, FR-ADM-ROL-02, -05, FR-KRN-IAM-11 to -14, FR-ADM-USR-02, FR-KRN-INT-03, FR-KRN-DOC-02, FR-KRN-JOB-06 (lines B109, B110, B113 to B117 of `docs/release/release-1-gaps.md`).
Rulings it rests on: R-3416 (a narrower copy of a ready-made role), CR-210 (the administrator gives standard roles to others), R-2290, R-2600 (nobody opens more than they may open), R-1209 (confidential requests), Q13 (who passes a task on).
Runs beside G28 (several role gifts at once), X2 (administration rules of the kernel) and X4 (own employments); their points are not built here.

## Build (in this order)
1. **B109 The time limit in force** (R-3921). The page of approval routes reads the standard limit from the server (`standardLimit` of `GET /api/wf/definitions/{id}`: days for the customer, and for each company with a limit of its own) and says it in words. "If the time runs out" says that the request first goes to the manager of the
   person asked, and only then to the one chosen here; with nobody chosen it stays open and late.
2. **B114 One check of e-mail address and time zone** (R-3922). One rule `AccountValueRules` (`Erp.Kernel.Infrastructure/Identity`), asked by every save of a user (form, interface and file, through one save interceptor) and by the change of an address. Only a value that is new or changed is judged, so a row that already holds a wrong value stays readable,
   its other fields can be changed, and the wrong value can be put right.
3. **B116 Late is counted from when a run could start** (R-3923): the later of the planned time and the making of the run. A schedule nobody plans at all is still reported by its own check.
4. **B115 Blocked files** (R-3924). `GET /api/doc/blocked-files` and the page `/admin/documents/quarantine`. The caller sees the files of the companies their right on files covers, and the ones they sent themselves. Always: kind of record, when, state. The names of the file and of the person who sent it, and the way to
   the record, only for whoever may read that record's files, or sent the file; a sensitive file asks for the sensitive right. The notice of a blocked file names the virus and leads to the page.
5. **B110 Passing one request on** (R-3925). A button "Pass on" for the approver (inbox) and for the administrator (all requests), over `POST /api/wf/tasks/{id}/reassign` and its rights. Whom to choose comes from `GET /api/wf/tasks/{id}/people?search=`, which asks the same rights and offers only people the server would accept:
   active, allowed to decide this kind in this company, not the requester nor anybody the request is about, not somebody who already has this step. A confidential request has neither button nor list. The decision asks everything again, as for every task.
6. **B117 One HR record** (R-3926). The administrator names an employee by the employee number. The answer is yes or no with the roles as its reason; nothing of the record is shown, not even whether the number exists. Only kinds of record a module names as ordinary (employee, person) are answered so; for every other kind the asker
   must be able to read the record, else the answer is "not found", the same as for a record that does not exist. Every such question is written to the access log.
7. **B113 A copy of a ready-made role** (R-3927 to R-3930, R-3416):
   - **Making it.** A tenant administrator for all companies copies a ready-made role (or a copy of one) without holding its rights. The copy always waits for a second administrator, whatever the setting says. It is made when it is approved, from the role as it stands then, and only if the role has not changed since it was asked.
   - **Narrowing it.** On a copy, an administrator takes away rights, shows fields less openly or reaches fewer people without holding them; fields and people always wait for a second administrator. A change that opens anything, compared with the copy as it is, is refused as before.
   - **Giving it.** The copy is given like a ready-made role (CR-210): to somebody else, never to oneself, for the companies the giver administers, with a second person when it is sensitive, and only while it holds no more than the ready-made role it was made from.
   - **Saying it before.** The page of a role says what the reader may change there and why not, before anything is typed.

## Rulings (recommendations, CR-083)
- **R-3921** The limit shown is the setting of the customer and, where a company has its own, of that company; the page never holds a number.
- **R-3922** A wrong value that is stored already is no obstacle to anything but itself. No row of a customer is changed by the upgrade.
- **R-3923** A run made late because the worker stood still counts from its making; what stood still is reported by the check of schedules without a run and by the check of stopped workers.
- **R-3924** Nobody downloads, repairs or deletes a blocked file here. Whoever may not read a record learns its kind only.
- **R-3925** Whoever passes a request on gives a reason; it stands in the history. An administrator passes on for the companies their right covers, and never a request that is about them.
- **R-3926** Existence is told for no kind that is not named, so a new kind is silent until somebody decides.
- **R-3927** The same comparison decides everywhere: the copy may hold what somebody would hold who had only the ready-made role for all companies (rights, records, every field), and in addition no field rule that would show a future field more openly.
- **R-3928** A copy is compared with itself when it is changed, not with the ready-made role: what was taken away comes back only by somebody who holds it, or by a new copy.
- **R-3929** "May be given" follows the comparison of the day: once somebody who holds the rights widens the copy beyond the ready-made role, or the ready-made role is narrowed, the administrator no longer gives it.
- **R-3930** The protected Tenant Admin role is not copied this way: a copy of it would be a way round its protection. (Its holder holds its rights and copies it by the ordinary rule.)

## Data design
No table, column, permission or setting is new.

## Acceptance
Each line has a test that names its FR. B113: one test for each way of widening (right, field level, records, company, later change of the copy, giving it to oneself), and the same again at the approval. B116: false and real lateness. Pages with real answers of the server (R-3441), English and Urdu.

## Not in this part
Approving several role gifts together and the tick box of the authenticator (G28). A right for HR to ask "who can do what".

## Where it stands (paused on 2026-12-30 until 2027-01-04)
**Nothing of this part has been built, tested or reviewed yet:** the last build was stopped by the pause. The branch started from `4ecc631e`, which built without errors.
- **Written, not compiled or tested:** B109 (server `WorkflowTime.StandardLimitAsync`, `standardLimit` in the answer, `confidential` on the kinds of document, page and texts in both languages), B114 (`AccountValueRules`, the save interceptor, the column in the problem list of the file, the user form, texts), B116 (one condition in `OpsAlerts`).
- **Not begun:** B115, B110, B117, B113, every test, the real answers for the pages, handoff note, the entries CR-265 and R-3921 to R-3930 in the register.
- **Found while reading.** B110: the address already refuses the requester, the people a request is about and confidential kinds, and the decision asks again; missing are the list of people (an approver may not be allowed the general people search) and the task's id in the administrators' list. B117: only employee and person need the way by
  number; other kinds stay as they are. B113: `AccessSnapshot.CoversReach` over a snapshot that holds only the ready-made role gives the comparison of R-3927; a new kind of held change needs its place in `AccessChange`, `SecondPerson`, `DescribeAsync` and the texts of the approvals page; `NeedsSecondPersonAsync` is where G28 works too.
- **Page sizes:** `administration` 209.5 KB when last measured of 292 KB allowed, `security-administration` 26.6 of 28 KB: the page of B117 may need more there. To be measured by `pnpm build`.
- **First steps when it goes on:** merge the newest `main` (or the joined branch), build, write the tests of B109, B114 and B116, then B115.
