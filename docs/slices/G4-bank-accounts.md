# G4 Bank accounts of employees (CR-250, Release 1)
Status: **APPROVED** (standing ruling CR-083; part G4 of `docs/slices/release-1-gaps-parts.md`, lines B5, B6 and B59). Register numbers R-3620 to R-3629.
Release: 1.        Class: **B** (where a person's pay goes, and who may change it). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: FR-HRM-EMP-06, FR-HRM-EMP-18, FR-HRM-MOB-61, FR-HRM-MOB-62, FR-HRM-SSP-01, FR-HRM-SSP-09, FR-HRM-ONB-02, FR-HRM-ONB-10, FR-HRM-MSEC-09, FR-KRN-IAM-14, FR-XM-32, GHR-02.
Builds on: S1.20d (the payment accounts and their second person), S1.21a (HR's page), S1.68c and S1.100 (one's own accounts on the phone and the web), S1.73b (the checklist item "Give your bank details").

## Goal (plain language)
1. HR splits a salary over two accounts by percentage or by amount, and replaces an account in one step (**B6**).
2. When an account already belongs to somebody else, HR sees it and says "different people" or "send it for review" (**B5**).
3. An employee asks for a change of their own account, on the web and on the phone. It always waits for a second person (**B59**).

## What was found
- The server splits, warns about the same account and holds a change since S1.20d. HR's page sends "everything" for each account, never the answer to the warning, and offers a mobile wallet without its provider, which the server refuses.
- Replacing an account needs two approvals one after the other today: end the old one, then add the new one.
- A held change has no way to be taken back by who asked, and nobody is told that one waits, was decided or ran out after 7 days. For an employee that is not enough: they do not see the approvals page.

## Build
### Server
1. **One's own request** (R-3620): `POST /api/hrm/me/bank-accounts/requests` {changes, reason, employmentId}, permission `hrm.change_requests.create` (the role Employee holds it). It takes the same path, checks and rules as HR's change and is a held change of a kind of its own, `hrm.employee_bank_accounts.own_request`: **held whatever `hrm.bank_accounts.requires_approval` says**, decided by a holder of `hrm.employee_bank_accounts.approve` whose scope covers the person, never by the person. The employment comes from the sign-in.
2. **What a person may ask** (R-3622): add an account, change one, stop one; from today or later; never remove one; after the change there is still an account with no last day. One request waits at a time. `POST .../requests/{id}/withdraw` takes it back.
3. **The same account at somebody else** (R-3621): the person asking is told nothing. The approver sees who else has it and that the person was not told; approving opens the review case.
4. **Kernel, additive**: `IHeldChanges.LatestAsync` (the last request of a kind about a record) and `WithdrawAsync` (only by who asked, only while it waits), the status `withdrawn` of `iam.maker_checker_requests`, the event `iam.maker_checker_withdrawn`, and `action`, `requested_by` in the events of a request, so that notices can be made from them.
5. **Notices** (R-3624): HR administrators that a request waits; the person that one was made in their name (so that a stranger in their account does not stay unseen), that it was approved, refused, or ran out. No number and no amount in any of them.
6. **Reads**: one's own list names the split, what starts later, the first day a change may have, whether asking is open and the last request (its new number as the last four characters only). HR's list names the first day, the seconds a full number stays and the employee's own waiting request.
7. **Setting** `hrm.ssp.bank_account_requests` (company, default on; R-3623): off, the page says to ask HR or payroll, as today. Whether a request waits is not a setting.
8. **Checklist** (R-3625): "Give your bank details" counts as done when an account is there or the person's own request waits, as a document counts once it is handed in.
9. **Phone**: the request asks for the password like the reveal (`hrm.bank_account.reveal`, R-3627).

### Pages (English and Urdu)
10. **HR's bank page** (R-3626): add and change with "what goes to this account" (the rest, a percentage, a fixed amount) and the order; when the rest already goes to another account the same dialog asks what happens to that one (it stops that day, or gets a percentage or amount) and sends both as one change. Mobile wallets ask for the provider.
11. **The same account** (B5): the people found, "They are different people" (with the right to decide it) and "Send for review".
12. **My profile**: ask, see what waits, take it back, read why it was refused. The phone's bank tab does the same.
13. **Approvals**: both kinds have a title of their own.
14. **Full numbers** (R-3628): typed or shown, they live in the state of the open form or row only; no query, mutation, draft, title or address.

## Data design addendum (D-35)
`iam.maker_checker_requests.status` gets `withdrawn` (expand only). No new table or column.

## Rules
- Nobody decides a change of their own account (FR-XM-32), whoever asked for it.
- The approver sees the last four characters only (R-233), as before.
- No size allowance is raised by the builder (R-1820, R-3568); the phone's profile feature got the larger one the product owner approved on 2026-12-29 (R-3629).
- After the review (R-3710 to R-3717): one's own request is described in one's own words only; it ends with the sign-in it came from; it starts on the day of the approval when that is later; an account a payment was made with is never written over; late pay goes to the account of its payment date, and the pages say so.

## Acceptance
- With the shipped roles: HR gives 30 percent to a second account; replaces the first one; both wait for a second HR administrator and pay as asked.
- A married couple shares one account: HR says "different people", or sends it for review.
- An employee asks on the web and on the phone, with approval switched off for HR too: nothing changes until HR approves; the employee can never approve it, and reads the answer.
- A new employee does the checklist item from the page it leads to.
- No page, cache, log, notice or answer holds a full number except the reveal.

## Not in this part
Accounts from a file (B9, part G5). A bank proof with the request, alerts on the phone (G12).
