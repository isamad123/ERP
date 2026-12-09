# R-534 part (1) review: baseline roles without a need mask personal and hide restricted fields

Reviewed: PR #239, `git diff origin/main...origin/claude/r534-masking-defaults` at `166c2a6` (13 files), against `docs/slices/R-534-masking-defaults.md`, the R-534, R-431 and
R-610 to R-617 rows of `docs/registers/risks-and-changes.md`, both `baseline-roles.json` files and the touched files. Read only to check one concern each: `AccessSnapshot.cs`
(`RoleRules.FieldLevel`), `AccessEngine.cs` (`ForAsync`, `ForEveryRowAsync`, `PlanAsync`, `Merge`), `AccessSetup.cs` (how `migrate` adds role rules), `AccessChanges.cs`
(`TouchRoleAsync`), `GeneratedRepository.cs` and the generated person endpoints (per-row field shaping, exports), `FieldSecurity.cs` (`Mask`), `EmploymentService.List.cs`,
`ReviewService.Results.cs`, `FormResponseService.cs`, `MeService.Changes.cs`, `ChangeApplier.cs`, `WorkflowEngine.Reading.cs`/`.Monitor.cs`, `WorkflowScope.cs`, the HR
`workflow.json`, and PR #238 (R-533) for where the two meet.
Reviewer: fresh Opus 5.5 session, class B (permissions and field security), high effort. No production code was changed. One scratch integration test was run locally
against PostgreSQL 16 to confirm finding H1 and then deleted (never committed).

**Summary for the product owner.** The approach is right: the change is data in the shipped roles, not code branches; the engine default is untouched, so customers' own
roles are unchanged (a test proves it); every new rule narrows access (masked, hidden or read-only where the default was "editable"), so no role gains anything; no migration
file is added and tenancy is not touched; `migrate` adds the rules only to roles the customer never edited (any edit in the role console, field rules included, stamps the
role, and a test proves an edited role is left alone and named). Generated reads, their exports and record history already decide fields row by row, and the reports'
date-of-birth defect (R-611) is fixed correctly. CI is green on all 24 checks.

**Two high points** must be fixed before the merge:
- **H1 (confirmed by running it):** an auditor who also holds the ordinary employee role (as almost every staff member does) still sees every reviewed person's final
  rating, final score and the manager's full answers through the review results page. The PR fixed exactly this kind of leak in the HR reports but not here.
- **H2 (answer to the question about R-533):** once both PRs are merged, a line manager will **not** see the team's names on the employee list, the employee profile,
  the HR reports or the organisation chart; the payroll approver, finance approver and auditor lose them too. Names are not masked (as R-617 says) but hidden, because this
  PR hides all personal fields of `hrm.persons` for these roles and R-533 makes names personal. Neither slice takes the fix; it is a few lines of role data here.

Counts: **2 high, 2 medium, 3 low.**

## High

### H1. Review results decide field access by merging every role per company, so the employee role reopens ratings, scores and answers for the auditor (same defect as R-611)
`ReviewService.Results.cs:44-48` decides `canRating`, `canAnswers` and `canScores` with `fields.ForAsync(..., p.CompanyId)`, which merges every role granting the action in
the company with "most open wins" (`AccessEngine.Merge`), ignoring each role's data scope. The auditor's own role now hides `hrm.review_participants` `class:personal` and
`hrm.form_responses` `score` and masks the answers; but the employee role (scope own, no field rules, default "editable") grants `hrm.review_participants.read` and
`hrm.form_responses.respond` too, so the merge opens everything again for any auditor who is also an employee. The auditor's own scope (`*: all`) lets them open any
participant.

Evidence (scratch test, `ReviewRig` with a signed-off review, real API and PostgreSQL, run on this branch):
- auditor alone, `GET /api/hrm/performance/participants/{id}/results`: `"final":null`, `"managerScore":null`, every group item `"answersHidden":true,"answers":null,"score":null`;
- the same kind of auditor with the employee role added: `"final":{"rating":"4","score":4.250000}`, `"managerScore":4.250000`, manager item `"score":4.250000`,
  `"answers":{"c_team":{"rating":5},"feedback":"Solid","c_quality":{"rating":4}}`, self item `"answers":{"self_notes":"I did well"}`;
- the generated read `GET /api/hrm/review-participants/{id}` as the auditor leaves `finalRating`/`finalScore` out (correct), so only the hand-written path leaks.

This breaks the slice's acceptance line ("every personal field masked or hidden, every restricted field hidden") and the rule this PR itself adds to CLAUDE.md ("never
`ForAsync` merged across roles"). `FormResponseService.CanSeeScoreAsync` (`FormResponseService.cs:520`) has the same shape (action `respond`); it does not reach the four roles
today (the line manager keeps scores read-only; the approvers and auditor do not hold `respond`) but it is the same trap.
Fix: judge the participant row by the roles whose scope covers it (`PlanAsync` over `ReviewParticipantAccess.Scope` and `ResolveAsync` of that one row, or `RowsWhere`), and
the same for the form-response checks; add an R-534 test with an auditor holding the employee role (rating, score and answers withheld) and a line manager holding the
employee role (still sees the team's results).

### H2. With R-533 (PR #238) merged as well, the four roles lose people's names on every screen that reads the person record
`RoleRules.FieldLevel` takes a field's own rule first, then the rule for its class on the resource, then the `*` class rule. This PR gives all four roles
`{"resource": "hrm.persons", "field": "class:personal", "access": "hidden"}` (`hrm/baseline-roles.json`: line manager, payroll approver, finance approver; HR extension of the
auditor). PR #238 (`docs/data-design/hrm-people.yaml`) classes `first_name`, `middle_name`, `last_name`, `name_local` and `father_or_spouse_name` `personal`. With both
merged, every name field of `hrm.persons` is **hidden** for the four roles (left out of the answer), not masked; relatives' `full_name` is masked by the `*` rule.

So, to the question asked: **no, a line manager will not see the team's names after both merge** on the screens that read the person record: the generated person read and
its export, the profile's Personal tab, the employee list's person block and name search (`EmploymentService.List.cs:120-125, 196-204`, and R-533's search rule), the HR
reports and their exports, the organisation chart and strength cards (R-533's readers). Names stay where they are labels of another record (team portal
`/api/hrm/team/members`, approvals, leave, attendance, payroll; R-533's R-604). The approvers and the auditor lose names on the same screens.

Why it matters now: R-617 says the names would be masked (`****`) and leaves the fix to the R-533 session; the R-533 slice says "No baseline role masks or hides personal
fields of `hrm.persons` (R-534)" and adds no exception. Nobody owns the fix. CI will catch it on whichever PR merges second (the matrix test here expects `masked` for a
personal name and will read `hidden`; `R534_the_payroll_and_finance_approvers..._read_names` calls `GetProperty("firstName")`, which throws when the field is left out), so it
will not slip in silently, but it will block the second merge.
Fix (role data only, safe before R-533 lands because an exact-field rule on an unclassed column changes nothing these read-only roles do): add
`hrm.persons` `first_name`, `middle_name`, `last_name`, `name_local` `read_only` to the four roles (the slice already says all four need names), add them to
`BaselineMaskingTests.Kept`, and decide `father_or_spouse_name` (recommendation: no exception, so it stays hidden for the four roles; none of them needs it to identify a
person). Correct R-617 ("hidden", and the fix is made here).

## Medium

### M1. A manager's request on behalf returns the team member's full current address, which the manager now sees only masked
`MeService.Changes.cs:221` writes `current` (from `ChangeApplier.cs:99-105`, the member's current address in full) into the workflow instance's values for an address change,
including one the line manager asks for on behalf of a team member (`/api/hrm/team/...`, `CreateChangeAsync(onBehalf: true)`). The manager is the instance's requester and
holds `wf.workflow_instances.read`; `GET /api/wf/instances/{id}` (`WorkflowEngine.Monitor.cs:106-118`, `WorkflowCoverage.Sees` with `requester == userId`) returns the values
(`WorkflowEngine.Reading.cs:404-410`), so the manager reads the address the generated read now masks. Found by reading the code; not run. The channel is narrow (it needs a
real, audited change request that HR decides) and the address was open before this PR, but it is a route around the new rule.
Fix: leave `current` out of the instance values when the request is made on behalf (HR's task can read the current value from the record), or shape it with the requester's
field plan; a test with a line manager asking on behalf.

### M2. The tests do not cover the routes the brief names beyond the person record
`BaselineMaskingTests` proves the field matrix through the role console's preview, the person and contact reads, the team list, two leave and attendance reads, the reports
and `migrate`. It does not exercise: review results and form responses (where H1 lives; the slice's own item 7 lists the line manager's reviews), the audit change-log search
and its export as the auditor (`AuditQueryService` uses `ForEveryRowAsync`, which I read as correct, but nothing proves the auditor sees personal values masked there), the
payroll approver's run review, variance and trace (only `GET /api/hrm/pay-runs` is checked; the trace's `restricted` value stays open because it has no catalogue entry,
R-614, and a test should pin that the approver still opens it), and the finance approver's loan and fund approvals (only `GET /api/hrm/loans`). Web tests cover the profile
cells only; the manager screens (`manager.test.tsx`) are unchanged, which is acceptable because the team portal reads no classed field, but say so in the handoff.
Fix: add the four checks above with R-534 in the names.

## Low

### L1. A masked address shows the last four characters of its JSON, once per address column
`FieldShaping.Mask` turns an object into its JSON text and keeps the last four characters, so an address becomes for example `****00"}` (the end of a postal code) or
`****re"}`. The web fallback (`employee-sections.tsx:95-98`) then prints the same masked text in every address column of the row (the web test accepts several). It is the
R-613 family: recommend hiding `hrm.person_addresses.address` for the approvers and the auditor, or masking objects fully (`****`), and printing it once.

### L2. The HR report export's column list still uses the merged per-company answer
`HrReportExportReader.ColumnsAsync` calls `CanReadBirthDateAsync` (`HrReportService.cs:172`, `ForAsync`), so for a manager with the employee role the date-of-birth column is
declared "visible" while the rows are blanked per row. No value leaks (the rows come from `BlankBirthDatesAsync`), but the export's metadata is wrong and the public
`CanReadBirthDateAsync` keeps the old semantics for any future caller. Recommend marking the column `masked`/partial or documenting the method as "header only".

### L3. `hrm.persons.gender` is unclassed while relatives' gender is personal
The four roles hide relatives' gender but keep the employee's own gender (and the dashboard's gender mix). Inconsistent classification rather than a defect of this PR; add
it to R-614 or classify it in a later slice.

## Checked and found sound
- Every new rule narrows: each is `masked`, `hidden` or `read_only` where the default was `editable`; the existing salary and document rules are untouched; no permission or
  scope changes (role-by-role listing of both JSON files).
- Engine default unchanged; `R534_a_customers_own_role...` proves a custom role reads date of birth, religion and contacts in full.
- `migrate`: `AccessSetup` adds rules only when `iam.roles.updated_by = created_by = system`, with `on conflict do nothing`; console edits of permissions, scopes or field
  rules call `TouchRoleAsync`, so an edited role is left alone; the test removes the rules, runs `EnsureAsync` twice and checks the edited role is named.
- Generated reads, exports and record history shape fields per row (`GeneratedRepository.FieldAccessAsync` → `PlanAsync`); the audit search uses `ForEveryRowAsync`, which
  ignores roles with partial scope. No generated list filters or sorts on a classed column; the generated endpoints of review assignments and form responses are closed.
- The report fix (R-611): celebrations, employee master blanking, age filter and dashboard age mix all use the same row predicate; the test shows the manager's own birthday
  stays and the team's goes.
- Write paths are unaffected (the read-only rules apply to reads; the performance, forms and checklist suites pass in CI).
- Approval task contexts of manager-routed document types carry no classed field; the change request's values (`summary`, `current`) go to HR by default (R-614); see M1 for
  the requester's view.
- Tests cite R-534; none skipped or weakened; CI: `build-and-test`, `web`, `tenant-isolation` and all their shards green at `166c2a6`.

## Verdict
Safe to merge once H1 and H2 are fixed and M1 and M2 are fixed or ruled on. The lows can be recorded on R-613/R-614.

## Re-review of fixes

Reviewed: PR #239 at `cce96c1` (main merged in: R-533 names from #238, R-620, R-621), only the changes since the review above: `git diff d73be813 cce96c1` less the
merged-in main content, that is commits `8dce89e6` (H1, M1, M2), `75ae6ace` (H2 matrix), the R-611/R-607 merge of `HrReportService.cs` and the name rules of
`hrm/baseline-roles.json` as merged. Read to check one concern each: `FieldSecurity.cs` (`ResolveAsync`, `RowsWhere`: a row no part covers gets the merge of all parts),
`AccessEngine.PlanAsync`, the generated `FormResponseAccess`/`ReviewParticipantAccess` (scope and classes), `FormResponseService.cs` (every caller of `ScoresShownAsync`),
`ReviewService.Results.cs`, `MeService.Changes.cs` (workflow values and `current_snapshot`), `HrReportService.cs` and `.Dashboard.cs` (birth date, names, age filter,
celebrations, exports), the remaining `ForAsync` callers in HR. Reviewer: fresh Opus 5.5 session, class B, high effort. No production code changed; one scratch
integration test was run against PostgreSQL 16 to confirm finding N1 and then removed (never committed). CI at `cce96c1`: all 24 checks green.

**Summary for the product owner.** The four fixes do what they say: an auditor who is also an employee no longer sees other people's ratings, scores or review answers;
the four roles read people's first, middle, last and local names and do not see the father's or spouse's name; a manager's request on behalf of a team member no longer
carries the member's current address; the new tests cover the routes the review named. But trying to break the birth-date rule found one new hole that is not in the
fixes themselves: **the strength report accepts the age filter without the check the employee list has, so a line manager can work out a team member's exact date of
birth** (confirmed by running it). It is a one-line fix and must be made before the merge.

Counts: **1 high, 0 medium, 3 low.**

### High

#### N1. The strength report's age filter is not checked, so a line manager recovers a team member's exact date of birth
`HrReportService.ResolveAsync` refuses `ageFrom`/`ageTo` only when `code == HrReportCodes.EmployeeMaster` (`HrReportService.cs:376`), but `StrengthAsync` reads the same
`EmployeesAsync` query (`:469`), which applies the age filter (`:436-437`). The strength report needs only `hrm.reports.hr.read` (no permission of its own, `:67`), which the
baseline `line_manager` holds, and its export goes through the same `ResolveAsync`. With `employmentId` (or a unit with one person) and a sweep of `asOf`, the head count
turns 0 or 1 on the birthday. The dashboard is safe (`DashboardAsync` drops the age filters before resolving).

Evidence (scratch test, `BaselineMaskingTests.TeamAsync` rig: line manager with the employee role, team member born 1996-12-14, real API and PostgreSQL, this branch):
- `GET /api/hrm/persons/{member}` as the manager: no `dateOfBirth` (hidden, as R-534 intends);
- `GET /api/hrm/hr-reports/strength?companyId=..&employmentId={member}&ageFrom=29&ageTo=29&asOf=2026-12-09`: `"headcount":1`; `ageFrom=30&ageTo=30`: `"headcount":0`
  at `asOf=2026-12-13` and `"headcount":1` at `asOf=2026-12-14`: the birth date, exactly.

This defeats the R-431/R-534 ruling (the line manager does not see the team's dates of birth) and R-611's claim that the age filter is decided row by row. The code
predates this PR (S1.51b), but this PR is the one that makes the date of birth hidden from line managers, so the hole is now a breach of its own acceptance line.
Fix: apply the `BirthDatesReadableAsync` refusal to every report that takes the age filter (drop the `code == EmployeeMaster` condition, or refuse `ageFrom`/`ageTo` on
`strength`), and add an R-534 test: the strength report with an age filter as the line manager is refused, as HR it answers.

### Low

#### N2. A row that no read scope of `hrm.persons` covers gets the most open answer of all the caller's roles
`FieldAccessPlans.ResolveAsync`/`RowsWhere` give a row no part covers the merge of every part. The HR reports place their rows by the `hrm.employments` read scope but judge
the date of birth (and names) by the `hrm.persons` read plan, so a customer role that grants `hrm.employments.read` widely but not `hrm.persons.read`, held together with the
employee role, opens those rows' dates of birth through the employee role. Not reachable with the shipped roles (all four grant both reads with the same scope) and the same
answer as before R-611 (the per-company merge), so not a regression. Recommendation (record on R-614): treat a row outside every part's scope as hidden in the report
predicates, as `ReviewService.ResponseAccessAsync` already does with its explicit `covered` set.

#### N3. Relatives' names are masked, and a masked name shows its last four letters
Per the ruling (R-607, R-621) relatives' `full_name` gets no exception and is masked by the `*` rule; `FieldShaping.Mask` keeps the last four characters, so the four roles
read the end of the relative's name (often the family name). The R-613 family; the father's or spouse's name is correctly hidden (resource rule on `hrm.persons`).
Recommendation: when R-613 is taken, mask names fully, or give the four roles `hrm.person_relations` `full_name` hidden.

#### N4. On a request made on behalf, the HR approver's task shows an empty "current value"
M1's fix sends an empty `current` for every on-behalf change, so HR sees the proposed value only and must open the record to compare. Correct for the manager (the
requester); a small loss for HR. No action needed beyond a line in the handoff; if wanted later, show `current` in the task view only to the task's assignee.

### The fixes checked

- **H1, fixed.** `ReviewService.ResultsAsync` judges the participant by `PlanAsync` + `ResolveAsync` over the participant read scope (the same scope that let the caller in,
  so the row is always covered and the "merge of all" fallback never applies); answers and scores by `ResponseAccessAsync`, which first keeps only responses that a role
  granting `hrm.form_responses.respond` covers (scope on `subject_employment_id`) and treats the rest as hidden; anonymous aggregates need every response shown. An auditor
  with the employee role: the employee part covers only their own review, the auditor holds no `respond`, so nothing opens; the subject still sees their own signed-off
  review; a line manager with the employee role still sees the team's (all three in `R534_H1_...`). `FormResponseService.ScoresShownAsync`: all three callers pass rows
  already let through by the `respond` scope (`ReadableAsync` and `ListAsync`), so its reliance on that is sound. The rating copies in increments and outcomes are R-614.
- **H2, fixed as ruled.** The four roles carry `hrm.persons` `first_name`, `middle_name`, `last_name`, `name_local` `read_only` (field rules beat the class rule), the
  `hrm.persons` `class:personal` hidden rule keeps `father_or_spouse_name` (and date of birth, religion) hidden; the matrix now reads the `generated, names rule` rows and
  expects exactly that (`Names`, `PersonalHidden`). Names and the date of birth are separate fields, so a role that reads names never reads the date of birth through
  them; the report's name search covers first and last name only and is itself judged row by row (R-607).
- **Birth date in `HrReportService`, merged correctly** (apart from N1). The employee master blanks per row with the same `RowsWhere` predicate as the age gate and the
  celebrations; birthday rows are removed by that predicate before the kind and search filters, so `kind=birthday` or a search cannot bring them back; the dashboard's age
  mix is refused unless every row is readable; the export's column list is documented as an upper bound and its rows are shaped per row (L2 settled).
- **M1, fixed.** `current` is left out of the workflow values on behalf; the stored `current_snapshot` is `personal` (masked for the line manager on the generated read) and
  the self-service list never returns it; there is no resubmit path for change requests.
- **M2, done.** Auditor change search, history and export masked; payroll approver's task, review, variance, results and trace (trace still opens, R-614); finance
  approver's loan task and loan; each fails or passes on the stated assertion, none skipped or weakened.

### Verdict
H1, H2, M1 and M2 are fixed correctly. **Not yet safe to merge: N1 (strength report age filter) must be fixed first**; it is a one-line guard plus a test. The lows can be
recorded on R-613 and R-614.
