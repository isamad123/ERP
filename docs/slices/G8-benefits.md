# G8 Insurance, medical claims and raise rounds (CR-236, Release 1)
Rulings R-3310 to R-3319. **Class B** (pay, health data): a fresh Opus review before the merge. Model: Opus, high effort. Key of the generated files: `S1.44c` (G8).
Status: APPROVED by the standing ruling (CR-083) and the product owner's decision R-3260 (gaps A and B are built in Release 1).
Lines A12, B42 and B41 of `docs/release/release-1-gaps.md`. Requirements (all Release 1): FR-HRM-CMP-05, FR-HRM-CMP-02 (FR-HRM-PRF-09), with FR-XM-05, FR-XM-27, FR-XM-29, FR-XM-32, GHR-06.
Builds on S1.44a (benefits, raise rounds), S1.42, S1.62b and S1.75d (payment of claims), S1.45 (journal), S1.84 (receipts), S1.97 (pages).

## Checked in the code before building
- **A12** stands: `benefits.tsx` asks `GET /api/hrm/pay-components`, which `hr_admin` may not read, and no other shipped role makes plans; no page sends or shows a file of `hrm.benefit_claims`; the eligibility rule and coverage levels are kept by the
  server but not on the page. Already done and only used here: receipts are sensitive files, opened by the person, the maker and who decides, logged at each opening (S1.84, `RecordFileRules`).
- **B42** stands: no limit, no payment, no journal fact, no notice. Found beside it: a claim can name a covered dependant only through the API, and nothing says why a claim was refused.
- **B41** stands: the server keeps rule, percentages by rating and review cycle; the page sends an empty rule and nothing else.

## Build
1. **Plan** (`hrm.benefit_plans`, page "Plans"). One form to make and to change a plan: who may be enrolled (the rule editor of the policies), dependants, coverage levels, the pay component of the premium, a **yearly limit** (one for all, or one per
   level) with the month its year starts, and **how claims are paid**: `outside` (the insurer or somebody else pays; nothing is paid or booked here), `payroll` (with the next salary) or `payment_run` (a run of its own), with the pay component that carries it.
   The answer of the plan list names the components that fit (names only, R-3311).
2. **Claim** (`hrm.benefit_claims`). The person chooses the patient, adds receipts while sending and as long as the claim waits, and sees what is left of the yearly limit, the decision with its reason and the payment. HR opens one claim: receipts, what is
   left of the limit, amount, reason. A refusal, or less than claimed, needs a reason.
3. **Limit** (pure `BenefitLimits`): approved amounts of the person's claims in the plan whose date lies in the same benefit year; an approval above what is left is refused. Decisions of one person and plan follow each other under a lock.
4. **Payment**, the way of expense claims: one rule of what a claim still pays (`BenefitClaimPayment.StillPays`); `payroll` writes one payroll input for the first open period, `payment_run` waits for the `expense_payment` run (the same page, the same
   permission, the same stages); the payment's answer marks the claim paid or failed. The database holds: an amount never changes after the decision, a claim is in one run at most, and is paid only by the payment that carries it.
   A leaver's open claims are open items of the final settlement (FR-XM-29).
5. **Journal** (FR-XM-27): the approval of a claim the company pays is one accounting event with one fact of the new kind `benefit_claim`, key = plan code, without a name; its payment is the run's own fact.
6. **Notice** `hrm.benefit_claim.decided` to the person: that a claim was decided and where to read it; no amount, no plan, no reason. `hrm.benefit_claim.submitted` to HR: that a claim waits (its number only; added on
   2026-12-28 with R-3461), never to the person or whoever entered it.
7. **Raise rounds** (page): who takes part (rule editor), percentages by rating, the review cycle that gives the ratings; shown and corrected while the round is a draft (percentages also while it is open).
8. Year simulation: medical claims through payroll and through a payment run, with the book, the stored facts, the journal comparison and a proof that breaks it.

## Rulings (recommendations, CR-083)
- **R-3310 The plan says how its claims are paid, not the person.** An insurer that pays the hospital and a company that pays back are different plans. Plans that exist stay `outside`, so nothing starts to be paid by itself. A claim keeps the way that was in
  force when it was approved.
- **R-3311 HR gets names, no right** (as R-2944): the plan list carries `premiumComponents` (deductions) and `claimComponents` (earnings and reimbursements that may be entered once and are not statutory), id, code and name, only for whoever may make or change a
  plan there. A premium of the employee can only go through a deduction.
- **R-3312 The yearly limit counts the person and everybody covered together**, over all enrolments of the person in the plan, by the date of treatment, approved amounts only. The benefit year starts in the month the customer enters; there is no default.
  A limit per person covered or per kind of treatment is not built.
- **R-3313 The limit stops the approval, not the claim.** A person may send a claim above what is left; HR approves at most the rest. Waiting claims do not count.
- **R-3314 The run kind stays `expense_payment`.** A medical claim is paid like any other claim decided elsewhere; a kind of its own would repeat every rule about runs that carry no salary. In the list a claim shows its number and the word "benefit claim"; the plan's
  name only for whoever may read claims, never the patient or a paper.
- **R-3315 The reason of a decision is health data** (class restricted): shown to the person, to whoever decides and to roles that see restricted fields; masked in test copies; never in a notice, an event or the journal.
- **R-3316 No insurance, tax or statutory value is in code.** Whether a paid claim is taxed is decided by the flags of the pay component and the customer's tax rule.
- **R-3317 A claim is known by a short number** (`BEN-` and eight characters of its id), so HR, payroll and the accountant speak of the same claim without naming the person.
- **R-3318 A rating in the round's percentages is chosen from the scale of the review form** where a review cycle is linked (names only, as R-3311); without one it is typed. A percentage stays a suggestion (S1.44a).

## Repairs after the review (2026-12-29, `docs/reviews/G8-review.md`)
- **R-3539** The way out for a claim whose salary does not come: to the next open month or to a payment run, with a reason, while no run has it; payroll is told which claims a run leaves out.
- **R-3540** No write-off of a benefit claim; of an expense claim only as a draft or when nothing pays it. **R-3541** Claims in a held salary are told of the payment that releases it (both kinds).
- **R-3542, R-3543** Tests. **R-3544, R-3545** Plan and amount checks. **R-3546** Database rule; the paging of the two lists is left (R-3790). **R-3547** repaired.
- **Re-check, N1 to N5** (register R-3541a): held salaries released with the next month tell their claims; a move that crosses a calculation answers "try again"; two different claims are no duplicate; the notice says per kind what can be done.

## Not in this part
A limit per dependant or treatment; the employer's premium in the journal (R-187); sending claims from the phone (the phone reads benefits, R-1490); paying an insurer.

## Acceptance
Each line has a test that fails without it; both languages, right to left, 360 px, axe; the year simulation is green; no size allowance raised without the product owner (R-1820).
