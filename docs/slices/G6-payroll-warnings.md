# G6 Payroll says when something is missing
Status: **APPROVED**: the product owner ruled that all gaps of groups A and B are built in Release 1 (R-3260); the coordinator gave this part out on 2026-12-28. The recommendations below stand as rulings (CR-083). Change request CR-233, numbers R-3280 to R-3289.
Release: 1.        Class: **B** (pay).        Model: **Opus, high effort**; the coordinator starts a fresh review before the merge.
Requirements: FR-HRM-PAY-01, -02, -04, -05, -07, -11, -26, -29, -38; FR-HRM-ATT-17; FR-HRM-LVE-01; FR-HRM-CPL-03; FR-XM-26, FR-XM-29, FR-XM-32.
Lines of `docs/release/release-1-gaps.md`: step 1 A7, A8, A9, B27; step 2 B30, B37, B29, B28, B31, B26, B23, B43; added on 2026-12-28 (R-3412, R-3413): A16, B120. Register row closed by this part: R-3257 (the division of a month stays open).
Builds on: S1.35a and b (engine), S1.38a and b (flags, lock), S1.36, S1.37, S1.54b, S1.87 (R-2547), S1.31 (attendance lock), S1.43 (settlement), S1.67a (field tasks), S1.75c (risk page).

## Goal (plain language)
Payroll never goes wrong in silence. Where a set-up is missing or cannot be right, the run names the people and the reason in plain words before anybody approves it. Nothing here works out or changes an amount.

## Rules for every new flag (R-3280)
- A new flag is a **warning**: it stops nothing, may be accepted with a reason by whoever may accept warnings today, and the acceptance is on the exception report. The one exception is A8, which **stops** the run (R-3283).
- The reason is stored with the person's flags, and where a name helps (which pay part), it is kept beside the flag; an acceptance covers exactly the parts it was given for, as with the locked months of S1.87.
- It is worked out from the result's own frozen data, so a check never sees something else than the calculation did.
- Flags stored by an earlier version keep their meaning. No old flag is renamed or removed. A run already approved is not sent back by a new warning; the lock looks only at flags that stop.
- Off-cycle runs are asked only what concerns them (said per flag). An early salary run is not asked: the regular run of the month is.

## Build, step 1
| Line | What the run says | It stays silent when |
| --- | --- | --- |
| **A7** (R-3281) | Five warnings, one per kind of quantity: approved overtime is not paid; a lateness deduction is not taken; unpaid leave is not deducted; unpaid absence is not deducted; leave paid out is not paid. Raised when the person has such hours or days in the month and **no earning, reimbursement or deduction of the salary reads them**, directly or through another pay part. Unpaid leave in days counts as read as soon as one pay part follows the days employed or paid. | the quantity is zero; a pay part reads it, even when the amount comes out as zero; the run pays only its own inputs. Absent days alone are never named (R-175: they stay paid). Corrections carried over from a locked month are named only for overtime and only when the salary reads no overtime at all; otherwise the difference comes by itself (S1.39a). |
| **A7** | Where unpaid absence is deducted by no pay part, the approval "deduction to approve" is **replaced** by this warning: nothing is deducted, so there is nothing to approve. | a pay part reads it: then the approval is asked for as before. |
| **A9** (R-3282) | "No income tax in the salary": a tax rule applies to the person, and the salary holds no income tax part that payroll works out. | no tax rule applies to the person (a company or a person without income tax). |
| **A9** | "Not counted for tax, and nobody said so": the month pays an earning for which the person's tax rule knows no word. The pay part is named. | the part carries a word of the rule (added, taken off or left out); or it says **no** to one of them on purpose; the line is a reimbursement, a contribution or arrears of a part already named; no rule applies. |
| **A8** (R-3283) | **Stops the run:** "A monthly contribution amount cannot be used in this pay group". The pay group is not paid monthly and a contribution was worked out from an amount table (as its base or its ceiling). The minimum wage check says "could not be checked" in such a group instead of comparing a month with a week. | the pay group is monthly; the scheme has neither a table base nor a ceiling; the person is not registered or exempt (nothing is contributed). |
| **B27** (R-3284) | People who are employed and in no pay group, on the run's flags page, in the check list before the run, and as rows of the headcount report. Named once: accepted with a reason in a locked run, the person is not named again until they have been in a pay group. | everybody employed in the company is in a pay group on some day of the period, or was accepted before. |

Also in step 1: the page of a pay part offers the words of the company's tax rule and contribution schemes as choices, with "does not count for tax, on purpose", and says when a typed word is in none of them. The server refuses a **new** version marked income tax or contribution without "worked out by law" (recommendation of R-415 (2)): it would be an ordinary amount that looks like tax.

## Build, step 2
| Line | What is built | It stays silent when |
| --- | --- | --- |
| **B30** (R-3285) | Warning "Days without a salary": the salary covers only a part of the days the person was employed in the run's pay group. | every such day has a salary. With no salary at all the person is "not calculated", as today. |
| **B37** (R-3285) | Warning "The salary structure is not meant for this person": the structure names grades or kinds of employee and the person has another one on the last day. | the structure has no rule or the rule "individual"; the person fits. |
| **B120** (R-3285) | Warning "Unpaid leave taken twice": a deduction took an amount for days (or hours) of unpaid leave off a pay part that already got smaller with them. | the person had no such leave; the deduction stands for a part that is paid in full; it took nothing. A deduction that names no pay part is only named when every earning already got smaller. |
| **A16** (R-3287) | The check list opens again: "Not set up" has its words, an optional line says that it holds nothing up, and a word the page does not know is shown as it is. A test compares the words of the server with the texts of the page, and the browser test opens the list with the real answer. | |
| **B29** (R-3286) | Closing the attendance of a month counts a third number: requests of the month that still wait for a decision (overtime, corrections, duty, leave and its cancellation). It is asked and accepted like the two numbers of today, on the calculation of a run and on the page of attendance periods. | nothing waits. |
| **B28** (R-3287) | The check "expense claims are approved" exists: it names people of the pay group whose claim, sent up to the period's last day, waits for a decision. | no such claim. |
| **B43** (R-3287) | The risk page says "This check is not set up" and "Not checked yet" instead of "Nothing found". | the check is on and the latest run was validated. |
| **B31** (R-3288) | The settlement page reminds of the leaver's provident fund balance until it is paid out. A reminder, not an open item: the fund pays by its own rules. | no account or no balance. |
| **B26** (R-3288) | Open field tasks of the leaver are open items of the clearance and hold up the settlement; they go away when somebody else has the task or it is closed. | the person works on no open task, or somebody else works on it too. |
| **B23** (R-3289) | The two pay switches of a kind of leave are fixed once the leave was used (a ledger entry or a request that was sent), like its counting and unit; a content pack is held to the same. A new kind of leave is made instead. | the kind was never used. |

## After the review (`docs/reviews/G6-review.md`, R-3490 to R-3498)
| No | What changed |
| --- | --- |
| M1 (R-3490) | The tax policy is asked for every person whose frozen data holds no tax, whatever the others in the run hold. |
| M2 (R-3491), L2 (R-3495) | Unpaid leave and unpaid absence count as read when a part names them, **or when the largest earning of the month follows the days or hours** (for absence: worked, not paid). A part worked out by law, one that pays nothing and a small allowance silence nothing any more. The approval of a deduction is asked for only where a part deducts the absent days. Overtime in a salary by the hour is named only when the approved overtime carries an extra rate. |
| M5 (R-3495a), found by the re-check | "Largest earning" means the largest **standing** earning: what a part gives in a whole month worked in full, asked of the calculation engine without amounts entered for the month, overtime or days away. A salary with no standing earning (piece work only) gets no warning about leave or absence. |
| M3 (R-3492) | "Validated" comes from the stage log of the run, not from marks on employees; an excluded person's old marks are not counted. |
| M4 (R-3493) | New warning "Some days of the month are in no pay group" on the person's row, and the check list names them before the run. Days in another pay group are no gap. It says nothing for an early salary run. |
| L1 (R-3494) | A lateness penalty with a waiver under way counts as a waiting request, and a month closed before says what still waits instead of zero. |
| L3 (R-3496) | An accepted person is asked about again when they were in a pay group until after the accepted month: the end of the time in the group is compared, not its start. |
| L4 (R-3497) | Tests for the four breakages nobody noticed. |
| L5 (R-3498) | The risk page names the companies where the minimum wage check is off while others have it on. |

## Rulings
- **R-3283 A8: stop, not warn.** Recommended because the amount would be wrong for everybody in the group in every period, and a warning may be accepted. It is a flag that stops (never accepted), not a failure of the calculation: no figure changes, a run worked out by an earlier version and not locked yet is caught too, and a locked run stays as it is. **Every** scheme with an amount table is stopped, a provident fund too: the amounts of these tables are per month and the program cannot know better. The way on is a monthly pay group, a scheme without an amount, or the rule of the payroll and tax professional (open point of R-3257).
- Schemes that go by rate only, income tax (worked out for the year over the periods of the pay group) and shares of gross pay are right in every frequency and are not touched.

## Acceptance
Each line has a test that fails without the repair and names its requirement: raised, silent, accepted, and for step 1 every column "It stays silent when". The year simulation passes with its figures unchanged and gets a story: its manager, who is in no pay group, is named in the first run, accepted once and never named again, and none of the new warnings appears in fourteen months of a set-up that is right. English and Urdu. No page size allowance is raised.

## Not in this slice
How a month is divided (professional). Working out what a person in no pay group should get. A repair of old pay parts: the warning names them, a new version corrects them.
