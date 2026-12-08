# Review of R-533: names classed personal, per-person change log, access-log name rule, PR #238

Fresh independent review, class B (audit and classification). Reviewer: review session, Opus 5.5, high effort, 2026-12-08.
Scope: the PR diff (`origin/main...claude/r-533-name-classification`, head `eafecda`), the slice file `docs/slices/R-533-name-classification.md`,
the R-533 row (and R-598, R-600 to R-604) of `docs/registers/risks-and-changes.md`, `docs/handoff/2026-12-07-S1.53a.md` and the files the diff
touches, plus the code paths that read names. The code was checked first; the handoff and register rows were compared with it afterwards.
Because the review brief asks whether anything leaks through another route, the open R-534 branch (PR #239, `claude/r534-masking-defaults`) was
also read where it touches the same rules.

## Verdict
The core change is correct: in new change-log entries, the five name fields of `hrm.persons` and the relative's `full_name` are encrypted
under the person's key. Destroying the key makes them read as erased, and the chain still verifies. The generator refuses `names` on an unclassed
column. The database function is a new generated file. The log is only appended to. Tenancy is untouched, and CI is green.

The masking promise of R-601 does not hold for the usual user, though. In the HR reports, their exports and search, the dashboard tile and the
organisation chart, names are judged per company by merging every role that reads `hrm.persons`. So the baseline `employee` role (scope own, no
field rule), which nearly every manager also holds, reopens names that their other role masks or hides (**H1**). PR #239 (R-534) makes the four
baseline roles without a need hide `hrm.persons` `class:personal`. That now includes names, and neither branch adds the name exceptions that #239's
own R-617 asks of this slice (**H2**). Three medium findings cover:
- names that still reach the append-only log in plain text through other tables;
- two departures from the access-log rule;
- the duplicate queue.

**Not safe to merge yet. Safe once H1 and H2 are fixed and M1 to M3 are fixed or ruled on.**

| Level | Count |
|---|---|
| High | 2 |
| Medium | 3 |
| Low | 6 |

## What was checked and holds
- **Encryption per person, erasure.** `docs/data-design/hrm-people.yaml` classes `first_name`, `middle_name`, `last_name`, `name_local`,
  `father_or_spouse_name` and `person_relations.full_name` `personal`. The generated `HrmAuditCatalog.g.cs` carries them, so the change-log writer
  puts them under the subject key. `NameClassificationTests.R_533_GHR_05_R21_...` checks this through the real API and database:
  - no tag text is in any `aud.change_log` row of the person;
  - every name change has `"key": "subject"`;
  - after `SubjectKeyService.DestroyAsync` every name reads `erased`, for the person and the relative;
  - `/api/aud/verify` reports the chain intact.
- **Old entries masked by today's catalogue.** `AuditQueryService` (lines 290 to 330) decides the level from today's catalogue (`map.Of(field)`), not
  from the stored entry. So plain names in older entries are masked for a masking role too (what stays readable: see L1).
- **Access-log function.** `aud.append_name_list_access` is `security definer` with a fixed `search_path`. It takes a transaction advisory lock per
  user and table, then checks and inserts. The check reads with a snapshot taken after the lock, so two lists at once write one row. It only
  inserts (append-only kept). The look-up is cheap: index `(actor_user_id, occurred_at)` on the monthly partitions. `SensitiveAccessLog.IsNameList`
  sends only "view, no record, every field a name" to it. A record, an export or any other classed field still goes to `aud.append_access`.
  `ResourceCatalog` is registered in both hosts (`ApiHost.cs:163`, `WorkerHost.cs:91`), so the optional constructor argument is never null in a host.
- **Migrations.** There is one new file, `V202611151620__kernel__functions_s1_53b_r2.sql`, generated from `rules.yaml` (slice key `S1.53b-r2`). No merged
  migration changed. The runner applies every unrecorded file whatever its order (`TenantSchemaMigrator`), so the lower version number is harmless.
- **Tenancy.** No `tenant_id`, no row-level security and no change to tenant resolution. All 8 tenant-isolation shards are green.
- **Tests.** Every new test cites R-533 or R-600 and GHR-02 or GHR-05. None is skipped. The three assertions changed in `AuditTests.Spec03_R21_...`
  are reversed by the ruling of 2026-12-08: names were "readable", now "encrypted and erased". That is stronger, not weaker.
- **Classification.** `PrivacyTests` writes `generated, names rule` for a name column, and `docs/security/data-classification.md` matches it (the CI
  architecture step that compares the two is green).
- **Employee list.** The name search counts a name only on rows whose rule lets the caller read it (`plan.RowsWhere`, per row). The manager column
  needs both names readable. The access-log row is written under the name rule. There is no sort by name (sort is `employeeNo` or `joiningDate`
  only), so a masked name's order cannot be inferred. The generated `hrm.persons` list has no name search or name sort.
- **CI at `eafecda`.** `build-and-test`, `web`, `tenant-isolation` and every shard behind them are green: `dotnet-checks`, 4 integration,
  6 browser and 8 isolation shards.

## High

### H1. Name masking in the HR reports, their exports and search, and the organisation chart is undone by the user's own-scope employee role
**Evidence.**
- `HrReportService.PersonFieldAsync` (`src/Modules/Hrm/Erp.Hrm.Infrastructure/Reports/HrReportService.cs`, added by the PR) asks
  `fields.ForAsync(PersonAccess.Fields, "read", companyId)` once per company.
- `StrengthData.CardsAsync` (`Positions/StrengthData.cs`, line 91) uses the same per-company map for the org chart and strength cards.
- `ForAsync` (`AccessEngine.cs:253`) takes every role granting `hrm.persons.read` in that company. `Merge` (`AccessEngine.cs:343`) keeps the
  **highest** level (`roles.Max(...)`).
- The baseline `employee` role holds `hrm.persons.read` with scope `own` and no field rule (`Access/baseline-roles.json`), so its level for names is
  readable. Every manager, approver or HR clerk who is also an employee therefore gets "read-only" for names in their company, whatever their other
  role's `class:personal` (or name) rule says.

Where this reopens names for that user:
- the five HR people reports and the dashboard expiries tile (`ShapeNamesAsync`);
- their exports (`HrReportExportReader.ColumnsAsync`);
- the report name search (`NameSearchClosedAsync` stops skipping the company);
- the org chart, its CSV and PDF, and the strength drill-down cards.

The employee list judges per row (`PlanAsync` + `RowsWhere`, and per-person maps), so it masks correctly. The same user therefore sees `****` in the
list and the full name in the report next to it. The tests miss this because every test user holds exactly one role.

PR #239 found and fixed the same defect for the date of birth (its R-611: "a line manager's own employee role ... reopened the team's dates of birth
... They now ask the field plan of `hrm.persons` over the report rows (`PlanAsync` + `FieldAccessPlans.RowsWhere`)").

**Why high.** R-601 says names "follow the field rules of `hrm.persons`" in exactly these places. For the usual user they do not, and a reviewer of
the slice would believe they do.

**Fix.**
- Judge names per row from the plan of `hrm.persons` over the report rows, as #239 does for the birth date and as the employee list already does for
  its search.
- In `StrengthData.CardsAsync`, use per-person maps (`FieldAccessAsync` over the person rows) instead of the company map.
- Add one test with a user who holds `employee` plus a role that masks `class:personal`, covering the report, its export, the report search and the
  chart.

### H2. Clash with PR #239 (R-534): the baseline line manager, approvers and auditor would lose every name the field rules govern
**Evidence.**
- `origin/claude/r534-masking-defaults` (`.../Access/baseline-roles.json`; register R-610) gives `line_manager`, `payroll_approver`,
  `finance_approver` and `auditor` the rule `hrm.persons` `class:personal` **hidden** (hidden, not masked, so the last four letters are not given away).
- Its R-617 says: "If R-533 classifies the name fields ... `personal`, the `*` rule of the four roles masks names ... The R-533 slice must add name
  exceptions (read-only) to these roles and check the screens that read names outside field security."
- This PR adds no exception. Its slice (line 22) and R-601 rest on "No baseline role masks or hides personal fields of `hrm.persons` (R-534), so for
  every baseline role every screen shows names exactly as before". That stops being true as soon as both are on `main`.

What the four roles would lose:
- **`line_manager`** (holds `hrm.persons.read` scope `direct_team` and `hrm.reports.hr.read`): names in person reads, the employee list (names
  blank, no manager name, and a search by name finds nobody), the HR people reports, the dashboard tile and the org chart. The team portal and
  approval titles still show names (R-604), so the screens would contradict each other.
- **`auditor`**: names in record history and audit search.
- **The two approvers**: names on person reads.

Both branches also change `HrReportService.cs` around names and birth dates in different ways: names per company here, birth date per row there.
That conflict is not mechanical, and CLAUDE.md sends such a conflict to the product owner.

**Why high.** Whichever PR merges second silently changes what four baseline roles see on screens the R-533 acceptance says are unchanged ("Every
screen works for the baseline roles as before"), and the line manager loses a working employee list.

**Fix.**
1. Get a ruling first. The recommendation in R-617 is name fields read-only for the four roles.
2. Whichever branch lands second adds `hrm.persons` `first_name`, `middle_name`, `last_name`, `name_local`, `father_or_spouse_name` and
   `hrm.person_relations` `full_name` read-only to the four roles (a field rule overrides the class rule).
3. Settle the `HrReportService` merge on the per-row approach (H1 fix).
4. Add a test that the baseline line manager sees the team's names in the employee list, the report and the chart.

Update the slice line 22, R-601 and the release notes line to match.

## Medium

### M1. Names still reach the append-only change log in plain text through other audited tables
R-533's goal is that "after an erasure the append-only log still shows who the person was" no longer holds. With this PR it holds only for rows of
`hrm.persons` and `hrm.person_relations`. Names are copied into other audited tables that have no field class, so their change-log entries keep the
name in plain text from the day this release goes live, whatever the erasure does. Only the last item below is recorded (R-602). R-603 covers older
entries only, and R-604 covers display only.

| Table and column | How the name gets there | Locator for per-person encryption |
|---|---|---|
| `hrm.employee_letters.data` (json, "merged values, frozen at issue") | merge field `employee.full_name` (`Letters/LetterMergeFields.cs:41`), written at `LetterService.cs:289`. Audited (`HrmAuditCatalog.g.cs:45`), no class. | employment |
| `hrm.change_requests.proposed` / `current_snapshot` | a dependent or emergency-contact change carries the relative's `fullName` (and phone) (`SelfService/ChangeApplier.cs:71-83`). Audited (`HrmAuditCatalog.g.cs:26`), no class. | employment |
| `hrm.payment_lines.account_title` | snapshot of the bank account title, normally the employee's name. Audited (`HrmAuditCatalog.g.cs:98`), no class. #239 lists it too (R-614). | none: company only |
| `iam.maker_checker_requests.payload` | a held bank-account change carries `AccountTitle` (`Employments/BankAccountChangeHandler.cs:176-178` reads it back from the payload). Audited (`KernelAuditCatalog.g.cs:57`), no class. | none |
| `iam.users.display_name` | the user's name, usually the person's | R-602 |

The GHR-02 regex in `PrivacyTests` (`PersonalName()`, line 68 to 69) does not look for name or title columns, so nothing flags these, or the next one.

**Fix.** The product owner chooses.
- Class the two json columns `personal`. Both have an employment locator, so per-person encryption works, and the letter and change-request screens
  read them through their own services.
- For `payment_lines.account_title` and the maker-checker payload, either seal them (as `PayHeldChanges.Seal` does for pay plans) or record them in
  a risk for counsel next to R-603.
- Add `full_name|first_name|last_name|account_title|display_name` to the GHR-02 regex with reviewed exceptions.

The slice's acceptance line should then say "names in persons, relatives, letters and change requests" rather than imply every name.

### M2. Two departures from the access-log rule R-600 ("an export, a print and any answer that also shows another classed field every time")
**a. HR report screen with dates of birth.**
- `HrReportService.RunAsync` (line 141) calls `LogShownAsync`, which records only `_namesShown` (first and last name), with no record and action view.
- The employee master page also shows `dateOfBirth` (blanked only when the caller may not read it).
- So the access log treats that page as a name-only list: one row a day, and no birth date in it. Rule item 2 wants every time, with the date of birth.
- The export path does add `date_of_birth` (`ReadRowsAsync`), but the screen does not.
- The birth date was not logged on this screen before the PR either, but the PR now writes a row that states the wrong thing.

**Fix:** add `date_of_birth` to the screen's logged fields when shown, as `ReadRowsAsync` does.

**b. Organisation chart downloads.**
- `OrgChartService` returns the chart as CSV or PDF (lines 188 to 200) with holder names, read through `StrengthData.CardsAsync`.
- `CardsAsync` logs action `view` with no record (`StrengthData.cs:123`), so after the first chart of the day a download writes nothing.

**Fix:** pass the action (`export` or `print`) into `CardsAsync`.

**Tests:** for both, and for "a new name field writes one more row the same day" and "a name export is logged every time", which slice item 6
lists but no test covers (see L3).

### M3. The duplicate queue shows names unmasked and unlogged, ignoring the person's field rules
`GET /api/hrm/duplicates` (`People/PersonService.Duplicates.cs:44-49`):
- reads `hrm.persons` under the person read scope;
- returns `name = DisplayName(p)` (first, middle and last name, `PersonService.cs:530`), with no field shaping and no access-log row.

The person-create refusal for possible duplicates (`PersonService.cs:180-188`, `MatchAsync` at 524) also returns the matching persons' full names.
That refusal is a name-and-birth-date lookup for anyone with `hrm.persons.create`.

The slice puts these under "labels of another record" (R-604). But a duplicate case is about two persons: it is the person's own record read
through another door, which is exactly what R-601's list is for. A customer role with `hrm.duplicates.read` and a `class:personal` rule on persons
sees full names here, and `****` in the person read.

**Fix or ruling:** shape `Who()` with the person maps (`fields.FieldAccessAsync` over the visible persons) and log under the name rule, or have the
product owner confirm R-604 covers it.

## Low

### L1. Old plain-text entries: exactly what stays readable (R-603)
On a database that held people before this release:
- Every `hrm.persons` and `hrm.person_relations` change-log entry written before the release keeps before and after values of all six name fields
  in plain text. The stored change has no `class` or `key`, so `AuditValueReader` returns the plain value and never `erased`, even after the key is
  destroyed and the tables are anonymised.
- These entries are readable through record history, audit search and the audit export by any role that may read names (masked for a masking role,
  since the level comes from today's catalogue), and directly in the database and backups.
- Showing them is **not** access-logged: `AuditQueryService.cs:326` adds a field to `shown` only when the stored entry has a `class`.

R-603 is accurate but should name the access-log gap. It should also give the go-live check a query that proves a database has none, for example
counting `aud.change_log` rows of `entity_type in ('hrm.persons','hrm.person_relations')` whose `changes` hold a `first_name` or `full_name`
element without `key`. A database created after this release has none.

### L2. R-602 (sign-in e-mail, user name, display name) understates the exposure and the options
- The handoff and R-602 say a user row has no person locator. In fact HR links a user to an employment (`hrm.employments.user_ref`), so HR could
  give the change log the subject the way it already does for employment locators. The option is real, not a kernel redesign.
- `iam.users.display_name` is normally the person's name, and it is shown outside `hrm.persons` field rules: the people look-up
  (`UserConsoleService.cs:224-227`, any user with a look-up permission), the "who" of every history entry (`ActorNamesAsync`), and approval and
  delegation screens.
- Erasure anonymises the row, but older `iam.users` change-log entries keep the display name and e-mail in plain text (R-602 says so).

Recommendation: R-602 should list these routes, so the product owner and counsel weigh the actual exposure before go-live.

### L3. Test coverage short of slice item 6
Not covered:
- a new name field the same day writes one more row (the `@>` check);
- a name export logged every time;
- two lists at once write one row (the lock);
- HR report export masking (`ColumnsAsync`), the dashboard expiries tile and org chart masking;
- a user holding two roles (would have found H1).

### L4. The person's own privacy copy now withholds relatives' names
`HrmPersonalData.Shape` (line 180) withholds every `personal` column of other-person tables. With `full_name` classed, the S1.53a access copy no
longer tells a person which relatives and dependants the employer holds by name, only relation and flags. The slice notes it as a side effect, but no
R line records a ruling. Record it (a ruling or a note for counsel, GHR-05 right of access).

### L5. The once-a-day rule also covers searches that pick one person
A name-only list includes the employee list searched by employee number or filtered by `?userId=`. So a user can look up named individuals one at a
time all day with a single row logged, and that row names nobody (`entity_id` empty). This is how Q1 was ruled. Mention it to counsel with the log's
legal basis.

### L6. Dashboard log row count
`HrReportService.Dashboard.cs:57` logs `NextExpiries` (the tile's size limit) as `row_count`, not the number of rows shown. Log the count of rows
actually shown.

## Report
- High 2, medium 3, low 6.
- Not safe to merge as it stands.
- Safe to merge once H1 (per-row name judgement in reports, exports and chart, with a two-role test) and H2 (ruling on R-617 and the name exceptions
  for the four baseline roles, with the `HrReportService` merge settled) are fixed, and M1 to M3 are fixed or ruled on by the product owner.
- The core of the slice (per-person encryption of names in new entries, erasure, the name rule in the database, migrations, tenancy, tests that are
  real) is sound and green in CI.
