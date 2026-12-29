# G33 Reviews and dashboards that do not open or mislead (CR-246, Release 1)
Status: **APPROVED** (standing ruling CR-083; part G33 of `docs/slices/release-1-gaps-parts.md`, lines A39 to A42, B157, B158, B160 and B170). Register numbers R-3548 to R-3557.
Release: 1.        Class: **B** (who sees whose answers; pay totals). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: FR-HRM-PRF-02, FR-HRM-PRF-03, FR-HRM-PRF-04, FR-HRM-PRF-09, FR-HRM-RPT-01, FR-HRM-RPT-06, FR-HRM-WSP-33, FR-HRM-TFA-55.
Builds on: S1.48b (forms), S1.49a and b (goals, reviews), S1.51b (HR dashboard), S1.67b and c (task reports), S1.69c (executive dashboard), **G22** (real answers and the check of words: its branch is joined into this one, so that there is one such check).

## Goal (plain language)
A review can be filled in and read on every way to it. The manager and HR read the answers before the sign-off, not only after it. The HR dashboard opens whatever kinds of leave a company has. Senior management sees the pay of all pay groups, and is told what is not in it.

## Cause
1. **A39.** The shared part that shows a form asks for the texts of the forms pages and does not load them.
2. **A40.** The page shows nothing while the answer says `released: false`; the server sends manager and HR the answers with it.
3. **A41.** No text for leave counted in half days (repaired by G22, R-3442; here a test over every list of the data design).
4. **A42.** The newest finished regular payroll is looked up once for each company, not for each pay group.
5. **B157.** The peers are looked up in the list of employments the person may read: only the own one.
6. **B158.** The setting is 0 until the customer enters a number, and no page says what 0 means.
7. **B160.** The history sends the figure as an object, the page prints it as a number.
8. **B170.** The report needs a person and the page has no field for one.

## Build
1. **Forms texts** loaded where the part is; every other page is checked by the test of item 9.
2. **Results before the sign-off:** the page shows what the server's answer holds, with "Not signed off yet", also in the approval of the sign-off. The person reviewed gets nothing before the sign-off, as today. Peer and 360 answers stay combined, under the smallest number not shown, nobody named. The combined answers open by the rule of item 10.
3. **Pay totals:** the newest finished regular payroll of **every pay group**. Nobody is counted twice: whoever is in two of them (a move between pay groups) counts with the later one. A pay group that nobody belongs to any more counts only when its payroll belongs to the newest month. The page says which pay periods are added up and which pay groups have no finished payroll yet; a pay group with fewer people than the smallest group is counted, not named. The salary right is asked for every result added; the privacy pattern of S1.69c is unchanged.
4. **Different currencies are never added.** One figure for each currency, each under the privacy pattern by itself.
5. **Peers:** a person looks a colleague up in the staff directory; when the company has switched it off, the page says who names the peers instead. A manager looks peers up the same way; HR keeps the list of the company.
6. **Smallest number not set:** said when a round with peer or 360 reviews is set up and opened, and on the pages of the results instead of "at least 0". The number stays the customer's. A number of 1 is said as the 2 the server holds to (R-392).
7. **History of a goal:** the figure.
8. **Task report of one person:** a field for the person, only for who may see individual figures; the report is not offered to others.
9. **Two general tests** (R-3474): a page finds every text it asks for among the texts it loads itself; and a page that shows words of a list of the data design has a text for every word of that list.

10. **Combined answers open once** (added on 2026-12-29, ruling R-3571): when nobody of the kind is still asked and the smallest number has answered; until then the pages say only that not all answers are in yet. A manager or HR can stop asking all of a kind together, without anybody being named or counted (R-3556). Once shown, the group is complete: nobody else is asked or proposed for that kind (R-3557).
11. **Repairs of the review** (`docs/reviews/G33-review.md`): R-3583, R-3585, R-3586 and R-3587, with R-3444.

## Rules
- Nothing the server refuses is worked round in a page. No new right, table or setting.
- English and Urdu for every text. No size allowance is raised (R-1820).

## Acceptance
- The review form and the results open with a form that has competencies, without another page before.
- Manager and HR read the named answers and the combined ones before the sign-off, and in the approval; the person reviewed reads nothing; with too few peers nobody reads them.
- Two pay groups: the total is the sum of both. One without a finished payroll is said. Two currencies: two figures.
- An employee proposes a colleague; the history shows figures; the report of one person's activity opens.
- With one peer still asked nobody reads the combined answers, also after the sign-off; when the last one answers, declines or is no longer asked, they open whole.
- The tests fail on the code of before.
