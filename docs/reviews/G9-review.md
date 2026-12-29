# Review of G9: letters and papers (pull request #509)

Fresh review, class B, high effort. Reviewed head `4b6c8cbecc16dab0ce9b3791cd2f826847c8f931` against `origin/main` `6d8228df`: only what G9 adds (`3ba883bb`, `d3cb0f53`, `4b6c8cbe`), not the gap list of #503 and not the shards of R-3207 that the branch also carries. Numbers R-3519 to R-3527.
Measured against `docs/slices/G9-letters.md`, R-3300 to R-3309, lines A13, B44, B45, B82, FR-HRM-DOC-01, -04, -05, -07, -08, FR-XM-05, FR-XM-32, FR-HRM-PRV-09.
**Run** means reproduced with throwaway tests on the real API host, Chromium's PDF and PostgreSQL 16, with the shipped roles or a role for one company of two. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository.

**The latest verdict is at the end of this page: MERGE `05a81a0035d349ea734a5b7fe4d6778b8e318dc4`.**

**Verdict of the first round (`4b6c8cbe`): DO NOT MERGE YET.** High 1, Medium 6, Low 2. R-3519 to R-3524 are to be repaired first; R-3525 is older than this part, but this part gives it more weight.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3519** | High, run | `SalaryLetterRules.Of` | **A letter can state a gross salary that is too low, and allowances the person does not get.** A fixed part without an amount (an optional allowance of the structure that this person was not given) counts as "not known", while payroll counts it as nothing. Two results. (a) A part that is a percentage of it and of others is left out of the gross. Example: basic pay 100,000, car allowance not given, house rent 45 % of both. Payroll's own engine: complete, gross **145,000**. The certificate: "The gross salary agreed ... is PKR **100,000.00** per month". (b) The letter goes on: "In addition, worked out for each pay period: **Car allowance, House rent**." The car allowance does not exist for this person. (b) needs no percentage: every structure with an optional allowance shows it. All letters with a salary use the same rule. | Follow the engine: a fixed part or a percentage without a value, and a base that is not there, is zero and is not named. "Not known" stays for parts that are really worked out each period (hours, days, formulas, tables) and for percentages of them. A test that compares the letter with `PayEngine` for the same arrangement, an optional part without an amount included. |
| **R-3520** | Medium, run | `SalaryLetterFields.ValuesAsync`, the raise | **The increment letter can state a wrong "old" salary.** The salary before the raise is worked out on the day the earlier arrangement began, not on the day before the raise. When the structure changed in between, the figure is out of date. Example: basic pay 100,000, house rent 45 %, raised to 60 % for everybody a month before the raise. The letter: "changes from PKR **145,000.00** to PKR 192,000.00". On the day before the raise it was **160,000**. The difference (`salary.raise_by`) is wrong with it. | Work the old salary out on the day before the new arrangement starts. A test with a change of the structure between the two arrangements. |
| **R-3521** | Medium, run | `baseline-roles.json`; the text `salary_changed` | **Nobody with a shipped role can cancel a letter that states the salary.** Payroll may make, change and issue letters but not cancel them (403); HR may cancel but does not see such a letter (404), as intended. Tried: HR administrator, payroll manager, payroll officer, tenant administrator, each with a draft and an issued certificate. So a wrong certificate that was issued can never be made void, although correction is "cancel and issue again" (FR-XM-05), and the message "Cancel the draft and make the letter again" asks for something nobody can do. Before G9 only the settlement's letters were in this position. | Give payroll manager and payroll officer `hrm.employee_letters.cancel` (`migrate` brings it to untouched roles), or, if they are not to cancel letters without a salary, a right of its own for these letters. A test with the shipped roles: stale draft, approved letter, issued letter with a new one in its place. |
| **R-3522** | Medium, run | `LetterService.UnfinishedAsync` | **With a company's own letter text two promises do not hold.** (a) A certificate that must always state the salary (R-3301) is issued without one when the company's text has no salary field; issued here: "Certificate of ..., see the attached statement." This is what a customer has after the upgrade who once changed the shipped text: `migrate` names it, nothing stops the letter. For own words the same case is refused. (b) A text that reaches the salary by another name (`{{ s = salary }}{{ s.gross }}` or `{{ with salary }}`) prints it, but the check for a changed salary (R-3305) finds no field and lets it pass: a certificate with 145,000 was issued after the salary had become 174,000. | (a) Refuse a `required` letter whose text prints no figure of the salary, in the words of `text_not_printed`, when it is made. (b) When the letter states a salary and no field is found by name, compare all of them, as `TemplateService.Used` already does for the right. |
| **R-3523** | Medium, run | | Details with the coordinator (R-2640). | |
| **R-3524** | Medium, run | | Details with the coordinator (R-2640). | |
| **R-3525** | Medium, run; older than G9 | | Details with the coordinator (R-2640). | |
| **R-3526** | Low, four small points, two run and two read | | Details with the coordinator (R-2640). | |
| **R-3527** | Low, read | `companySetup.{en,ur}.json`, `co.rule.*` | **The page does not say from when the time counts.** A rule counts from the day a file was stored, also while the person still works here. "Destroy `national_id` after 60 months" therefore destroys the identity cards of present employees five years after they handed them in, and the entry in their folder still says "verified". Until G9 no rule reached these papers, so nobody had to know. | One sentence at "Keep for this many months": counted from the day the file was stored, also for people who still work here. |

## What was tried and holds

- **Who sees a letter with a salary.** Payroll for one company of two and HR for all: for a person of the other company the certificate is refused, the offer is made without the amount, and the finished letter is "not found" as a letter, preview, file, stored document, in the list, for sending and for cancelling.
  The shipped HR administrator and a payroll role with the salary masked: the builder's tests pass here and do fail when the check is taken out (below).
- **Titles, notices, events, change history, file name:** no amount in any of them. The history shows number, state and dates. The file is kept as sensitive. The preview by payroll and by the employee, and the making of the PDF, are each in the access log.
- **Approval.** Payroll decides a letter with a salary. Neither the person who sent it nor the person it is about can approve it, also when that person is a payroll manager.
- **Issued letters** keep their stored file as the preview, whatever the text of the type says later. After the issue nothing can be added to the letter's files.
- **Own words** are escaped in the page and in the PDF: `<script>`, `<img onerror>`, `&amp;`, `{{ salary.gross }}` and `{{ include 'x' }}` are printed as typed and do nothing. A text that looks like a date stays a text; 800 lines print.
- **Pay in another currency** stands as agreed; a raise across two currencies has no difference.
- **Keeping of papers.** Legal hold wins; an older rule only lists the file; saving the rule again makes it apply. Removed papers get their type as well and wait in the same way.
- **Upgrade.** Untouched texts get a next version, the earlier one stays; a changed one, one with the customer's draft and a retired one are left alone. A choice the customer changed is only named.
- **Migration:** one optional column, nothing else. The column holds no personal value and needs no masking rule; the letter's values keep theirs (`json`), and the table is in the category of employment records as before.
- **The data protection document** agrees in both languages with what punches, field tasks and trails do.

## Would the tests notice?

**Yes, for the rules that were built.** In a copy of the source the rules were broken on purpose, and the tests of letters and papers were run (47): 8 failed, each for its own reason. Taken out were: the field rules of the salary (2 tests failed), the check for a changed salary, the stored file as preview, the check of the approver, the notice to payroll, the type of a paper's file, and "an older rule only lists" (1 each).

**No, for the findings above.** No test has an optional part without an amount, a structure that changes between two salaries, a shipped role that cancels, or a company text without the salary. The test salary is always basic pay with an amount, 45 % of it, and overtime with a rate.

## Run here

- Solution build: 0 warnings. Unit 2,888, architecture 99, web 2,296: all passed. Types, lint, texts in both languages (0 failures), production build with its size limits: passed.
- Server: letters 27, papers of employees 20, settlements 15: all passed. The copy of all data: the three cases of G9 passed. The complete suites for documents and for the copy of all data were still running when this was written: 28 of 48 and 26 of about 32 passed, none failed.
- Tenant isolation for the letter and document addresses: 59 passed. Browser: `letters.spec.ts` passed.
- **Size:** `people-organisation` measures 189.9 of 190 KB here too; no allowance was raised. The repairs of R-3519 to R-3522 are on the server; R-3527 changes a text of another part (company set-up).

CI was not waited for. Not run here: the full server and isolation suites and the upgrade rehearsal (manual workflow `release`), which should run once on the repaired head because `migrate` now changes shipped texts.

# Re-check of `0b80e3c2efd6b79f01b1898d776a13fc331e99fd`

**VERDICT: DO NOT MERGE YET.** All nine findings of the first round are repaired. The repair of R-3521 opened one new medium fault (N1), and one of its tests makes an older letters test fail (N2). Both are small. Three low points may wait.

Reviewed: the repair `bd654b80` line by line, and its effect on the joined head. The other parts the branch carries (#501, #502, #505, #508, #511) are not judged here. The throwaway tests of the first round were run again, with new ones for the repaired rules.

## The findings of the first round

| No | State | How it was checked |
|---|---|---|
| **R-3519** | Repaired | Run. The certificate of the first round now says PKR 145,000.00, as payroll pays, and does not name the allowance the person does not get. The builder's test compares the letter with the payroll engine for nine kinds of part. See N3 for one paisa. |
| **R-3520** | Repaired | Run: "changes from PKR 160,000.00 to PKR 192,000.00". |
| **R-3521** | Repaired; see N1 | Run. The payroll manager cancels a draft and an issued certificate; the payroll officer and the tenant administrator cannot. HR sees a closed draft with nothing but "Cancel", can cancel it (also one an approver sent back), and can neither open, send nor replace it. |
| **R-3522** | Repaired; see N4 | Run, with six own texts: no salary, `s = salary`, `with salary`, `s["gross"]`, `salary[k]`, only the table of parts. No letter came out without the salary or with an old one. |
| **R-3523** | Repaired | Run. Details with the coordinator until the merge (R-2640). |
| **R-3524** | Repaired | Run. Details with the coordinator until the merge (R-2640). |
| **R-3525** | Repaired | Run. Details with the coordinator until the merge (R-2640). |
| **R-3526** | Repaired | Run. Details with the coordinator until the merge (R-2640). |
| **R-3527** | Repaired | Read, English and Urdu. |

**The point of the test writers, which letters the payroll officer and the payroll manager may open: right as built.** Tried with thirteen shipped kinds, each made by HR, by the payroll manager and by the payroll officer, and read by eight roles. Details with the coordinator until the merge.

## New

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **N1** | Medium, run | `LetterService.CancelAsync` with `SettlementService.Documents.cs`, `SettlementService.AcknowledgeAsync` | **A cancelled settlement letter leaves the leaver unable to accept their settlement, for good.** The payroll manager now has "Cancel" on letters with a salary, so also on the settlement statement and the full-and-final letter. Tried: statement issued, cancelled as a misprint with "make a new one", the new one issued. The settlement keeps pointing to the cancelled letter. The leaver's page shows the cancelled statement, not the new one, and still offers "accept"; accepting answers 404. "Make documents" answers 409, because the settlement believes it has them. No page leads out of it. Before this repair no shipped role could cancel such a letter. | When a letter made for a settlement is replaced, let the settlement take the new letter in the same step (its letter and its stored document); when it is cancelled without a new one, clear the pointer so that "Make documents" makes it again. Refuse the cancelling once the leaver has accepted. Or, smaller: refuse to cancel a settlement's letter on the page of letters and say why. A test through the acceptance either way. |
| **N2** | Low in itself, but it can turn CI red; run | `LetterTests.cs:190` | **An older test fails beside a new one.** `S124b_..._an_Urdu_confirmation_letter_...` counts the void numbers with this text and expects 1. Every company starts at `LTR-2026-00001`, and `R3521_..._a_payroll_manager_cancels_an_approved_letter_...` now voids the same number in its own company. The letters suite failed here in both runs (38 of 39 passed), and with only these two tests. The older test alone passes. Whether it happens depends on the order of the tests, which differs from machine to machine. The product is right. | Add the company to the count: `where number = $1 and company_id = $2`. |
| **N3** | Low, run | `SalaryLetterRules.Of` | **The total can differ by a paisa from the parts printed under it.** Basic pay 100,001.10 and two parts of 33.3333 %: the letter prints 33,333.67 twice and a gross of 166,668.43. The parts add up to 166,668.44, which is also what payroll pays, because it rounds each line before adding. | Round each part to the currency's decimals before adding. |
| **N4** | Low, one run and one read | `LetterRules.StatesSalary`, `PrintsSalary` | (a) Run: a company's own certificate that prints the table of parts but no total passes the new check and is then refused with "no salary is recorded", which is not true. (b) Read: the check also covers the two settlement letters. A company whose own full-and-final text names no amount ("all dues are settled") can no longer issue the settlement's documents after the upgrade. | (a) Let the amounts of the parts count as a stated salary in both rules. (b) Ask the check only of types that state the salary of payroll (`salary.*`), not of those that declare settlement fields. |
| **N5** | Low | | Details with the coordinator (R-2640). | |

## Would the tests notice?

Eight deliberate faults in the repaired rules, all in one build: seven were noticed (R-3520, R-3524, R-3525, three of R-3526 and the list of files due for review). Not noticed: letting HR replace a closed draft that they may only cancel. The test uses the certificate, which is refused for another reason too; an increment letter would show it.

## Run here

- Build of the solution: 0 warnings. Unit 2,942 and architecture 102 passed.
- Integration: letters 38 of 39 (N2), vault 20, privacy 13, settlements 15, access 200, workflow 84, documents 48, copy of all data 33, separations 22 passed.
- Tenant isolation: the addresses of letters, letter types and documents, 59 passed.
- Web: types and lint clean; of 2,317 tests 26 ran out of time or stumbled while the machine was overloaded; run again by themselves they all passed. Text gate 0 failures, 20 word warnings; scope ledger in order. Production build within its limits: `people-organisation` 190.4 of 215 KB, `shell-and-design-system` 80.9 of 81 KB.
- Browser: the scenarios of letters, company set-up and missing functions passed.
- `HrContractRegistrationTests.S193_GHR_06_...` fails on this head. The cause is commit `9e71fde8` of #501 (two registrations the test cannot read), not G9; it must be green before this branch merges. In the same way `PayGateTests` (one case) and `AuditCoverageTests` (one case, `hrm.task_recurrences`) fail because of #511.
- Not run: the complete suites, the year simulation, the upgrade rehearsal, CI (the last run on this head was cancelled).

# Second re-check: `05a81a0035d349ea734a5b7fe4d6778b8e318dc4`

**VERDICT: MERGE `05a81a0035d349ea734a5b7fe4d6778b8e318dc4`**, once the full CI run of the joined pull request is green. N1 to N5 are repaired, no new finding.

Reviewed: the repair `bc08e8ad` line by line, the two commits that join the shared branch (`b074ba64`, `d28948e5`, up to `4f1032ff`) where they touch letters, settlements, files, approvals and the copy of all data, and `05a81a00`. The other parts the branch carries are not judged here.

| No | State | How it was checked |
|---|---|---|
| **N1** | Repaired | Run. A settlement lets a cancelled letter go and takes the new one when it is issued; "Make documents" makes a missing one again; once the leaver has accepted, both letters stay (409 with its own text, and the database refuses it too). Three tries of my own: a settlement that was stuck before the upgrade (its letter cancelled, still named) recovers with "Make documents" and can be accepted; cancelling the statement, or the full-and-final letter, at the same moment as the leaver accepts: one of the two wins, never both. |
| **N2** | Repaired | Run: the letters suite passes, 42 of 42, with both tests in it. |
| **N3** | Repaired | Run. Each part is rounded as payroll rounds a line, with the currency's decimals and the pay group's way of rounding; the test compares with the payroll engine for three ways. |
| **N4** | Repaired | Run. The table of parts alone counts as the salary, and such a letter stays closed to HR. A full-and-final text without an amount is issued, and stays closed to whoever may not see a salary. |
| **N5** | Repaired | Run. Details with the coordinator until the merge (R-2640). |

**The migration** `V202612240510__hrm__functions_s1_43_r1.sql` only replaces the function of one rule. Compared with S1.43's rule it allows one thing more: a cancelled letter may be let go or replaced, with its stored document, until the leaver has accepted. The generator writes nothing new, and no merged migration was changed.

**The joining.** Drafting a letter now chooses the person by name or number. The list behind it asks the right to read employments, which HR and both payroll roles hold, and it also finds people who have left. The seven texts taken out are used nowhere. The faults of other parts that made three tests red on `0b80e3c2` are gone.

**Would the tests notice?** Five deliberate faults (acceptance not asked, parts not rounded, the text check for all types, HR replacing a closed draft, one for N5) make eleven tests fail; each fault is noticed. The gap of the last round, HR replacing a closed draft, is closed.

**Run here**

- Build 0 warnings; unit 2,984 and architecture 102 passed.
- Integration, all passed: letters 42, settlements 19, privacy 13, vault 20, API registration 18; phone gate, change history and masking 301; access 200, workflow 84, documents 48, copy of all data 34, separations 22.
- Tenant isolation: the addresses of letters, settlements and documents, 70 passed.
- Web: types, lint, text gate and scope ledger in order; 2,362 tests passed. Production build within its limits: `people-organisation` 192.3 of 215 KB, `administration` 283 of 283 KB, so the next text or page there needs room first.
- Browser: the scenarios of letters and of the missing functions passed.
- Not run: the complete suites, the year simulation, the upgrade rehearsal. CI on this head was left out on purpose.
