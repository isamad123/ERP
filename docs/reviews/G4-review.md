# Review of G4: bank accounts of employees (pull request #520)

Fresh review, class B, Opus, high effort. Reviewed head `1e113b3b165c33d3854a625178418020a36e70d0`; G4 is the difference against `4f1032ff` (`main` and pull request #522 joined in). The review began on `7c8125d5`; between the two only the phone's size allowance and three documents changed (compared).
Numbers R-3710 to R-3719; R-3718 and R-3719 come from the re-check. Measured against `docs/slices/G4-bank-accounts.md`, R-3620 to R-3629, FR-HRM-EMP-06, -18, FR-HRM-MOB-61, -62, FR-XM-32, FR-KRN-IAM-14, GHR-02 and FR-HRM-MSEC-09.
**Run** means reproduced with throwaway tests on the real API host and PostgreSQL 16 with the shipped roles, or on the real page component. **Read** means from the code alone. No product code was changed; the throwaway tests and the faults put in on purpose are not in the repository.

**Latest verdict, `2081e0ea5469d0c6fd01b86de335fd5ac20ccb42`: MERGE** (High 0, Medium 0, Low 2; section "Re-check" at the end).

**Verdict for `1e113b3b165c33d3854a625178418020a36e70d0`: DO NOT MERGE YET.** High 0, Medium 3, Low 5. The base is sound: no full number leaves the reveal, and an own request always waits. M1 and M2 are small repairs.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **M1** (R-3710) | Medium, run | `BankAccountChangeHandler.DescribeAsync` (`Own ? SameAccountAsync`), read by `AccessAdministrationService.ListPendingAsync` for `mine` | **The person who asks is told who else has the account.** R-3621 says they are told nothing, because the answer would let anybody find out whose account a number is. The approvals page also lists one's *own* waiting requests, and describes them with the approver's words. An employee who is also payroll officer, payroll manager or finance approver asked for an account that a colleague has: `GET /api/iam/maker-checker-requests/pending` answered under `mine` the colleague's number and name, and "The employee asked for this and was not told about it". A company administrator got "a person outside your records", which still says that somebody has it. A finance approver has no right to bank accounts at all. Taking the request back and asking again with another number repeats it without limit. Plain employees, line managers and payroll approvers get 403 on that page. The builder's test looks at the person's profile page only. | In the own-request handler leave out `same_account` and `answer` when `change.RequestedBy` is the signed-in person. A test with an employee who also holds `payroll_manager`: the card under `mine` is the same with and without the other person's account. |
| **M2** (R-3711) | Medium, run | `BankAccountChangeHandler.RunAsync` (no check of who asked); `EmployeeBankAccountService.RunAsync` (`OwnWaiting`), `LastRequestAsync`; audience of `hrm.bank_account.own_approved` | **A request stays approvable after the sign-in it came from was switched off or no longer belongs to the employee.** An employee's request waited; then the employment was linked to another sign-in and the old one was disabled (what HR does after "this was not me", or when the wrong user was linked). The card still said `canApprove: true` with nothing about it; approving put the account in place. The employee is not told: the notice goes to `requested_by`, the old sign-in. Their page shows no request, and asking themselves is refused with "A request of yours already waits. Take it back first", which they cannot do. The notice R-3624 is there so that a stranger in an account does not stay unseen; here the stranger's request outlives the stranger. | For the own kind, `CheckAsync` and `ApplyAsync` refuse unless the employment's sign-in is still `RequestedBy` and that account is active, with a text of its own ("asked from a sign-in that no longer belongs to this employee: refuse it"). A waiting request of another sign-in does not block the person. Tests for a changed link and for a disabled user; today showing somebody else's request on the person's page fails no test either. |
| **M3** (R-3712) | Medium, run | | Details with the coordinator (R-2640). | |
| **L1** (R-3713) | Low, run | `OwnBankChanges.Check`, action `end` | **"End" can start an ended account again, for days that are over.** An account with 40 percent had ended 60 days ago. The person's request to "end" it in five days was accepted (202) and approved: the account now counts for the 60 days before and for five more. R-3622 allows nothing before today. The card says "Change, last day 3 January" and not that the account had ended. The pages do not offer it (they do not list ended accounts); it needs the account's id from earlier. | Refuse an own `end` or `change` of an account whose last day is today or earlier (`own_from_today`), and let the last day of an own `end` never be later than the one that stands. |
| **L2** (R-3714) | Low, run (web), run (word of the phone) | `employee-bank.tsx`, `me-bank.tsx` (`open.target`), `profileReasonCode` | **After somebody else's change the open form can never be sent.** HR types a new IBAN; meanwhile the account changed; the answer is "Someone else changed this record. Reload it and try again". The page behind is read again, but the form keeps the account it was opened with: the second press sends the old version (4, the server has 5) and so does every other one. What was typed is lost on closing, and nothing says what changed. On the phone the same answer (`errors.data.concurrency_conflict`) becomes "Something went wrong. Try again, or ask HR."; the text made for it (`bank_stale`) is only reached by another key. | Take the target from the list just read, by its id, and say what changed (`Meanwhile`, R-3086); on the phone map `errors.data.concurrency_conflict` to `bank_stale`. |
| **L3** (R-3715) | Low, run (dates), read (in place) | `BankAccountPlanner.ApplyAsync` for both kinds | **A late approval changes days that are over.** Asked on 29 December "from today", approved six days later: the old account ends on 29 December and the new one counts from then, although pay may have gone to the old one in between. When the day asked for is the account's own first day, the row itself is overwritten, also if a payment was made by it meanwhile, so R-3626's reason ("has paid nothing") no longer holds. The payment lines keep the account they were made with; only the history is wrong. | Say it on the card when the day asked for has passed, and for the own kind start on the day of the approval if that is later, or never overwrite a row that a payment line names. |
| **L4** (R-3716) | Low, run (form), read (server) | `restNow` in `employee-accounts-model.ts` and `profile.ts` | **Once a new account is planned for later, no other one can be taken for the whole pay before that.** With one account until 1 February and the next from then, "New account, the whole pay, from 10 January" ends the first one only; the new one overlaps the planned one and the server answers "Only one account can take the remainder of the pay on a date". The form names the first account only and nothing says which one is in the way. | When a later account also takes the rest, name it and offer "until then", or say that the planned one has to be changed. |
| **L5** (R-3717) | Low, run | `PaymentBatchService.CreateAsync` (account on the period's payment date); texts `bnk.own.note`, `bnk.req.approved` | **Pay that is late still goes to the old account, and nobody is told.** November's payment date had passed and nothing was paid yet. The employee replaced the account "from today" and HR approved. A batch made after that, also one cancelled and made again, pays to the old account; the check of the batch passes without a warning. The rule (the account of the payment date) is older than G4, but an employee can only ask from today on, and is told "approved". | Say on the page and in the approval that pay with a payment date before that day still goes to the account before; or warn at the check of the batch when the account of a line has ended meanwhile. |

## What was tried and holds

- **Who sees a full number.** With an account and a waiting request: employee, line manager, tenant administrator and executive are refused the list; payroll officer, payroll manager, auditor and HR see it masked, with "the employee asked" and no content. Only HR reveals (each logged; one's own reveal too, `MyProfileTests`). Another person's account is "not found" on one's own address.
- **No full number elsewhere.** Not in the notices, events, stored requests, change log, page caches, title, address or storage (builder's tests, run here; the code of the forms read). On the phone typed and shown numbers live in the open screen, and the app is under the secure window for the whole session (read).
- **Always held.** With HR's own approval switched off an own request waits; the person cannot approve or refuse it, not even as HR administrator. HR for another company does not see it on the approvals page, cannot approve it (404) and cannot read the accounts.
- **Take back against approve at the same moment:** twelve pairs; always exactly one won, and the accounts agreed with the state each time. Two presses at once make one request.
- **A run and an account.** A batch made while a request waits, and the same batch after the approval, keep the account they were made with. The run's check looks at the accounts in force on each person's last day and marks missing and shared ones; the lock asks again (read).
- **The warning reaches the person by e-mail as well** (`own_asked` was queued for e-mail), so somebody who only holds the session cannot hide it.
- **The phone's gate.** Without a fresh proof the request is refused with `step_up.required` (contract scenario against a real host). Taking it back asks for none; it shows and moves nothing.
- **Lost answers.** The web form says "not known", keeps what was typed and reads the page again; a second press for the whole pay becomes a change of the account just made (read), and an own request answers "already waits". The phone says to go back and look first.
- **Both languages:** every new text stands in English and Urdu (gate: 0 failures); in the Urdu texts of G4, which were read, nothing was found.

**Faults put in on purpose** (each alone, against the six server tests of G4): 14 tried, 9 noticed. Of the other five, two are noticed by older tests (run: approving a change of one's own account by `PayDetailsTests`; the log of one's own reveal by `MyProfileTests`), one is held by a second check in the kernel (a stranger taking a request back),
one is a gap without harm (taking back a request that has run out), and one belongs to M2 (showing another sign-in's request). A fifteenth, the request without the phone's gate, is noticed by two tests of `PayGateTests`.

**Run here** (parts side by side): solution build (0 warnings), generator drift (none), 2,969 unit and 102 architecture tests; integration tests of Employments (77), SelfService with Checklists, DataDesign and Payments (1,052), Access with Notifications (232), Sod (13), Privacy (13), Environments with SupportAccess (27), Devices (58), PortableExports (29);
26 tenant-isolation cases of the addresses for bank accounts and for changes that wait; the phone's profile against a real host (8); web types and 86 web tests of the pages touched; phone types, gates and all 778 phone tests; the text gate and the scope ledger; the browser files `last-functions` and `employees`. All passed.

## Notes, not findings

- The person's own reason is not shown once a request ran out or was taken back; nothing depends on it.
- HR administrators are told that a request waits, whoever else a customer lets approve accounts; R-3624 says so.
- The complete integration, isolation and browser suites were not run; the joint pull request runs them.

## Dispositions (build session, 2026-12-29)

| Finding | What was done | The test that fails without it |
|---|---|---|
| M1 | Fixed. The handler describes one's own request in one's own words, whatever other rights one holds | `G4_R_3710_…` (three shipped roles beside Employee) |
| M2 | Fixed. A request of a sign-in that is switched off, has ended or no longer belongs to the employee cannot be approved, and the card says why; HR refuses it, the current sign-in is told; it neither shows nor blocks a new request | `G4_R_3711_…` |
| M3 | Fixed: nobody decides a change of their own account | `G4_R_3712_…` |
| L1 | Fixed. An own request about an ended account is refused, and a last day never moves later | `G4_R_3713_…`, `PayDetailsUnitTests` |
| L2 | Fixed. The web form takes the account from the list read last, keeps what was typed and says what changed; the phone says that the account changed and reads the list again | `employee-accounts.test.tsx`, `controller.test.ts`, `screens.test.tsx` |
| L3 | Fixed both ways. An own request approved late starts on the day of the approval; a row a payment line names is never written over, for HR's changes too | `G4_R_3715_…`, `PaymentTests` |
| L4 | Fixed. The form names the planned account and a new one lasts until its first day, web and phone | `employee-accounts-model.test.ts`, `profile.test.ts` |
| L5 | Fixed both ways. The page, the approval and the notice say it; the check of a batch warns `account_ended` | `PaymentTests`, `PaymentRulesUnitTests`, `G4_R_3715_…` (the card) |
| Fault without a test (another sign-in's request) | A test now | `G4_R_3711_…` |

## Re-check (fresh reviewer, 2026-12-30, head `2081e0ea5469d0c6fd01b86de335fd5ac20ccb42`)

**Verdict for `2081e0ea5469d0c6fd01b86de335fd5ac20ccb42`: MERGE.** High 0, Medium 0, Low 2 (R-3718, R-3719), both after the merge. Neither pays anybody wrongly or shows anything to the wrong person.
Looked at: the difference between `1e113b3b` and this head without what came in from `main` (`32c6e2ef2`). The throwaway tests of the first round were run again on the real API host with PostgreSQL 16.

| Finding | State | How known |
|---|---|---|
| M1 (R-3710) | Repaired | Run: with six shipped roles beside Employee, one's own waiting request names nobody else and says nothing about another holder. HR's card still does |
| M2 (R-3711) | Repaired | Run: approving the request of a sign-in that was switched off and unlinked answers `own_sign_in_ended`, no account is made, and the new sign-in neither sees it nor is stopped by it |
| M3 (R-3712) | Repaired | Run. Details with the coordinator |
| L1 (R-3713) | Repaired | Run: the "end" of an account that ended 60 days ago is refused |
| L2 (R-3714) | Repaired for a change of the same record (web and phone); what is left is R-3718 | Run (web component), read (phone) |
| L3 (R-3715) | Repaired | Run: asked for 30 December, approved on 5 January, the old account ends and the new one starts on 5 January. A row a payment line names is not written over |
| L4 (R-3716) | Repaired | The builder's tests, run; the code of both forms read |
| L5 (R-3717) | Repaired; the new warning also comes when it should not, R-3719 | Run |
| Fault without a test (another sign-in's request) | Repaired | The same fault put in again: a test fails now |

### New findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **L6** (R-3718) | Low, run (HR's form), read (My profile) | `target` in `employee-bank.tsx` and `me-bank.tsx`, `standing()` | **The open form does not follow an account that somebody else replaced.** The usual change starts today, so the old row ends and a new row with another id takes its place. The form looks for the old id. HR's form then shows no "changed meanwhile", the second press sends the ended row and gets "The change must start within the account's dates." On My profile the ended row is not listed, so the form falls back to the version it was opened with. Nothing wrong is saved, but the person is not told why and has to close the form and type again. | When the account the form was opened for has ended or is not listed any more, say "this account was replaced meanwhile" and take the one that follows it (same priority, starting on the day the other ended), or offer to open that one with what was typed. |
| **L7** (R-3719) | Low, run | Warning `account_ended` of the payment batch (`PaymentBatchService`, `PaymentRules`) | **The warning also comes when the account still takes payments.** HR changed only the share of an account "from today". The old row ended and the new one has the same number, yet the check of a batch made before says that the account has ended since and that the employee should be asked whether it still takes payments. The builder's own `PaymentTests` case changes only the title. It blocks nothing, but a warning that is often wrong is soon not read. | Warn only when no account of the employment in force today has the same number (compare the blind index), and give the test a really different number beside the case "only the share changed: no warning". |

### Faults put in on purpose (all ten noticed)

One's own request described in the approver's words; the check that the sign-in still belongs to the employee; the check that it is active; the start on the day of approval; whom the notice of a refusal goes to; writing over a row a payment line names; two for M3; the warning `account_ended`; a request of another sign-in counted as one's own. Each made at least one `G4_…` test fail; without a fault all 14 (and the payment case) pass.

### What was run on this head

Everything passed: build without errors, no difference after generating again; 2,969 unit and 102 architecture tests; integration tests of Employments (85), SelfService (30), Checklists (11), Payments (11), DataDesign (1,001), Access (200), Notifications (32), Sod (13), Privacy (13), Audit (330), Environments (6), SupportAccess (21), ExportCentre (13), PortableExports (29); of Devices the pay gate (7), the endpoint list (2) and `DeviceTests` (30); the phone contract of the profile (8); 21 isolation cases of the account and approval addresses.
Web: 113 tests of the ten files concerned, types, the browser files `last-functions` and `employees`. Phone: 780 tests, types, gates. Text gate and scope ledger. The other integration suites were not run here, and CI has not run on this head: its three required checks must be green before the merge.
