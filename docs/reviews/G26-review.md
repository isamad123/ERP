# Review of G26: administration, approvals, roles and alerts (pull request #545, CR-265)

Fresh review, class B, Opus, high effort. Reviewed head `bc59de523361251b9cfe1c96da6dfa830a991c87`, read as the difference to `main`, and **run joined with `main`** (`c2286d64`, with X3 and X4; the conflicts are in documents only).
Numbers R-3961 to R-3968. Measured against `docs/slices/G26-administration.md`, the rulings R-3921 to R-3930, R-3416, CR-210, R-2290, FR-XM-32 and R-1209.
**Run** means reproduced with throwaway tests on the real API with PostgreSQL 16. **Read** means from the code alone. No product code was changed and no throwaway test is in the repository.
Findings about protection are named here only by number (R-2640); their details are with the coordinator.

**VERDICT: DO NOT MERGE YET.** High 0, Medium 5 (one of them stands in `main` and need not hold the merge), Low 3.

The part does what its slice says, and its core is sound: one comparison decides about a copy, it is asked at the request, at the approval and each time the copy is given, and a change of the ready-made role in between voids the request. The repairs are small.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3961** | Medium, run | Kernel, roles | Details with the coordinator (R-2640). | A few lines at one place; tried out by this review, the tests of the part stay green with it. |
| **R-3962** | Medium, run | Kernel, access check | Details with the coordinator (R-2640). | |
| **R-3963** | Medium, read; ruled by the coordinator | Kernel, documents | Details with the coordinator (R-2640). | |
| **R-3964** | Medium, run | `Identity/AccountValueRules.cs`, `IsTimeZone` | **A time zone the web cannot use is accepted.** The check asks .NET, which also knows the names Windows uses. "Pakistan Standard Time" (what a spreadsheet or a Windows computer says) is accepted with 201. The browser and PostgreSQL do not know that name: `Intl.DateTimeFormat` throws, and the shell works out today's date with it (`shell/Banners.tsx`), so the pages of that person fail until somebody corrects the account. This is what line B114 was to end. | Accept only the names of the IANA list: `TryFindSystemTimeZoneById(zone, out var found) && found.HasIanaId && found.Id == zone` (check that `UTC` stays accepted). One case with the Windows name in the form and one in the file. |
| **R-3965** | Low, run on the joined code; to be done when `main` is joined | `WorkflowEngine.Reading.cs`, `PeopleForAsync` | **The list of people does not follow X4 yet.** The change itself asks the person by every account (`WidenAsync`, `AccountsAsync`), the new list by one account only. So it offers somebody whom the change then refuses. Nobody can decide anything by it. | Load the request with `WidenAsync` before the first question, leave out `SamePeople` in the query, and compare the open tasks and the earlier approvals of the step by person, as `ReassignCoreAsync` of `main` does. One case with two accounts. |
| **R-3966** | Medium, run; stands in `main`, not of this part | Kernel, roles | Details with the coordinator (R-2640). It need not hold this merge. | |
| **R-3967** | Low, run and read | Tests, `AttachmentService.BlockedAsync`, `PeopleForAsync` | (a) **One fault put in on purpose is not noticed** (below): no test asks that the kind of a confidential matter is left out of the list of blocked files. The code does it. (b) `doc.files` has no index that serves the new list (by state, sender or company), and everybody with an account may open the page: every look reads the whole table of files. (c) The list for passing on reads every person who may decide before it keeps 30, and for a step that needs several approvals asks one question for each of them. | (a) One case with a paper of a case. (b) A partial index on the blocked states in a later data design. (c) A limit in the query. |
| **R-3968** | Low, read; the behaviour of `main` | Kernel, roles | Details with the coordinator (R-2640). The question the coordinator asked is answered there: it may wait. | |

## Faults put in on purpose

Five at once, against the test classes of the part (56 cases with `CaseReviewTests`): the comparison of field rules that reach no field yet; the version of the ready-made role at the approval; the people a request is about in the list for passing on; the id of the record in the answer of the access check; the kind of a confidential matter among the blocked files. **Four are noticed, the last is not** (R-3967).

## What was tried and holds

- **Roads by which a role gives something**, all listed before judging: making a role from another one; its permissions, records and fields; giving it to a person, to a group, and by joining a group; the same again at the approval; a copy of a copy; a role changed in between; a pack; `migrate`; an archived ready-made role; an import of users. Permissions, fields (single, by class, for every table, and rules for a class that reach no field today) and the company limit hold on each of them. For records see R-3961.
- **Which kinds of records lie inside which** (`ScopeRule.Within`): conditions, lists, units with and without their sections, "own" beside "direct team", and a scope that cannot be read. What is not provable is "wider".
- **The second administrator** (run on the joined code): the check of X4 in `ApproveAsync` also covers the new kind `iam.role.copy`; another account of whoever asked is refused with `own_request`. Nobody approves a copy without holding it or being an administrator of all companies; a request nobody else could decide is refused at once.
- **Segregation of duties** is asked when the copy is given, by its own content.
- **Reserved rights** travel only with the ready-made role that holds them, together with its field rules; CR-210 already lets an administrator give that role.
- **Passing on** (run): the list and the change agree for the sender, the people concerned, whoever left, another company and a missing right; a confidential kind has neither button nor list, for its approver too; the task of a confidential request is not named in the administrators' list. A stand-in is judged by the person they stand in for. The decision asks everything again.
- **Blocked files** (read): the name only for the sender and for whoever may read the record; the sender's name not for a sensitive or confidential paper; the notice names neither. An own text of a customer that still uses the file's name is shown without it and breaks nothing.
- **E-mail addresses:** lists, display names and two dots are refused. An address without a dot in its host (`name@host`) is accepted, which an own mail server may need.
- **Late runs, time limit in force, menu, boundaries:** the kernel names no HR table, HR registers its two kinds of record; no migration, permission or setting is new; no row of a customer is changed by the upgrade.

## Evidence

Built without a warning on both trees. On the joined code: `RoleCopyTests`, `ExplainRecordTests`, `AdministratorRoleGrantTests`, `SelfGrantTests`, `PassOnTests`, `StandardTimeLimitTests`, `BlockedFileTests`, `UserValuesTests`, `OpsAlertTests`: 51 passed. Throwaway tests: 17.
The builder's long suites were not repeated. The commits of the part carry `[skip ci]`: **the head has no CI run of its own, so the joined head needs one.**
