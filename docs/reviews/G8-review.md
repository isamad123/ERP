# Review of G8: insurance plans, medical claims paid by the company, raise rounds (pull request #510)

Fresh review, class B, high effort. Reviewed head `56f93077ec23f7adabe00eec4a4c296910f40a9b` (CR-236). The coordinator's gap lists and `ci.yml` (R-3207) on the same branch were not reviewed. Numbers R-3539 to R-3547.
Measured against `docs/slices/G8-benefits.md`, R-3310 to R-3319, lines A12, B41 and B42 of the gap list, FR-HRM-CMP-02, FR-HRM-CMP-05, FR-HRM-PRF-09, FR-XM-05, FR-XM-27, FR-XM-29 and FR-XM-32.
**Run** means reproduced with throwaway tests on the real API host, worker and PostgreSQL 16, with the shipped roles for HR, employees and payroll (the regular payroll steps with the rig's manager). **Read** means from the code alone.
No product code was changed on this branch; the throwaway tests are not in the repository.

**Verdict: DO NOT MERGE YET.** High 1, Medium 4, Low 3, and one point with the coordinator. R-3539 to R-3542 are to be repaired first, with the tests of R-3543.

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
