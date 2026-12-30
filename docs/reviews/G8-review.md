# Review of G8: insurance plans, medical claims paid by the company, raise rounds (pull request #510)

Fresh review, class B, high effort. Reviewed head `56f93077ec23f7adabe00eec4a4c296910f40a9b` (CR-236). The coordinator's gap lists and `ci.yml` (R-3207) on the same branch were not reviewed. Numbers R-3539 to R-3547.
Measured against `docs/slices/G8-benefits.md`, R-3310 to R-3319, lines A12, B41 and B42 of the gap list, FR-HRM-CMP-02, FR-HRM-CMP-05, FR-HRM-PRF-09, FR-XM-05, FR-XM-27, FR-XM-29 and FR-XM-32.
**Run** means reproduced with throwaway tests on the real API host, worker and PostgreSQL 16, with the shipped roles for HR, employees and payroll (the regular payroll steps with the rig's manager). **Read** means from the code alone.
No product code was changed on this branch; the throwaway tests are not in the repository.

**The latest verdict is at the end of this page: MERGE at `31f057a51746e6824286a171d96d7554ecffdad5`, once the full CI is green.** What follows is the first round.

**Verdict of the first round: DO NOT MERGE YET.** High 1, Medium 4, Low 3, and one point with the coordinator. R-3539 to R-3542 are to be repaired first, with the tests of R-3543.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3539** | **High, run** | `PayInputService.CancelAsync` (`of_benefit_claim`), `PayRunFinalizeService` close, `BenefitService.MarkClaimPaidAsync` | **A claim that waits for the salary can be stuck for ever, and then its pay month never closes.** A claim of 2,500 was approved for "with the salary". Payroll left the person out of that month's run ("paid by hand"), locked and paid it. The claim still says "comes with the salary". Closing the month: refused, `pending_inputs`. Cancelling the input: refused. Marking the claim paid: refused. Rejecting it: refused. A correction run and a payment run: refused. Nobody has a way out. The money input is also stranded when the person changes the pay group after the approval (run), and by reading when a claim is approved after the person left: R-3319 (2) names that as a limit, but not that the later month cannot close. No flag on the run names it. For an expense claim the input can at least be cancelled, so the month closes | A step for payroll or HR, with a reason, that takes a waiting claim out of its month: put it in the next open period, or give it to a payment run. It cancels the input and writes a new one in one transaction. It is allowed only while no run has used the input. Tell payroll at the validation of the run that a claim of somebody left out is waiting. Tests: left out, pay group changed, leaver |
| **R-3540** | Medium, run | `SettlementHandlers.cs` (write-off), `SettlementRules.Allows` | **A claim written off with a second person's approval is paid all the same.** The final settlement offers "written off" for a medical claim. Two approved claims of a leaver were written off and the write-offs approved. The settlement's run still paid the first (1,500.50), the second stayed in the list of claims to pay, a payment run was made for it, and the settlement could be sent. The write-off changes only the settlement's item. By reading the same holds for expense claims (older) | The approved write-off ends the claim in the same transaction: its input is cancelled, it can join no run, and the journal takes the booked amount back. Or do not offer "written off" for an approved claim. The same for expense claims, here or in a slice of its own |
| **R-3541** | Medium, run; the cause is older | `PayRunStages.MarkPaidAsync`, `PaymentStatusService.AnswerClaimsAsync` | **A claim in a held salary that is released by a run of its own never hears that it was paid.** The salary with the claim (52,500) was held, released with "pay now", paid by the release run and marked paid. The claim stayed "approved, comes with the salary". An expense claim beside it did the same. The money goes out once, but the person reads the wrong thing, and by reading the claim stays an open item of a leaver's settlement. Released with the next month's payment it is right | When a release run's result is paid, answer the claims whose inputs the held result used (the hold names the run it was held from). One repair for both kinds of claim |
| **R-3542** | Medium, run | `PaymentRunTests.Benefits.cs` `DispatchAsync` | **A new test fails when it runs with its neighbours.** `..._G8_a_benefit_claim_of_a_payroll_plan_comes_with_the_salary_...` passes alone and failed in the full run of the namespace `PayRuns` on an untouched copy (183 of 184 passed). It handles five passes of 100 events. The other tests of the same customer had left more than that waiting, so the event was not reached. CI can turn red on it | Handle events until the expected one has arrived, as `RetroTests.DispatchAsync(done)` does |
| **R-3543** | Medium, run | tests of G8 | **Three faults put in on purpose were noticed by none of the G8 tests:** (a) a reversed result does not give the medical claim back, so the correction pays the person without it; (b) a payment run takes claims by what the plan says today, not by what it said at the approval (R-3310); (c) the look at the amounts waiting for payment leaves no entry in the access log. A fourth, the yearly limit forgetting claims already paid, is noticed only by the year simulation, which runs at night and not on a pull request. Deliberate faults in the reason, the payment reference and the settlement's open item were noticed at once | A test for each: reversal and correction with a claim in it; a plan changed between approval and payment, both ways; the access log entry; a paid claim counted in the limit. Also a held salary with a claim (R-3541) |
| **R-3544** | Low, run | `BenefitService` plan checks; `benefits-plan.tsx` | **Plans that cannot work are accepted, and one that must be changed cannot be.** (a) A plan "by a payment run" with a taxable pay component is saved and claims are approved; only the payment run then says that this tax treatment is not worked out off-cycle. It can be repaired: the run reads the plan's component of today. (b) When the claim component has been switched off, changing the plan to "outside" is refused because of that component, and the page hides the field then. (c) A provider or component once entered cannot be emptied; the page says the change was saved | (a) Refuse or warn when the plan is saved. (b) Ask whether the component fits only when the company pays. (c) Take an empty value as "remove", or say that it stays |
| **R-3545** | Low, run and read | `SubmitClaimAsync`, `BenefitLimits` | **What the limit counts can be steered by the date, and tiny amounts pass.** A treatment dated seven months ahead was taken and approved; it uses the limit of the next benefit year. 0.00001 is saved as a claim of 0. By reading: an approved amount with more decimals than the currency has is booked with them and paid rounded, and somebody rehired in the same year starts with a whole limit, although R-3312 says "the person" | Refuse a treatment date after today and an amount below the currency's smallest unit; round or refuse extra decimals at the decision; count by person and company |
| **R-3546** | Low, run | rule `hrm.tg_benefit_claims_payment`; claim lists | **The database rule leaves gaps that the service does not use today.** With the application's login it let through: an approved claim made by insert, above the claimed amount and approved by its maker; a decided claim deleted; the reason of a decided claim changed; the payment of a paid claim set back to "pending". And the claim lists are not paged: 23,000 claims took 5.8 seconds and 14 MB, 20,000 waiting for payment 4.1 seconds and 6 MB (busy machine) | A new claim is always "submitted"; no deletion; the reason and a finished payment never change. Pages of 50 to 100 for both lists, here or later |
| **R-3547** | | | Details with the coordinator (R-2640). | |

## What was tried and holds

- **Paid once.** Three payment runs asked for the same claim at the same moment: one was made, two refused. A payment run was reopened, recalculated and locked again: 700.00 paid once, one entry in the journal for the claim and one for its payment. One person taken out of a reopened run: the claim waits again, another run takes it, and the first run cannot take the person back.
- **Reversal.** A locked salary with a claim was reversed and paid by a correction run: the claim went out once (52,500 in all), nothing is left to pay from the first run, and the journal shows the amount, its reversal and the amount again.
- **Held salary.** Not told as paid while it is held; released with the next month's payment it is paid once and marked (but see R-3541).
- **Decisions.** Approve, approve and reject pressed at once for one claim: one stands, the others are refused, one entry for the journal. Two decisions never use the same rest of the limit. A refused claim is paid by nothing.
- **FR-XM-32.** HR cannot decide a claim of their own; payroll cannot make the run that pays their own claim.
- **Who sees what.** All eleven shipped roles were asked at eight addresses. A colleague, line manager, recruiter, approvers, executive and tenant administrator see no claim. Payroll and the auditor see number, plan and amount, never the reason or the receipts. HR sees all. The notices hold a number and a link; the journal the plan's code and the amount; the change log no reason. Test copies replace the reason. Reads are access-logged.
- **Tax.** A claim follows the flags of its pay component (R-3316). Without flags it enters no base and no gross (year simulation and worked by hand). A taxable one in a payment run stops with a reason, never untaxed in silence.
- **Currency (read).** The service and the database both refuse another currency than the pay group's.
- **Raise rounds.** HR gets reviews and ratings by name only; the payroll manager, who makes no rounds, gets none. Budget, effective date, arrears and "nobody raises themselves" are unchanged; their tests pass.
- **Migration.** Only adds columns, indexes and rules; plans that exist stay "outside". The generator changes nothing on this head.
- **Year simulation.** The book works the claims out by itself from the script and does not read the program; figures checked by hand (7,500.25 leaves 2,499.75 of 10,000; whole again on 1 July). Its proofs are real. It found the fault put into the limit in February 2032 in two checks. It knows no reversed, held or left-out claim.
- **Pages.** The builder's browser scenario passes here, with the accessibility scans, in both languages and at 360 pixels; the pictures were looked at. The text gate has no failure.

## Run here on an untouched copy

| Suite | Result |
|---|---|
| Build | 0 warnings |
| Unit, architecture | 2,908 and 99, all passed |
| Year simulation | 103, all passed |
| Compensation, settlements, expenses | 89, all passed |
| Pay runs | 184, one failed (R-3542) |
| Payments, payslips, separations, data design | 1,045, one failed: QPDF is not on this machine |
| Access, privacy, test copies, copy of all data, devices | 295, all passed |
| Notifications, performance | 61, all passed |
| Tenant isolation: benefits, raise rounds, pay ranges, claims waiting for payment | 35, all passed |
| Web | types, lint, 2,298 tests, production build (benefits 27.8 of 29 KB), `e2e/benefits.spec.ts` |

Not run: the other integration and isolation suites, the other browser scenarios, the upgrade rehearsal, the secret scan. CI was not started and has to be green before the merge.

## Before the merge

1. R-3539, R-3540, R-3541 and R-3542 repaired, with the tests of R-3543.
2. R-3544 to R-3546 repaired, or ruled on with a follow-up.
3. R-3547 ruled on with the coordinator.
4. A re-check of the repairs and a green CI run.

# Re-check at `b93e07c9da755b4c11d822755779c95705f1bdee` (2026-12-29)

Asked by the coordinator after the repairs of R-3539 to R-3547 and the joining of `claude/pensive-thompson-5rhpe1` (4f1032ff). Same way of working: the real API host, worker and PostgreSQL 16, throwaway tests outside the repository, no product code changed.
New findings are named N1 to N5, because every reserved number is used.

**Verdict: DO NOT MERGE YET.** The nine repairs are there and their tests are real, but the repair of R-3541 breaks the other, ordinary way of releasing a held salary, which was right before (N1). That is one condition in one place; the correction tried here works.

## The repairs

| No | Repaired? | Seen here |
|---|---|---|
| R-3539 | **Yes** | The person left out is named at the validation and beside the flags. The claim goes to the next month or to a payment run, with a reason; the month then closes. Refused while a run has the claim, for a second move away from the salary, for one's own claim, and for every shipped role but HR administrator and payroll manager. Three moves of one claim pressed at once: one live payment at the end. After a change of the pay group the new group's month is taken; for a leaver only the payment run. But N2, N4, N5 |
| R-3540 | **Yes** | A medical claim is no longer offered for a write-off. An expense claim is refused while something still pays it, and asked again at the approval; a draft ends with the approval |
| R-3541 | **Half** | Released with "pay now": both kinds of claims are marked as paid. **Released with the next month: no longer (N1)** |
| R-3542 | **Yes** | The whole namespace `PayRuns` ran on a loaded machine: 193 of 193 |
| R-3543 | **Yes** | See "Would the tests notice" |
| R-3544 | **Yes** | A component taxed with the month is refused for a payment run when the plan is saved, at the approval and at a move; an old component no longer stops "outside"; an emptied provider and deduction are taken away, the deduction not while somebody pays through it |
| R-3545 | **Yes** | A date after today and too many decimals are refused; a second employment of the same person shares the limit |
| R-3546 | **Yes, but the paging** | The database refuses the four statements of the first round. The reason for leaving the paging holds, see below |
| R-3547 | **Yes** | Details stayed with the coordinator |

## New findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **N1** | **Medium, run** | `ClaimInputProvider.PaidByAsync` (`ExpensePayroll.cs`), asked by `PaymentStatusService.AnswerClaimsAsync` | **A held salary that is released with the next month's payroll, the usual way, no longer tells its claims that they were paid.** A salary with a medical claim of 2,500 and an expense claim of 100 was held, released and paid with the next month (102,600 in all, each amount once). Both claims stay "approved, payment pending" for ever. A run has them, so they cannot be moved either, and by reading they stay open items of a leaver's settlement. At the first reviewed head the medical claim became "paid", and `main` does it for expense claims: merging would break what works today. Cause: the one shared question leaves out everybody whose status in the run is "held". That is right when a whole run is marked paid. It is wrong when the answer comes from a payment line of the held result itself, and the person keeps the status "held" after the release. The new test tries "pay now" only | Leave "held" people out only when the question is asked for the whole run (`employmentIds` is null). Tried here: both claims become paid, and the tests of R-3541 and of S1.62b stay green. Add the released-with-next-month case, for both kinds, to the test |
| **N2** | Low, run | `BenefitService.MoveAsync` | **Moving a claim while payroll is calculating can end in an error page.** The move holds the claim and its input first and writes the change log after; the calculation does it the other way round. In two of three rounds of twelve moves during a calculation the database stopped one of them (deadlock, 40P01), and the endpoint has no answer for it. Nothing is half done, and every claim that was moved was paid by the right way only | Take the change log first, as `ExpenseSettlement` describes, or answer the deadlock with "try again" (409), as `LeaveRequestService` does |
| **N3** | | | Details with the coordinator (R-2640). | |
| **N4** | Low, run | flag `duplicate` (`PayRunStageService`), with the move of R-3539 | **Two different claims of one person block their salary as "duplicate payment".** One claim was moved to a payment run and paid; another came with the salary of the same month through the same pay component. The regular run stops with a flag that can never be accepted. The rule is older and holds for expense claims too, but the new move makes the case ordinary. There is a way round: leave the person out, move the second claim, take the person in again, calculate | Compare claims by their claim, not by the component: an input whose source is a claim is a duplicate only when the same claim is in both runs. Or say in the flag's text what to do |
| **N5** | Low, run | text `run.leftOut.text`, `claim_still_paid` | **Payroll is told to move an expense claim, and there is no such step.** The new notice lists expense claims too and says the month cannot close "until each is moved to another payment". An expense claim cannot be moved, a payment run refuses it, and the settlement's text advises that very run. What works: payroll cancels the waiting input; then the month closes and a leaver's claim can be written off. But then nothing pays that claim any more (older) | Say for expense claims what can be done. Follow-up: the same move for expense claims |

## The paging that was left (R-3546)

The reason holds. The list of claims waiting for payment serves two kinds of claims, and the run is made from the whole list, so pages change how a run is asked for; that is a slice of its own. For HR's list the reason is weaker, since nothing is chosen from it as a whole; but it answers one status at a time, the money is not touched, and 23,000 claims are years of one customer. It stays a Low with a follow-up; it needs its own number and a place in the plan.

## Would the tests notice

24 faults were put in on purpose, in three rounds, among the tests of G8 and its repairs. **All 24 were noticed**, among them the four that nothing noticed in the first round: the reversed result that keeps the claim, a run that asks the plan of today, the missing entry in the access log, paid claims forgotten by the limit. The others: each repair of R-3539 to R-3547 taken out, the move without its checks, and the database rules loosened. N1 is the gap: no test releases a held salary with claims into the next month.

## What the joining may have broken

Every conflict was looked at: both sides are kept in the settlement's sources and texts, the page types, the proof files and the registers. The generator changes nothing. The five texts taken out are used nowhere. The page sizes are within their allowances (benefits 28.3 of 29 KB, administration 282.9 of 283 KB: the next text there does not fit). No migration of this branch is on `main` yet, so changing its two files was allowed. The head merges with today's `main` (ba07a7f1) without a conflict.

## Run here on an untouched copy of the head

| Suite | Result |
|---|---|
| Build | 0 warnings |
| Unit, architecture | 2,994 and 102, all passed |
| Year simulation | 103, all passed |
| Compensation, settlements, expenses | 95, all passed |
| Pay runs | 193, all passed |
| Payments, payslips, separations, data design, privacy | 1,064, all passed (one needed QPDF and passed once it was installed) |
| Tenant isolation: benefits, claims waiting for payment, settlements, pay runs | 66, all passed |
| Access, devices | 258, all passed |
| Web | types, lint, production build; 2,362 tests, of which six ran into the time limit on the loaded machine and passed alone; `benefits.spec.ts` and `pay-runs.spec.ts` in the browser |
| Checks | texts in both languages, generator, scope ledger, test shards, every endpoint has a page |

Not run: the other suites, the upgrade rehearsal, the secret scan. The builder's CI was cancelled on purpose: the full CI has to be green on the joined pull request.

## Before the merge

1. N1 repaired, with its test. N3 as told to the coordinator.
2. N2, N4 and N5 repaired with it, or ruled on with a follow-up; the paging gets its follow-up number.

# Second re-check at `31f057a51746e6824286a171d96d7554ecffdad5` (2026-12-29)

Asked by the coordinator after the repairs of N1 to N5 and the joining of `main` (32c6e2ef, #522). Same way of working: real API host, worker and PostgreSQL 16, the throwaway tests of both earlier rounds run again, no product code changed.

**Verdict: MERGE, once the full CI is green on the joined pull request.** Nothing high, medium or newly broken was found. Three low points are left for follow-ups.

## N1 to N5

| No | Repaired? | Seen here |
|---|---|---|
| N1 | **Yes** | The same case as before: a salary with a medical claim (2,500) and an expense claim (100), held, released with the next month and paid (102,600, each amount once). Both claims are now "paid". Released with "pay now": as before the repair, right. While the salary is held nobody is told anything |
| N2 | **Yes** | Four rounds of twelve moves while payroll calculated: no error page. 38 claims were moved and are not in the salary; 10 were not and came with it. Each claim has one live way of payment. The answer "try again" comes from the builder's test, which makes the two cross on purpose |
| N3 | Details with the coordinator (R-2640) | |
| N4 | **Yes** | One claim paid by a payment run, another with the salary of the same month through the same component: the regular run passes. An amount entered by hand through that component still stops it. The rule is pure and has its own test; anything it cannot name as a claim stays a possible duplicate |
| N5 | **Yes** | The notice says for each kind what can be done, in both languages, and the settlement's texts no longer advise a run that refuses the claim. The advice was followed step by step: once payroll has cancelled the waiting amount, a leaver's expense claim can be written off |

Whole way once more: two claims of a person who was left out were moved, one to the next month, one to a payment run in that month. The first month closed, both were paid once (53,200 with the salary of 50,000), and both are marked as paid.

## Does a repair break something that worked

Not found. The changed question of N1 speaks for "held" people only when a payment line of their own result asks; a whole run still never speaks for them, and the tests of S1.62b that hold this pass. The flag of N4 is narrower only for two different claims. The list of claims left out has another shape (`total` and `items`); only the payroll page reads it, and it was changed with it.

## Would the tests notice

Four faults put in on purpose, one for each of N1 to N4: **all four were noticed**, each by its own new test and by no other. (28 tests ran, four failed.) The case that had no test before, a held salary with claims released with the next month, has one now.

## The join with `main`

`main` as it stands (32c6e2ef) is contained, the join needed no decision by hand, and no migration came with it. The generator changes nothing, and the page sizes are within their allowances.

## Run here on an untouched copy of the head

| Suite | Result |
|---|---|
| Build | 0 warnings |
| Unit, architecture | 2,995 and 102, all passed |
| Year simulation | 103, all passed |
| Pay runs | 197, all passed |
| Compensation, settlements, expenses, payments, separations | 127, all passed |
| Payslips, data design, privacy | 1,032, all passed |
| Tenant isolation: benefits, claims waiting for payment, pay runs | 47, all passed |
| Web | types, lint, production build; 2,363 tests, of which one ran into the time limit on the loaded machine and passed alone; `benefits.spec.ts` and `pay-runs.spec.ts` in the browser |
| Checks | texts in both languages, generator, scope ledger, test shards |

Not run: the other suites, the upgrade rehearsal, the secret scan, and CI: every commit carries [skip ci], so the required checks have not run on this head.

## Left for follow-up numbers (low, they do not hold the merge)

1. The paging of the two claim lists: it has its number, R-3790.
2. An approved expense claim that waits for a salary that does not come cannot be moved as a medical claim can. Once payroll cancels the waiting amount, no run pays it any more (older than G8; the notice now says so). The same move for expense claims would close it.
3. One point with the coordinator (R-2640).
