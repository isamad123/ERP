# G29 Loans, claims, trips and funds
Status: **APPROVED**: the product owner ruled that all gaps of groups A and B are built in Release 1 (R-3260); the coordinator gave this part out on 2026-12-30. The recommendations below stand as rulings (CR-083). Change request CR-266, numbers R-3931 to R-3940. Key of the generated files: `S1.142`.
Release: 1.        Class: **B** (pay, who sees amounts).        Model: **Opus, high effort**; the coordinator starts a fresh review before the merge.
Requirements: FR-HRM-EXP-03, -04, -05, -06; FR-HRM-LON-02, -03; FR-HRM-CMP-03, -04, -05, -06; FR-XM-05, FR-XM-27, FR-XM-32, GHR-06.
Lines of `docs/release/release-1-gaps.md`: A31, A32, A33, B129 to B135.
Builds on: S1.41 (loans), S1.42 and S1.75d (claims, trips), S1.44a and b (benefits, allowances, fund, rewards), S1.62b (payment runs), G1, G6, G8.

## Goal (plain language)
People see the money that is theirs, whoever must decide sees what they decide on, and a claim that was approved is paid once: never twice, never not at all.

## Found before building
- **A32 is repaired already** (G8, R-3541a N4): the run compares the claims, not the pay part. This part adds the test for expense claims and the story in the year simulation.
- **A33 is half repaired** (G8, R-3539): a **benefit** claim can be moved by hand to the next month or a payment run. Part X3 builds the same for an expense claim. Nothing moves by itself.
- **B132 is repaired already in the page** (G1): the fund is judged at the account. The table itself still knew only the company.
- **A31**: benefit claims show their amounts since G8. Open: instalments, entries and balance of the own loan.

## Build
| Line | What is built | Ruling |
| --- | --- | --- |
| **A32** | Tests for expense claims: two claims of a month, one paid by its own run, are no duplicate; the same claim twice is. | |
| **A33** | When a month's regular run is locked, every claim (expense and benefit) that waits for this month for somebody the run left out goes to the next open month by itself: the waiting input is cancelled and written again. (The move **by hand** of an expense claim is part X3's, R-3355; the one of a benefit claim G8's, R-3539.) | R-3931, R-3932 |
| **A31, B132** | Instalments, loan entries, benefit claims and fund entries are found through their loan, enrolment and account, so "own" and "my team" mean the person. | R-3933 |
| **B129** | The manager and the guarantor see the application, its reason and its planned instalments while the request waits for them. | R-3934 |
| **B130** | Sharing the profit of the same scheme and day again is said when it is looked at, when it is asked for and when it is approved, and needs a reason. | R-3935 |
| **B133** | "Write off the rest" of a travel advance: reason, second person, one entry in the ledger. | R-3936 |
| **B134** | The same receipt with another amount or day is a warning for the approver, across claims; a receipt split over lines of one claim is said. Neither stops the claim. | R-3937 |
| **B131** | The allowance report reads the whole agreed salary (structure and personal amounts), and a pay part says whether it is an allowance. | R-3938 |
| **B135** | The lists of claims, trips and loans show employee number and name; the loan list shows the kind of loan. | R-3939 |

## Rulings (recommendations, CR-083)
- **R-3931 What moves by itself at the lock, and what does not.** Moves: a claim waiting for the month of the run, for somebody who is not in the run. Stays: somebody whose settlement or correction run pays the same month (that run takes it), somebody who has left before the next month, and somebody without a next open month. Those are named as before and are moved by hand. A reopened run does not call a claim back: it is paid with the month it went to.
- **R-3932 One move, one owner.** Part X3 ran beside this one and built the move by hand of an expense claim, with its page and its columns; it is not built a second time. The words on the page of a run say what happens by itself.
- **R-3933 One rule for "whose is it".** The four tables name no person; their parent does. The masked roles, checked again: the line manager holds no right on them, the payroll approver neither; the finance approver and the auditor read them for everybody as before.
- **R-3934 Only while it is theirs to decide** (as R-2840): the person with an open task sees number, person, kind, amount, reason and the planned instalments; no ledger, no other loan. Before and after, nothing.
- **R-3935 Said, not forbidden.** Two shares for one day can be right (an addition). The reason is part of the request the second person decides on. When another one was approved in between, the request is void and is asked again.
- **R-3936 The whole rest, nothing less.** Asked for by whoever records advances (`hrm.travel_requests.settle`), decided by another person with `hrm.pay.change.approve`; the traveller and whoever made the request never. The reason stands in the ledger. When the rest changed in between, it is asked again. After it nothing more is paid out on the trip.
- **R-3937 Three words**: `duplicate` (same file, amount and day, as today), `receipt_reused` (same file in another claim), `receipt_split` (same file on several lines of this claim). The last two never block, whatever the category says. The approver is told the other claim's number only when they may read that claim.
- **R-3938 The customer says what an allowance is.** A pay part has the field "Is it an allowance?": yes, no, or not said yet. The report shows "yes" and "not said yet" and names the parts nobody has decided about, so nothing disappears in silence; "no" (the basic salary) is left out. What payroll works out each period (formulas, days) is listed without an amount. No part is decided by the product.
- **R-3939 Names by the reader's own field rules, person by person** (R-601, R-607), asked for the records of the page in one look-up, logged as a list of names. Without a right to the name the number stands alone.
- **R-3940** reserved.

## Not in this part
Telling the traveller of a write-off by a notice; pay differences of a claim already paid; G24 (tax tables, settlement), X3 and X4 ran beside this part and are joined.

## Acceptance
Each line has a test that fails without it; both languages, right to left; pages tested with the server's real answers; the year simulation, with a person with two claims in one month and one left out of a month, is green.

## Built (2026-12-30)
All ten lines, server and web, English and Urdu. What the building changed of the text above:
- **One more fault, repaired with A33** (nothing lost with a cancelled run): a run cancelled because its attendance was opened again kept the claims and one-time amounts it had taken; the month's next run paid none of them. They wait again now (`PayCalculator.LetInputsGoAsync`, called by `PayRunTableStates.CancelBeforeLockAsync`).
- **A32**: the database takes no second waiting amount of one claim for one pay part at all, whatever the checks say; an amount typed by hand beside a paid claim is still named as a duplicate.
- **B129**: the plan also stands on the loan page while the application waits, for the borrower and for payroll.
- **B130**: two people who ask at the same moment leave one request waiting.
- **Year simulation**: TWO-CLAIMS and LEFT-OUT (`YearScript.LeftOut.cs` and its pages in the book, the checks and the proofs).

**Overlap with sessions beside this one.** G24 and X3 are merged into this branch. With X3: the move by hand of an expense claim is X3's (its page is what the words `run.leftOut.noMove` point to now), and the move at the lock uses its rule that a claim goes on and never back (R-3904). X4 (CR-264) came in with `main`: the write-off now asks the person, not the account, whether somebody travels or made the trip (R-3892), as the second share of a profit already did; both have a test with a second employment.

**Page size.** Three groups of pages are over their allowance and need the coordinator (R-3568): loans-funds 54.7 of 54 KB, shared texts and metadata 335.4 of 335 KB (names of the new column), and the platform console 88.1 of 88 KB (it stands at 88.0 in `main`; this part changes no console page). Expenses (24 of 24) and travel (13 of 13) are full. The start page and the phone did not grow.
