# G31 The vendor's console works on an installed system
Status: **APPROVED** (CR-083; the recommendations below stand). Change request CR-244, register numbers R-3500 to R-3509.
Release: 1.        Class: **B** (licences, who may approve what, people's names in test copies).        Model: **Opus, high effort**; a fresh Opus review before the merge.
Requirements: FR-ADM-PLT-03, FR-ADM-PLT-10, FR-ADM-PLT-11, FR-KRN-TEN-05, FR-KRN-TEN-09, FR-KRN-ENT-10, FR-KRN-INT-08.
Lines of the gap list: A34, A35, A36, A37, A38 (`docs/release/release-1-gaps.md`, R-3467 to R-3471).
Builds on: S1.17a and S1.17b (console, requests), S1.63b (test copies, masking), S1.74a2 (licence number), S1.53b (installer), R-578 (the worker's narrow login in the tests).

## Goal (plain language)
On a system set up with the installer, the vendor's people can do in the console what the console offers: ask for a licence change and finish it, suspend and resume a customer, approve each
other's requests from the first day, and make a test copy of a customer as often as they need one.

## Build
1. **The tests use the logins of the installation (first, so that A34 fails before its repair).** `TenancyFixture` makes two logins as `install.sh` does: one member of `cp_api`, one member of
   `cp_console`, nothing else. Every API host the fixture starts uses them (`ConnectionStrings:ControlPlane`, `ConnectionStrings:ControlPlaneConsole`), as `JobRig` does with `cp_worker`. A test's own
   set-up by SQL keeps the owner login. Every further fault this shows is repaired in the same part.
2. **A34** Asking for a suspension, a resume or a licence change holds a lock per customer that needs no right to change customers: an advisory lock of the transaction, in one place, used by every
   question "is there an open request of this kind". `cp_api` gets **no** right on `cp.tenants` beyond reading. Every other `for update` of the console, the fleet and the environments is checked
   against the login it runs on.
3. **A35** The licence number is put into the payload when the change is asked for; it is approved and signed as it stands. The comparison stays byte for byte over everything.
4. **A36** (R-3471) `migrate` takes a second platform administrator (`ERP_PLATFORM_ADMIN2_EMAIL`, `ERP_PLATFORM_ADMIN2_NAME`) and makes both; two equal addresses are refused. `platform admin-link`
   prints a link for an administrator who was made this way and never signed in, also when the first one can already sign in, so the second needs no "recovery". The installer asks for two different people. The
   rule of the second person is untouched.
5. **A37** The key "one database name per server" counts only databases that are not retired (new migration of the control plane; the merged files stay as they are). A copy whose making was cut off (the host stopped) is
   cleaned up by "Retire" or by the next request for the same copy; while it is really being made nobody can remove it. The page tells the reason of a refusal in words.
6. **A38** The search for real values after the masking stays as strict as it is, with one exception that is data and reviewed: a masking profile may name columns that hold **nobody's data** (names of banks,
   companies, places, holidays, lists and texts the product ships). In such a column one word of a person's name is no finding; there the search looks for two neighbouring words of a name instead. In a column marked as a
   **business name** (a company, a bank, a street) not even two words are a finding, because such names are often made of people's names. E-mail addresses, phone numbers and numbers of people are searched for
   everywhere, as before. A column nobody has decided about refuses the copy as before. The console names the tables and columns that stopped a copy, never a word.
7. **The install test** asks for a licence change (sign with the shipped command, apply), suspends and resumes a customer, and makes, removes and makes again a test copy, all on the installed system.
8. **Last, and small:** the installer's questions for the second administrator (`build/release/install.sh`), built on what the open pull request #502 has.

## Rules
- Texts in English and Urdu. The size allowance of the console is measured and named in the report (R-3366, R-1820).
- Nothing about an access fault that is still open goes into the repository (R-2640).

## Acceptance
- Every console, fleet and environment test runs with the two narrow logins and is green; `cp_api` cannot change `cp.tenants` (test).
- Two people asking for the same thing about one customer at the same moment: one request.
- A whole licence change with the shipped `entitlement sign`: ask, second person approves, sign, apply; a file that differs in any point, the number included, is refused.
- After an installation with two administrators each opens their own link; one asks for a licensing person, the other approves.
- A copy is made, retired and made again; made after a failed one; made after one that was cut off.
- A person named Habib and Habib Bank: the copy is made. The same name in a column nobody decided about, or a whole name in a list: refused, and the page names table and column.

## Not in this part
Lines B149 to B152 and the other lines of G17; a way round the second person (there is none, R-3471).
