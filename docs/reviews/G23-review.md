# Review of G23: payments, bank files and the comparison with the old system (pull request #531)

Fresh review, class B, Opus, high effort. Reviewed head `338ac0717d53501bdbec0bd4997d90dbee96316a` against `main` `32c6e2ef`.
Measured against `docs/slices/G23-payments.md`, lines B91 to B95 of `docs/release/release-1-gaps.md` and `docs/slices/release-1-gaps-parts.md`, rulings R-3630 to R-3639, FR-HRM-PAY-23, -25, -35, FR-XM-05, -06, -27 and -32.
**Run** means reproduced with throwaway tests on the real API host and PostgreSQL 16. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository.

**Verdict after the repairs (`7eb3e70f`): MERGE**, see "Re-check" at the end.

**First verdict (`338ac071`): DO NOT MERGE YET.** Medium 2 (R-3797, R-3798), Low 6. Two more points about protection stand with the coordinator (R-3795, R-3796).

What the part promises mostly holds: money was paid once in everything tried, including people pressing at the same moment; a paid payment never changes; nobody sees an amount or an account they may not see.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| R-3795 | with the coordinator | | Details with the coordinator. | |
| R-3796 | with the coordinator | | Details with the coordinator. | |
| **R-3797** | Medium, run | `TemplateSandbox.UsedFields` (a field of a line counts as used when any name in the layout ends the same way); `PaymentBatchService.FindingsAsync` | **"One of the two is enough" (B91) does not work in a layout that also prints the company's own account.** Two layouts, the same person with an account number and no IBAN. Lines with `iban_if_any` and `account_number_if_any`: accepted. The same lines with `{{ company.iban }}` in the header: refused, "IBAN missing" for line 1. `company.iban` ends in "iban", so the check believes the lines print the strict `iban`. The same goes for `company.account_number` and people with only an IBAN, the case B91 is about (read). A bank file normally names the account the money is taken from, so this meets most real layouts, and whoever writes the layout has no way round it. The shipped example prints nothing of the company, so no test sees it. Review M6 of S1.40a had reported this effect and recorded it as repaired. Nobody is paid wrongly: the file is refused. | A mention that is exactly the path of a field outside the list (`company.iban`) does not count for the field of the lines. A test with the company's account in the header, for each of the two fields. |
| **R-3798** | Medium, run | `PaymentsOwed.AccountNow` (falls back to the account that takes the rest); index `uq_payment_lines_result_id_bank_account_id`; `ReissueAsync` | **A refused part of a split salary cannot be paid again once its account was closed.** 10,000 to account 1, the rest to account 2; the bank refused the first and paid the second; HR ended account 1. The list says "Corrected", because the payment would now go to account 2. Paying again ends in an internal error: the database allows one live payment per salary and account. The same with "only the corrected ones" and with a reason, so everybody else in that batch waits too and the run is never paid. Nothing is stored wrongly. It works again only when HR adds a new account in the first place of the order, which nothing says. The fallback is older than this part (read in `main`), but the word "Corrected" and "pay only the corrected ones" now rest on it. | Treat an account that already carries a live payment of the same salary, or that two refused lines would share, as "no account in force", with the employee named; or let the database count such a payment apart. Never an internal error. Test with a split salary. |
| R-3799 | Low, run | `ReissueAsync` (`NoCurrentAccount`); `payment-again.tsx` (`same` only for `same_account`) | One corrected person and one without any account in one batch: paying again is refused with "no payment account in force", without a name, and the page then offers no "pay only the corrected ones", although the server would do it (tried: it paid the corrected one and left the other). One person who left holds up the others. | Answer both cases alike (`lines`, `others`) and offer the same button. |
| R-3800 | Low, read | `ParallelSignoffHandler`; `modules/kernel/approvals.tsx` (`server(e.key)` without values) | An approver whose approval is stopped by a difference that is open again reads "Differences not explained yet: {count}.", with the placeholder in the sentence, in both languages. The number is sent, but as a detail the inbox does not read. | A text without a number for the approval, or let the inbox fill it in. |
| R-3801 | Low, run | `RoleDirectory.AnybodyElseHoldsAsync` | Somebody who holds the right with the reach "own records" counts as the second person, but gets "not found" when they try. The maker is refused as well, so nobody can confirm. No shipped role is like this. | Count only people whose role reaches the company's batches. |
| R-3802 | Low, run | tests | **6 of 18 deliberate faults went unnoticed** by the tests of this part and the classes around them: the net amount of accepted differences shown to people without the right to amounts; a second person whose account has ended still counted; an expense claim called paid while a cancelled repayment of the same salary is still owed; the payments of a reversed salary offered again; payments already covered by others offered again; the page telling somebody of another company that they may confirm (the address itself refuses them). The code is right in each; the tests would not say so if it changed. | One case each; the first matters most. |
| R-3803 | Low, run | `PaymentBatchService.ValidateAsync` (takes no lock) | "Check" and "Cancel" pressed at the same moment: the check can end in an internal error, because the batch is already cancelled. Nothing is stored wrongly. It was possible before for the first lists and is now for repayments. | Take the batch lock and read again, as the download does. |
| R-3804 | Low, read | `ParallelRunService.AcceptAsync` (no lock on the comparison); `ParallelSignoffHandler` | An acceptance taken back in the very moment of the approval could leave a comparison signed off with an open difference: the approval holds the comparison while it counts, the taking back does not ask for it. One try at the same moment went well (the approval was refused). | Lock the comparison in `AcceptAsync` as the approval does. |

## What was tried and holds

- **Paid once.** Twelve rounds of refusing, paying again, and downloading and cancelling the new list at the same moment: always exactly one of the two happened, and at the end one paid line of the right amount and a paid run. Two people paying again at once: one new payment. A confirmation and a bank reply at once: one counted, the other was refused, nothing was overwritten.
- **Never changes (FR-XM-05).** The database rules on payment lines are untouched. A replaced line stays; a cancelled list's line only names the one that follows it. Confirmations are only added to, and the database refuses an incomplete one and one by the maker without the mark "alone".
- **The run's total (B92).** Cash and cheque lists pass while a refused payment waits; the run is paid only with the last one. The rule on reopening a run still sees the first batch, so a cancelled repayment opens no door (read). A reversal stays possible only while nothing is paid, and its payments then leave the list (read).
- **The same account (B93)** is compared with the one the bank refused, also through a chain of cancelled lists. The answer names lines and employee numbers, no account.
- **Confirming (B94)** asks its right for the batch's company: somebody with the right in another company gets "not found", and the page offers them nothing. Without the salary class no amount is in the answer; accounts stay masked. Disabled people, ended roles and roles of another company do not count as a second person; members of a group do.
- **The comparison (B95).** Somebody without the salary class gets the counts and no amount, for the accepted ones too (run). The share, the counts and the sign-off's wait are right at the request and at the approval.
- **The repaired example (B91).** The checksum named is that of the text in `main`. A changed layout, a person's own text and a layout switched off stay; a second run changes nothing. No bank's layout and no statutory value was added.
- **English and Urdu** are complete (text gate: 0 failures); the Urdu needs its native reader (R-3639).
- **The faults that were noticed (12 of 18):** the maker may confirm; confirming before the download; somebody of another company, with an ended role or disabled counted as a second person; the refused account used without a reason, or without its entry in the security log; the total without what is owed; a cancelled repayment taking the run's other lists along; cancelling after the file left; a cancelled line marked as replaced; the approval given with open differences.

## Run here

Solution build (0 warnings). Unit 2,970, architecture 102, the part's own payment tests 7, payment and comparison pages 50: all passed. Customer isolation for the payment and comparison addresses 26, `/confirm` among them, all passed. Frozen migrations, text gate, shard lists and scope ledger: fine. Not run: the browser files, the year simulation, the upgrade rehearsal with two packages (not run by the builder either, R-3631) and the full integration suite. No CI has run on this head.

# Re-check at `7eb3e70ff5b762a5f3eec6380de5ed5734ca96e9` (2026-12-30)

One commit since the first review; `main` has not moved (`32c6e2ef`). Looked at: the ten points, and what their repairs touch (the unique key of payment lines, the reading of layouts in the kernel, who counts as a second person, the bank's reply, two locks).

**Verdict (`7eb3e70f`): MERGE.** No High or Medium left. Two new Low points, neither holds the merge.

| No | Now | How it was checked |
|---|---|---|
| R-3795 | Repaired | Details with the coordinator. Run. |
| R-3796 | Repaired as ruled | Details with the coordinator. Run, both cases of the ruling. |
| R-3797 | Repaired | Run: the two layouts of the first review. Line 1 is no longer refused for its IBAN when the header prints the company's. The new check of the company's own account still works. |
| R-3798 | Repaired | Run: 10,000 refused, its account closed, 40,000 paid. Paid again to the account that takes the rest, refused there too, then three people pressed "pay again" at once: one new payment, and in the end 50,000 paid. The unique key of the database is looser now, so the limit was tried by hand: one rupee more for the same salary is refused by the rule on the net. Payments of one salary are made one after the other (the database holds the salary while a payment is added, read). |
| R-3799 | Repaired | Run: the person without an account is named, the corrected one is paid, the page offers it. |
| R-3800 | Repaired | Read: the approver's text has no number. |
| R-3801 | Repaired | Run: a colleague with the reach "own" or "team" does not count and the maker may confirm alone; one who reaches the company counts. It is the same rule the access engine uses for "every record of the company" (read). |
| R-3802 | Repaired | Run: all six faults that went unnoticed are noticed now, and so are six new ones put into the repairs. |
| R-3803 | Repaired | Run: check, cancel and download at the same moment, twelve rounds, no internal error, always one outcome. |
| R-3804 | Repaired | Run: the test holds the comparison and sees the other wait; without the lock it fails. |

## New, Low

- **N1, run (page test): the batch page of a test copy crashes** when the bank's reply of that batch was loaded alone. Making a copy replaces the word `reply` in the kept entry by "[masked]"; the page then takes the entry for a confirmation, looks for its value date and stops. Only UAT and sandbox copies, no real data. Repair: tell the two kinds apart by whether there is a value date, or let the masking keep `source`.
- **N2, run (layout read alone): a sign between two fields counts for its whole line.** In a layout such as `title,bank-account` the hyphen counts too, so a name with a hyphen ("Al-Rashid") is refused as not fitting, although only the comma divides there. Nothing wrong is sent, and the layout can go round it with `| csv`. Repair: outside the usual signs, ask it only of the fields next to the sign.

## Run in the re-check

Solution build (0 errors). Unit 2,994, architecture 102; payments, payment runs and comparison 42; payment and comparison pages 52; customer isolation for the payment and comparison addresses 26: all passed. Frozen migrations and text gate: fine. Not run: the browser files, the year simulation (the builder reports 98 passed), the upgrade rehearsal with two packages (still open, R-3631) and the full integration suite. No CI has run on this head: it has to be green before the merge.
