# Review of X3: rules around personal details and one's own records (pull request #539)

Fresh review, class B, Opus, high effort. Reviewed head `1e0a950b275a324c49fbc0ce27bd2b7d4943704c` against `main` `54459c3d`. Numbers R-3900 to R-3909.
Measured against `docs/slices/X3-personal-details.md`, the rulings R-3346 to R-3355, GHR-02, GHR-05, GHR-06, FR-XM-05, FR-XM-32, FR-HRM-PRV-04 and BR-12.
**Run** means tried through the API on a real PostgreSQL 16, with the shipped roles unless said otherwise. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository.

**VERDICT: DO NOT MERGE YET.** High 0, Medium 4, Low 6. What was built is sound and most of it holds; the repairs are small.

The repository is public (R-2640): a point about protection that is still open is only named here as "details with the coordinator".

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **M1** (R-3900) | Medium, run | `tests/Erp.IntegrationTests/Employments/OwnRecordTests.cs:240` | **A test of this part is red on the head, every time, also alone.** `X3_FR_HRM_ONB_13_…` lets a line manager read the timeline of an employment and looks for "promotion"; the shipped line manager has no right to employment events (`hrm.employment_events.read`), in this branch and in `main`, so the answer is a refusal. The integration job would fail. The pull request says that every group passed on its last run; this one was changed after its last run. With that one line left out, the rest of the test passes. | Take the line out, or give that reader a role of the test's own that holds the right, so that the masking of the note is really read. Then run the namespace `Employments` again on the last commit. |
| **M2** (R-3901) | Medium | | Details with the coordinator (R-2640). | |
| **M3** (R-3902) | Medium, saving run, delivery read | `ReportDelivery.cs` (`check.ReasonRequired`), `AttendanceReportExportReader.cs`, `LeaveReportExportReader.cs`; pull request section 6 | **A report that is sent by a schedule today stops after the upgrade when it has a name column.** The names are personal now, so the file needs a reason, and a schedule cannot give one. Making such a schedule is refused with `errors.report_schedule.needs_reason`; one that exists already fails at each run and is paused after three. Nobody is told: the run and the schedule only change their state. The pull request says that such a report "leaves the name columns out"; nothing does that. The daily muster roll by schedule is an ordinary use. | Say it in the release notes, and let `migrate` name the schedules and file exchanges concerned (`REVIEW report schedule`), as it does for roles and templates. Correct the sentence in the pull request. |
| **M4** (R-3903) | Medium, run | `EmploymentService.Changes.cs` (answer after `workflow.StartAsync`), the same in `EmploymentService.Moves.cs` | **Where one person alone is HR administrator, a change of their own record waits for ever and they are not told.** Customer with one HR administrator and no list of changes that need approval: the answer is 202 with `pending_approval`; the request itself notes `cannot_assign`, `only_excluded`. Only the administrators' page of all requests says "Nobody can decide". Before this part such a customer could make the change. That a second person is needed is the ruling (R-3348); that it is said is missing. The other refusals of this part (hire, contract, registration, device number, payout) do say it. | Use `started.CannotAssign == WorkflowStarted.OnlyExcluded`, as the early salary run does (`PayRunStageService.cs:1052`): refuse with a sentence that says who is missing, or answer it beside the state and show it. |
| **L1** (R-3904) | Low, run | `ExpensePayrollInputs.NextPeriodAsync` (`besides`), `ExpenseClaimService.Payment.cs` | **"The next open month" goes back when it is asked twice.** December to January, asked again: December. Only the month the claim stands in is left out, and the first open one is taken. No money is lost or doubled: there was one waiting input of 100 after each move. | Only months that begin after the one the claim stands in; none left: the existing refusal. |
| **L2** (R-3905) | Low, run | tests | **Five rules hold, but no test notices when they are taken out** (planted faults, see below), although the pull request says each point has a case that fails without its rule. | One case each, see the list below. |
| **L3** (R-3906) | Low | | Details with the coordinator (R-2640). | |
| **L4** (R-3907) | Low | | Details with the coordinator (R-2640). | |
| **L5** (R-3908) | Low | | Details with the coordinator (R-2640). | |
| **L6** (R-3909) | Low, read | `docs/release/release-notes-1.md` | The handoff says that the release notes "should say all this" (a second person for one's own record and for the payout, the reason for a file with names, `****` for dates and choices). They do not yet. | Add the lines with this part, or name who does. |

## Planted faults

Thirty faults, in two rounds, each one rule taken out of the code. Caught: the mask of dates, one's own change of an employment, hire, registration and field duty, an enrolment, both halves of the erasure (history; the state of a waiting change), the stage history of a candidate,
the floor of a survey, the search for a hidden name, the class of the name columns, who removes a file, the maker's right that has ended, the approver of an advance, the running step of a claim, the way a claim is moved, the words of an exit on the page and in the employment's event,
the history of an exit on a second employment, the letters of HR, the code of the gate.

Not caught, and worth a case:

1. The transfer of oneself (`EmploymentService.Moves.cs`): the test moves to a third company whose own list already asks for approval, so it passes without the rule.
2. The approver of a main employment (`PrimaryChangeHandler`): the only person who tries is also the one who asked.
3. A location exception decided through its approval task by another sign-in of the same person (`LocationExceptionHandler`); only the direct decision is tested.
4. The confirmation that a device number was removed (`DeviceMappingService`); mapping, ending and setting aside are tested.
5. The muster roll as a file and in the access log (`RegisterExportReader`, `RegisterService`), and the line in the access log for the leave liability page (`LeaveLiabilityService`).

## What was tried and holds

- **Erasure.** After an erasure of a person with a decided change of address, an emergency contact, a service request and a waiting change of a bank account, every table of the customer's database was searched as text. The values were gone from the requests, their history, the held change and the change log. Who asked, who decided, when and with what result was still there; the waiting change had ended as expired. The database refuses any other change of a request's history. For a candidate the typed words of a move go and the move stays.
- **Nothing of pay changes.** The year simulation passes (98 cases). An approved claim keeps its amount when its way of payment changes. Six moves at the same moment left one way of payment and no second payroll input; a claim a run has used stays with that run.
- **One's own records.** Changes of kind, first day, acting charge and title, a hire, contracts, probation, registrations, device numbers, field duty, enrolments and exits were tried for a first employment and for a second one in another company that has no sign-in. A colleague's record works as before.
- **Reports.** Names follow the field rules row by row on the page, in the search and in the file; no report is sorted by a name, so the order tells nothing either. A search that finds nothing for a hidden name also counts nothing. The register of wages keeps its names, as ruled.
- **Surveys, polls, reviews.** A lower number after the close opens nothing; a higher one closes more. Results of something still open are refused as before. The setting itself needs a second person. The combined review is the same for every order of the answers.
- **Files.** The maker loses the files when the request is decided or the right is gone, and the person keeps them on either employment. Only who added a file removes or replaces it.
- **Letters.** Warning and show-cause letters are closed to every payroll role, also one that stated a salary before.
- **Migrations.** Five new files, no merged file changed. Columns are added empty, two functions are new, and two append-only tables let one column each through, guarded by those functions. The generator finds nothing to write (2,265 files).
- **Texts.** The text gate passes (27,742 texts, 0 failures); the new Urdu texts looked at say the same as the English ones.

## Run here

Build of the solution (0 warnings); unit tests 3,090 and architecture tests 102, none failed; the year simulation 98, none failed; the 26 X3 cases (25 pass, M1). Of the namespaces Employments, Separations, Expenses, Recruitment (retention), Access, Metadata, Generated, Privacy and Relations 339 cases passed and none failed until the time limit of 25 minutes; the rest of them was not reached, and `Employments` ran with the line of M1 left out. Not run here: the web and phone tests, the browser tests, the tenant isolation suite and the checks of GitHub.
