# Review of G29: loans, claims, trips and funds (pull request #546, CR-266)

Fresh review, class B, high effort. Reviewed head `a9357c8455e5770d06a8605229781c27ff30a590`, read as the difference to `main` (`c2286d64`, joined in).
Numbers R-3977 to R-3982 (R-3983 and R-3984 are free). Measured against `docs/slices/G29-loans-claims.md`, the rulings R-3931 to R-3939, R-2050 to R-2059, R-2133, R-2135, FR-XM-05, FR-XM-27, FR-XM-29, FR-XM-32 and GHR-06.
**Run** means reproduced with throwaway tests on the real API with PostgreSQL 16. **Read** means from the code alone. No product code was changed and no throwaway test is in the repository.
Findings about protection are named here only by number (R-2640); their details are with the coordinator.

**VERDICT: DO NOT MERGE YET.** High 0, Medium 1, Low 5.

The core holds: a claim beside the salary has one waiting amount at every moment, through a lock, a reopening, a cancelled run and people who move claims by hand while the run is locked. Own amounts reach their person only. One rule is missing at one of the new steps.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3977** | Medium, run; new with this part | Expenses (R-3936) | Details with the coordinator (R-2640). | |
| **R-3978** | Low, run; the same way in `main` | Held changes of HR | Details with the coordinator (R-2640). A part of its own; it need not hold this merge. | |
| **R-3979** | Low, run | `trips.{en,ur}.json`, `trip.writeOff.reason.help`; `TravelRequestService.ViewAsync` (`entries`) | **The help beside the reason of a write-off says something that is not so.** It says that the reason stays "with the advance and in the journal". The journal rightly gets a number only. What the person who types is not told is that the traveller reads the reason on the page of the trip. | Say: the reason stays with the advance and the traveller can read it. |
| **R-3980** | Low, run | Tests | **Three rules have no test that fails without them** (see "Faults put in on purpose"). | A case where only `shared_since` can refuse, and the exact key asserted; a card line that came too late for a run which is then cancelled with its attendance; an approver who may not read the other claim sees no number of it. |
| **R-3981** | Low, read | `PayCalculator.LetInputsGoAsync`, `ClaimsMovingOn` | **What happened before the update is not put right by it.** Amounts a run kept when it was cancelled with its attendance stay taken, and claims that wait in a month locked earlier stay there. The second are named to payroll and can be moved by hand; the first are named nowhere. | If any installation has such a run: a line in the release notes with the query that lists them. Otherwise nothing. |
| **R-3982** | Low, read; a question, not a fault | R-3936 | **Whether an advance that is given up is income of the traveller is not said anywhere.** The product rightly works out no tax on it. | Put the question on the list of the payroll and tax professional (AS-4). |

## Every road of the rules, named before they were judged

- **A claim's waiting amount is written, cancelled or let go by:** the approval, the match and the taking back of a card line, the move by hand (expense and benefit), the move at the lock (new), the calculation, leaving somebody out, the cancelling of an off-cycle or settlement run, the reversal of a result, the reopening of attendance (repaired here), and the payment run. All cancel and write again; none edits an amount (R-2133). A pay run is cancelled in three places in the code; the third, a settlement run that was never calculated, has taken nothing.
- **The advance of a trip changes by:** pay-out, return, a claim's approval, the final settlement, and the write-off (new). All hold the row of the trip first.
- **The profit of a fund is shared by** one address and one approval. Both take the same lock.
- **Amounts of a loan are read through:** the detail, the plain lists of loans, instalments and entries, the lists of a claim's or loan's people (no amount), the phone's pay page, the exports, the approval card.

## What was tried and holds

- **Eight left-out claims, the lock and four people moving them by hand at once** (run): the run locks, every claim ends with exactly one waiting amount in the next month, or none and waiting for a payment run; one of the people is told to try again, nobody gets an error.
- **Left out, locked, reopened, taken in, locked and paid** (run, the case of the part): each claim is paid once, with the month it went to. A held salary keeps its claims (G8's way is unchanged).
- **Who stays:** somebody paid that month by a settlement or a correction, somebody who leaves before the next month, a claim whose amount is about to be cancelled by a second person, and somebody without a next open month. They are named, and the month does not close over them.
- **What a moved claim pays** is worked out again from the claim itself, so card lines and the advance stay off it (read).
- **The ledger of the advance** (run): the write-off is one entry, append-only, under the row of the trip, refused when the rest moved, and raises one journal event of its own. A settlement that comes in between makes the request void (read).
- **Loans** (run): manager and guarantor see the application only while it waits for them; before, after and for anybody else there is nothing. No other loan and no ledger is shown.
- **Own amounts** (run): instalments, entries and fund entries of the own loan and account only, the same through the plain lists with a filter on somebody else's. The new addresses hold no amount and stand rightly on the list of the phone's gate.
- **The access log of the claim page.** `main` writes nothing when somebody opens another person's claim with its amounts (GHR-06; the plain list does log). This part writes it, for every way the page is answered. It belongs here, and the repair is right. The entry is made on a connection of its own while the change is still open; that takes no lock of the change log, so nobody waits for anybody.
- **Oneself** (run): the traveller, whoever made the trip, and the member of a fund neither ask nor approve, by an account of another employment either.
- **The new column** is empty after an update and changes nothing in payroll; the report names what nobody has decided. The generator takes a parent named together with the company; the row is found by the parent alone, which is what the scope needs.
- **The allowance report** works out the parts of a salary by the rule the letters use, leaves statutory parts out and rounds as payroll does.
- **The year simulation** (read): nothing is bent. The book works out the month of a claim from the story alone, the check of what was paid now looks at the month of paying instead of the month of the expense, and both new checks have a proof that breaks them.
- **No statutory value and no business rule without a ruling** was found in the code, but for the question R-3982.

## Faults put in on purpose

Four at once, against the 135 cases of the classes for loans, funds, claims, card statements and payment runs.

| Fault | Noticed |
|---|---|
| Amounts of a loan for whoever may read the loan, without the field rules | yes, by two cases |
| The approval of a profit no longer compares how often the day was shared | no: the case accepts any refusal of the fund, and the changed balance gives another one |
| After a run cancelled with its attendance the late card lines are not tried again | no |
| The numbers of other claims with the same receipt shown without the reader's reach | only by chance (the claim then names itself) |

Without them the 17 cases of this part and the 124 architecture tests pass.
Not repeated: the long suites the builder ran. GitHub lists no run of the required checks for this head; they must be green before the merge, and the page sizes named in the pull request need the coordinator (R-3568).
