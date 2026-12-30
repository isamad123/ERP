# G23 Payments, bank files and the comparison with the old system (CR-251, Release 1)
Status: **APPROVED** (standing ruling CR-083; part G23 of `docs/slices/release-1-gaps-parts.md`, lines B91 to B95). Register numbers R-3630 to R-3639.
Release: 1.        Class: **B** (what counts as paid, and who may say so). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: FR-HRM-PAY-23, FR-HRM-PAY-25, FR-HRM-PAY-35, FR-XM-05, FR-XM-06, FR-XM-32.
Builds on: S1.40a (payment batches, bank files, the bank's reply), S1.62a (the comparison), G2 (choosing the company's bank account).

## Goal (plain language)
1. The example bank file works for people who have only an IBAN (**B91**).
2. One refused bank payment no longer stops the cash and cheque lists of the same run (**B92**).
3. A refused payment is not sent to the same account again without somebody saying why, and a new payment list made by mistake can be cancelled (**B93**).
4. Payments the bank has made can be marked as paid without a file from the bank, by a second person where there is one (**B94**).
5. The comparison with the old payroll counts an accepted difference as accepted, and the sign-off is not asked for while differences are unexplained (**B95**).

## What was found
- A layout requires of every line each account field it prints. The example prints the IBAN and the account number, so it asks for both. The rule is right for a bank that wants both; the layout has no way to say "one of the two".
- `migrate` never touches a shipped document layout that exists, so a repaired example alone would reach new customers only.
- The check "the lines add up to the run" leaves failed lines out, although their amount is still owed.
- The list of failed payments calls an account "corrected" when its row has ended, not when the account is another one; and paying again never looks.

## Build
### Server
1. **B91, one of the two** (R-3630): two more fields for a bank file layout, `line.iban_if_any` and `line.account_number_if_any`: printed when there is one, empty otherwise. A line passes when the layout prints at least one account it has; an IBAN that is printed is always checked. `iban` and `account_number` stay as strict as they are. The example uses the new fields; its columns do not change. No bank's own layout is made (R-177).
2. (Since the joining with G9 the general rule R-3308 does this, without `replaces`.) **The repaired example reaches earlier customers** (R-3631): an entry of `templates.json` may name the checksums of its earlier shipped texts (`replaces`). Where the version in use is such a text and nobody changed it, the set-up adds the present text as the next version. A template a customer changed, switched off or made is not touched.
3. **B92, what is still owed** (R-3632): one rule, `PaymentsOwed.Waiting`: a failed line not yet paid again, or a line of a cancelled repayment not yet paid again, whose result is not reversed and is not paid by other lines already. The run's total counts these lines; the list of failed payments, the coverage, the workspace and "pay again" use the same rule.
4. **B93, the same account** (R-3633): paying again compares the account the bank refused with the one in force (way of paying, bank, IBAN, account number, account title; a corrected title counts, banks refuse those too). The same account is refused (`errors.hrm.payment.same_account`, with the lines) unless the request gives a reason, which is kept as an override in the security log, or asks to pay only the corrected ones (`onlyCorrected`). The list says "corrected", "still the same" or "no account in force" by the same comparison.
5. **B93, cancelling a repayment** (R-3634): a repayment batch is cancelled on its own while nothing of it has left (no file, no decided line), with a reason. The refused line stays as it is (a line that was replaced never changes); what is owed is then paid again from the cancelled batch. No rule of the database is changed.
6. **B94, paid without a file of the bank** (R-3635): `POST /api/hrm/payment-batches/{id}/confirm` {valueDate, reference, reason, exceptLineNos?}, right `hrm.pay.payment_status.import` (the shipped payroll officer and manager hold it). Marks the waiting lines of a bank or wallet batch paid, except the line numbers the bank did not confirm.
   - Only after the bank file was downloaded: the file is what was sent, and a batch without one could still be sent afterwards.
   - Value date, reference and reason are required; the date lies between the day of the download and today.
   - **Second person** (R-3636, recommendation): whoever made the batch is refused (`errors.hrm.payment.confirmed_by_maker`) while another active person holds the right for the company. Where nobody else does, they may; it is then marked as done alone and stands as an override in the security log (FR-XM-32).
   - Who, when, date, reference, reason and number of lines are kept with the batch (`confirmations`, added to, never changed), in the change log and in the security log.
   - A line confirmed as paid is paid for good, like any other. A refusal is still read from a file only: it leads to a second payment.
7. **B95, the comparison** (R-3637): the report's head gets `accepted` (employees whose only differences outside the tolerance were accepted), `acceptedRows` and `acceptedNetDifference` (salary class). The share matching is matching plus within tolerance, without the accepted.
8. **B95, the sign-off** (R-3638): the request is refused while differences are unexplained (`errors.hrm.parallel.unexplained`, with the number), and so is the approval, should one have come back since. The request shows the number accepted. A comparison signed off earlier keeps its stored summary.

### Pages (English and Urdu)
9. Batch page: cancel a repayment; "Paid without a bank file" (for the maker: "somebody else must do this"); what was confirmed, by whom and why; pay again with the two answers to "still the same account".
10. Failed payments: the three words for the account.
11. Comparison: the accepted figures; the refusal in words with the number.

## Data design addendum (D-35)
`hrm.payment_batches.confirmations` (json, optional; a list of {at, by, valueDate, reference, reason, lines, alone}). Expand only. Database rule `hrm.tg_payment_batches_confirmed`: entries are only added, are complete, and one by the maker of the batch says that it was done alone (`ck_payment_batch_confirmations`). Free text in it is masked in test copies.

## Rules
- A paid line is never changed; a payment again is a new line. The rules of the database on payment lines stay as they are.
- The refusal of the same account names line numbers and employee numbers, never an account.
- No size allowance is raised; the start page does not grow (R-1820, R-3568).

## Acceptance
- Shipped example layout: people with only an IBAN, only an account number, and both, in one file; a person with neither stops it.
- With one refused bank payment waiting, the cash and cheque lists of the run are checked and paid; the run is paid only when the refused one is paid too.
- The same account again: refused, then with a reason, or only the corrected ones. A cancelled repayment is paid again once, never twice.
- Two payroll people: the maker is refused, the other one confirms, the run is paid and its period can be closed. One payroll person alone: it works and stands in the security log.
- The comparison of the gap list (one accepted difference of 9,900.60) says one accepted, and not 100 percent. The sign-off waits for the last unexplained difference.

## After the review (R-3795 to R-3804)
- Review points R-3795 and R-3796 are repaired.
- A layout may print the company's own account beside "one of the two" (R-3797).
- A refused part of a split salary goes to the account that takes the rest once its own was closed (R-3798): the unique key of `hrm.payment_lines` counts a payment made again apart (`uniques_replaced_in`, the same unmerged migration).
- Somebody without an account is named and does not hold up the corrected ones (R-3799); the approver's text has no number (R-3800); a second person must reach the whole company (R-3801); six cases more are tested (R-3802); two locks (R-3803, R-3804).
- A layout may write a value as one field of a comma separated file: `{{ line.account_title | csv }}`; the shipped example does.

## Not in this part
Marking a refusal without a file; a proof file with a confirmation (the reference names it); the payment of released held salaries (S1.62b); warnings on the employees' accounts (G4).
