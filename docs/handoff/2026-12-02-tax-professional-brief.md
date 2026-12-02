# Brief for the Pakistan payroll and tax professional (R-002)

Purpose: the product has the calculation machinery but holds **no statutory value** (AS-4). Every value below must come from you, with its legal source, and will be loaded as country-pack data. For every answer please give: **the value, the legal reference (Act, section, SRO or circular, date), the date it takes effect, and the date until which it applies**. Where a value changes by tax year, give each year separately (each becomes a dated table version; a version in use is never edited, only replaced).

Conventions: "table" = a dated list of rows the product stores (kind slab, rate, ceiling or lookup; columns: lower bound, upper bound, fixed amount, rate, key). "Component flags" = labels on pay components (e.g. which components are taxable); you tell us which kinds of pay belong in each group, we map them to the customer's components.

---

## A. Income tax on salary (policy `tax_rule`, tables) — R-235, R-417

| # | Field | Question | Answer format |
|---|---|---|---|
| A1 | taxYearStartMonth | Month the tax year starts | 1 to 12 |
| A2 | tableDate | Which tax-table date applies to a month's payroll: start of the tax year, or the end of the pay period? | `tax_year_start` or `period_end` |
| A3 | slabTable | The salary slabs, per tax year, and for each class of taxpayer if different (e.g. salaried vs non-salaried) | Rows: lower bound, upper bound, fixed amount, rate; effective dates |
| A4 | base.include / subtract / exclude | Which kinds of pay are taxable (basic, allowances, bonus, overtime, perquisites, etc.)? Which are deducted from the base (e.g. employer provident fund, zakat)? Which are exempt? | Lists of pay kinds, each with legal reference |
| A5 | projection | How is the year's income projected for monthly tax: remaining months at the current rate, or current month annualised? | `remaining_months_equal` or `annualise_current` |
| A6 | credits[] | Every credit or deduction an employee may declare (e.g. investment, donation, pension contribution, education). For each: name, does it **reduce income** or **reduce tax**, and the cap | kind, effect `reduce_income`/`reduce_tax`, cap table by year |
| A6a | credit proof | What proof is required for each credit, and may a declaration be made for the previous tax year? | Text |
| A7 | surcharge | Is there a surcharge on high incomes? If yes: rate, threshold, and whether it applies to the tax or to income above the threshold | `none` or `rate_above_threshold`; rate table, threshold table; base `tax` / `income_above_threshold` |
| A8 | minimumTax | Is there a minimum tax? If yes, the table | `none` or table |
| A9 | rounding | Rounding of the monthly tax: unit (e.g. 1, 10) and mode | unit; `half_up`/`half_even`/`up`/`down` |
| A10 | refundsInMonth, refundAtTrueUp | May a month's tax go negative (refund to the employee)? May a refund be given at the year-end true-up? | Yes/No each |
| A11 | irregularPayments.kinds[] | List each irregular payment kind (bonus, arrears, leave encashment, gratuity, commission, others) and its treatment | kind code; treatment `regular` (added to normal income), `in_month` (taxed in the month paid), `averaged` (spread over the year), `separate_rate` (own rate table), `exempt`; rate table if separate |
| A12 | arrearsOfEarlierYear | How are arrears that belong to an earlier tax year taxed? | treatment as above; rate table if separate |
| A13 | previous employer | How is income and tax already paid with a previous employer in the same tax year handled, and what certificate is needed? | Text |
| A14 | tax ID | Which identifier kinds count as the employee's tax identifier (R-245)? | List (e.g. CNIC, NTN: you confirm) |
| A15 | Worked examples | At least **5 worked examples per tax year**: monthly salary, month, expected tax, with the arithmetic | Spreadsheet |

## B. Contributions (policy `contribution_scheme`, tables) — R-239, R-441

Please complete **one block per scheme** (old-age benefits, provincial social security per province, provident fund if statutory, any other).

| # | Field | Question | Answer format |
|---|---|---|---|
| B1 | code, purpose, provincial | Scheme name and code; statutory or provident fund; does the rate or ceiling vary by province? | text; `statutory`/`provident_fund`; Yes/No |
| B2 | base | What is the contribution base: sum of listed pay kinds, or a fixed amount from a table (e.g. minimum wage)? Which kinds in and out? Is it pro-rated for unpaid days? | `components` or `table`; include/exclude lists; `none`/`paid_days` |
| B3 | ceiling | Is there a wage ceiling or cap? Table by year (and province); pro-rated or not | `none` or table |
| B4 | employee share | Rate (table by year/province) and any limit (maximum amount) | `none` or rate table + limit table |
| B5 | employer share | Same as B4 | same |
| B6 | rounding | Unit and mode | as A9 |
| B7 | registrationNumberRequired | Must the employee have a registration number for the contribution to apply? | Yes/No |
| B8 | eligibility | Who must be registered (e.g. wage limit, employee type)? Used only as a suggestion | Rule text |
| B9 | arrears (R-441) | Do arrears count in the base in the month paid, the month earned (under that month's ceiling), or not at all? | One of three |
| B10 | Worked examples | At least 5 per scheme per year, including one above the ceiling and one part-month | Spreadsheet |

Also decide (R-240, R-412, R-425): **Workers Welfare Fund and Workers Profit Participation Fund** — is there any payroll-based calculation, or are they computed on company profit (outside payroll)? If a payroll base applies, answer B1 to B10 for them too.

## C. Gratuity (policy `gratuity`, tables) — R-423

| # | Field | Question | Answer format |
|---|---|---|---|
| C1 | entitlement.method | Is gratuity payable under the standard rule, or not at all (employer scheme only)? | `service` or `none` |
| C2 | minimumServiceMonths | Minimum completed service | months |
| C3 | excludedSeparationKinds | Leaving kinds that earn nothing | from: resignation, termination, end_of_contract, retirement, death, absconding, other |
| C4 | entitlement.rule | Any extra condition (employee type, grade, contract kind)? | Rule text |
| C5 | service.partYear | How a part year counts | `whole_years`, `threshold` (then months and `at_least`/`more_than`), or `months_fraction` |
| C6 | wage | Which wage: fixed amounts on the last day, or the average of the last N payroll results? Which pay kinds are in? If N results are not available, average what exists or stop? | `compensation`/`results`; include/exclude; N; `average_available`/`incomplete` |
| C7 | amount | Amount per year of service: a formula (e.g. wage × days ÷ 30 per counted year) or a table of wage by years of service | formula text or table |
| C8 | cap, rounding | Any cap, and rounding unit and mode | `none` or table; unit; mode |
| C9 | Worked examples | At least 5, including a part year and an excluded leaving kind | Spreadsheet |

## D. Pay conventions for ruling (R-175, R-442) — pick one option each

1. **Joiner or leaver part month (30-day rule).** Option 1: pay = monthly × (30 − days not employed) / 30 (31st-day joiner gets 0). Option 2: pay = days employed × monthly / 30, capped at 30. Which is correct practice? What for months of 28, 29, 31 days?
2. **Absent days.** Are days marked absent (no punch, no leave) unpaid by default?
3. **Arrears.** Paid in the next regular run, one line per component and original period: agreed?
4. **Recoveries (negative arrears).** Taken in full in one run, or capped or instalments?
5. **Leaver adjustments.** Do they wait for final settlement: agreed?

## E. Statutory compliance (for the compliance calendar, S1.46)

For each statutory return or payment (income tax withholding statement, contribution returns, annual statements, others): **name, authority, frequency, due day and month rule, who files, the layout or form, and any certificate to employees** (e.g. annual tax certificate). We load obligations only after you validate them.

## F. What we need back

1. Answers in the tables above, **each with legal reference and effective dates**.
2. The worked-example spreadsheets (A15, B10, C9). They become our acceptance tests.
3. Your confirmation that the content may be shipped in the Pakistan pack, and who is accountable for updating it each Finance Act / budget.
4. Your name, qualification and review date (recorded in the pack).
