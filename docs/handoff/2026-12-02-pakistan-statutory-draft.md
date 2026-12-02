# DRAFT, NOT FOR PAYROLL: Pakistan statutory configuration proposal

Status: **unvalidated draft prepared by Claude for review by a Pakistani payroll and tax professional (R-002, AS-4).**
Nothing here is loaded into the product. On the product owner's go-ahead, the approved content becomes pack data (`packs/country-pk/`), never code.

## How to read this document

- Every item has: **Proposal** (what we would configure), **Why**, **Field** (the exact product field it fills), **Reviewer must confirm** (what to check) and **Source to check**.
- **Numbers are deliberately absent** for slabs, caps, rates and ceilings. They change with each Finance Act or notification, and the reviewer must supply them from the primary source. Where this draft states a recollection it is marked *(recollection, unverified)*.
- Decision key for each item: `[ ] Approve  [ ] Change  [ ] Reject` with a reviewer initial and date at the end of each section.
- Anything marked **DEFAULT = SAFE** is a deliberately conservative setting that avoids a wrong payment until a ruling exists.

Reviewer details (record in the pack): name ____________ qualification ____________ firm ____________ review date ____________

---

## Part 0. Ground rules for the whole pack

| # | Rule | Proposal | Why |
|---|---|---|---|
| 0.1 | Versioning | Every table and policy version carries its legal reference, effective-from date and the reviewer's name | A later audit can trace any payslip to a rule and its source |
| 0.2 | Year-by-year tables | One dated table per tax year or notification, never edited after use. A correction is a new version | The product freezes a version once effective or used |
| 0.3 | Two-person change | Keep `cfg.packs.requires_approval` and the held kinds `hrm.statutory_table.version` on (default) | A wrong rate needs two people to introduce |
| 0.4 | Missing rule behaviour | Keep "incomplete, never zero": an employee with no rule is not paid silently with zero tax | Prevents underpayment of statutory deductions |
| 0.5 | Update owner | Name one accountable person or firm to re-issue the pack after each Finance Act, minimum-wage notification and provincial change | Rules change at least yearly |
| 0.6 | Pack identity | `country-pk` version bumps: 1.0.x content-only fixes, 1.y new tax year, with a change note listing each table changed | Customers see what changed before accepting an upgrade |
| 0.7 | Go-live gate | No customer runs real payroll until this document is signed and the worked examples (Part F) pass | Evidence before use |

Reviewer: [ ] Approve [ ] Change [ ] Reject  Initials ____ Date ______

---

## Part A. Income tax on salary (policy `tax_rule`, one per company; tables)

Source to check for the whole part: Income Tax Ordinance 2001 (salary chapter and withholding on salary), First Schedule (rates for salaried individuals), the current Finance Act, FBR circulars and SROs on withholding.

| # | Field | Proposal | Why | Reviewer must confirm |
|---|---|---|---|---|
| A1 | `taxYearStartMonth` | `7` (July). The tax year runs July to June | Standard fiscal and tax year in Pakistan *(recollection, unverified)* | Confirm, and whether any customer class uses a special tax year |
| A2 | `tableDate` | `tax_year_start` | The slab table is fixed per tax year, so one table is used for all twelve months | Confirm no mid-year change of slabs applies to withholding; if a mid-year change is possible, use `period_end` |
| A3 | `slabTable` | Code `pk.salary_slabs`; one dated version per tax year; rows: lower bound, upper bound, fixed amount, rate | Progressive slabs with a fixed amount plus a rate on the excess | **Supply the rows for each tax year in scope, with source reference**. Confirm whether separate tables are needed for another taxpayer class |
| A4 | `base.include` | Pay kinds counted as taxable salary: basic pay, house rent allowance, utilities allowance, conveyance, medical (if taxable), overtime, bonus, commission, leave encashment (if taxable), other cash allowances, taxable perquisites | Salary is taxable broadly, as defined in the Ordinance | **Mark each kind taxable, partly taxable or exempt, with the section reference** |
| A5 | `base.subtract` | Candidates: employee contribution to a recognised provident fund within its limit; zakat deducted at source if applicable. Draft list only | These reduce the base in some cases | Confirm each, its limit and its reference. Empty list if none apply |
| A6 | `base.exclude` | Candidates: reimbursements against proof, employer-paid statutory contributions, exempt allowances | These never enter the base | Confirm list and references |
| A7 | `projection` | `remaining_months_equal`: tax for the year is estimated from salary to date plus current monthly pay for the remaining months, less tax already withheld, divided over the months left | Matches the usual practice of withholding on estimated annual salary | Confirm this is the accepted method. If the practice is "annualise current month", use `annualise_current` |
| A8 | `credits[]` | One entry per credit kind. Candidates: charitable donation (`reduce_tax`), investment in shares or mutual funds (`reduce_tax`), voluntary pension contribution (`reduce_tax` or `reduce_income`), education expenses (if applicable), and others the Finance Act lists. Each names its cap table | Employees declare these through self-service; the verifier checks the proof | **Confirm the list for each tax year, the effect (reduces income or reduces tax) and the cap rule of each** |
| A9 | credit proof | Proof required per kind: donation receipt, investment statement, pension certificate | The product asks for a proof file and a verifier's decision per line | Confirm acceptable proof per kind |
| A10 | declaration timing | Employees may declare for the **current tax year only** | Product's current limit (R-417) | Say whether a declaration for the previous tax year is allowed after year end |
| A11 | `surcharge` | `none` unless the current Finance Act has a surcharge on high incomes. If yes: `rate_above_threshold`, with a rate table and a threshold table | A surcharge has existed in recent years and may change *(recollection, unverified)* | **Confirm whether in force for each year and its base (tax, or income above threshold)** |
| A12 | `minimumTax` | `none` | Minimum tax rules usually concern business income, not salary withholding | Confirm none applies to salaried individuals |
| A13 | `rounding` | Unit `1`, mode `half_up`, on the monthly withholding | Whole rupees is the practical convention; not a legal requirement | Confirm acceptable. Change to nearest 10 or other if practice differs |
| A14 | `refundsInMonth` | `false` **DEFAULT = SAFE** | A negative monthly tax line has accounting and compliance effects | Rule whether a negative withholding in a month is permitted |
| A15 | `refundAtTrueUp` | `false` **DEFAULT = SAFE** | Same, at the year-end recalculation | Rule whether an excess withheld is refunded to the employee through payroll or only adjusted against later months |
| A16 | `irregularPayments.kinds[]` | One entry per kind. Proposed starting point: `bonus` -> `regular` (added to estimated annual income); `commission` -> `regular`; `leave_encashment` -> `regular` or `separate_rate` per the Ordinance; `gratuity` -> `exempt` or `separate_rate` per the Ordinance and fund approval; `arrears` -> see A17; `retirement_benefit` -> `separate_rate` if so provided | The engine refuses to pay a kind with no stated treatment | **Rule each kind. If a separate rate applies, supply its rate table** |
| A17 | `arrearsOfEarlierYear` | `regular` unless the Ordinance gives a relief or averaging rule | Simplest; may over-tax large arrears | **Rule the treatment, and rate table if separate** |
| A18 | previous employer income | Employee supplies the previous employer's salary and tax withheld, with the certificate; a verifier approves it; it is added to year-to-date | Product supports this (S1.36b) | Confirm the required certificate and the cut-off for accepting it |
| A19 | tax identifier kinds (`hrm.pay.tax_id_kinds`) | CNIC and NTN as person identifier kinds; the pack lists the exact kind codes | R-245; a missing identifier raises a warning, not a block | Confirm which identifiers the withholding statement needs, and any rule on higher withholding for non-filers if it applies to salary |
| A20 | withholding certificate | An annual tax certificate per employee is printed from year-end results | Employees need it for their return | Confirm the prescribed content and layout (Part E) |

Reviewer: [ ] Approve [ ] Change [ ] Reject  Initials ____ Date ______

---

## Part B. Contributions (policy `contribution_scheme`, one per scheme; tables)

One policy per scheme. The policy code is the scheme code used in each employee's statutory registration. Who contributes is decided by the employee's registration, never by rule.

### B-1. Old-age benefits (EOBI)

Source to check: Employees' Old-Age Benefits Act 1976 and its rules; the current EOBI notifications on contribution rate and the wage base.

| # | Field | Proposal | Reviewer must confirm |
|---|---|---|---|
| B1.1 | `purpose`, `provincial` | `statutory`, `false` (national) | Confirm |
| B1.2 | `base` | `method: table`, `table: pk.eobi_base`, `proRata: none` | The base is a government-set amount (linked to the minimum wage), not actual salary *(recollection, unverified)*. Confirm, and whether it is pro-rated for part months |
| B1.3 | `ceiling` | `none`, because the base itself is the ceiling | Confirm |
| B1.4 | `employee` | `method: rate`, `rateTable: pk.eobi_employee_rate`, `component:` the customer's employee EOBI deduction component | Employee share about 1% of the base *(recollection, unverified)* |
| B1.5 | `employer` | `method: rate`, `rateTable: pk.eobi_employer_rate`, component: employer EOBI cost component | Employer share about 5% of the base *(recollection, unverified)* |
| B1.6 | `rounding` | Unit `1`, mode `half_up` | Confirm |
| B1.7 | `registrationNumberRequired` | `true` | Confirm |
| B1.8 | `eligibility` | Suggestion rule only, for example: company meets the coverage criteria | Supply the coverage criteria |
| B1.9 | exemptions | Which employee kinds are not covered (for example, certain contract or foreign staff) | Supply |
| B1.10 | arrears | Rule whether arrears add to the base. The base is a table amount, so **proposal: arrears never change it** | Confirm |

### B-2. Provincial social security (Punjab, Sindh, Khyber Pakhtunkhwa, Balochistan; one policy per province or one with province-keyed rows)

Source to check: each provincial Employees' Social Security Ordinance or Act, and the provincial institution's notices.

| # | Field | Proposal | Reviewer must confirm |
|---|---|---|---|
| B2.1 | `provincial` | `true`; table rows keyed by the work location's province region code | The product reads the region from the employee's work location |
| B2.2 | `base` | `method: components`, `include:` gross wage kinds as defined by the provincial law; `proRata: paid_days` | The wage definition and what is excluded, per province |
| B2.3 | `ceiling` | `method: table` with a wage ceiling per province per year, `proRata: none` | Supply each ceiling and its date |
| B2.4 | `employee` | `none` if employer-only in that province, else rate table | Supply per province |
| B2.5 | `employer` | Rate table per province | Supply, with any limit |
| B2.6 | registration | `registrationNumberRequired: true` | Confirm per province |
| B2.7 | eligibility | Wage threshold or employee kind that decides coverage | Supply per province |

### B-3. Provident fund (employer-run)

| # | Field | Proposal | Reviewer must confirm |
|---|---|---|---|
| B3.1 | `purpose` | `provident_fund`; one policy per customer fund, created by the customer, never shipped with fixed rates | Confirm that no statutory rate exists |
| B3.2 | base and shares | Customer sets base components and employee and employer rates from its fund rules | Confirm customer ownership |
| B3.3 | tax effect | Interaction with the tax base (Part A, A5): recognised vs unrecognised fund treatment and the limit on the employer share | **Rule the tax treatment of each** |

### B-4. Workers Welfare Fund and Workers Profit Participation Fund

| # | Proposal | Reviewer must confirm |
|---|---|---|
| B4.1 | Understood to be calculated on **company profit or taxable income**, not on payroll *(recollection, unverified)*, so payroll cannot compute them (D-43, no finance module yet) | Confirm that no payroll-based calculation exists |
| B4.2 | **Proposal: ship nothing now.** If a customer needs it, a separate small build (R-425) lets the customer enter the profit base and the product computes the share and the journal export | Rule on whether this is in scope for release 1.0 or 1.1 (product-owner decision as well) |

### B-5. Common to all schemes

- **Rounding** as stated in each scheme.
- **Registration**: employee-level registrations hold the scheme code and number; exempt or none produces a zero line with a reason, not a silent skip.
- **A contribution component with no scheme paying into it** makes the employee incomplete, never zero.
- **Reviewer must confirm** the contribution base when an employee is on unpaid leave, in probation, or a leaver in the month.

Reviewer: [ ] Approve [ ] Change [ ] Reject  Initials ____ Date ______

---

## Part C. Gratuity (policy `gratuity`, one per company; tables)

Source to check: the Industrial and Commercial Employment (Standing Orders) Ordinance 1968 and its provincial versions, Factories Act and relevant labour laws, the Income Tax Ordinance (Second Schedule and Part I of the Sixth Schedule on approved gratuity funds), and the company's own contract terms.

| # | Field | Proposal | Reviewer must confirm |
|---|---|---|---|
| C1 | `entitlement.method` | **Pack default: `none`** (no statutory gratuity assumed). Customer chooses `service` and sets its scheme | Whether a statutory entitlement applies to all covered employees, or only to some categories |
| C2 | `minimumServiceMonths` | Value left for the reviewer (employer schemes often use a minimum service period) | Supply the statutory minimum, if any |
| C3 | `excludedSeparationKinds` | Candidates: `termination` for misconduct, `absconding`, possibly `resignation` before a minimum period. Draft list only | Rule which leaving kinds earn nothing, and whether termination for misconduct is excluded |
| C4 | `entitlement.rule` | An optional attribute rule (employee type, grade) | Supply if coverage is limited to certain categories |
| C5 | `service.partYear` | `threshold` with 6 months and `more_than` | A part year over six months counting as a full year is my understanding *(recollection, unverified)* |
| C6 | `wage.source` | `compensation` (fixed amounts on the last day) | Rule the wage definition: last drawn basic, basic plus allowances, or an average |
| C7 | `wage.include` | Candidates: basic pay and the allowances the law counts | Supply the list |
| C8 | `amount.method` | `formula` | |
| C9 | `amount.formula` | Per counted year: one month's wage, expressed as `$wage` per counted year. Draft: `$wage * $counted_years` | About one month's wage per completed year is the statutory shape I recall *(recollection, unverified)*. Confirm whether the month is 30 days of wage, and whether a different wage divisor applies |
| C10 | `cap` | `none` | Rule any cap |
| C11 | `rounding` | Unit `1`, mode `half_up` | Confirm |
| C12 | tax treatment | Link to Part A, A16: gratuity kind treatment depends on whether it is paid from an approved fund | Rule |
| C13 | accrual | The product uses the same calculator for the monthly liability and for settlement (S1.44b, S1.43) | Confirm acceptable accounting basis with the customer's auditor |

Reviewer: [ ] Approve [ ] Change [ ] Reject  Initials ____ Date ______

---

## Part D. Pay conventions (engine behaviour and settings; practice, not statute)

These affect ordinary pay. They need a ruling by the product owner on a practitioner's advice (R-175, R-442).

| # | Convention | Proposal | Alternatives | Effect on a 30,000 salary example |
|---|---|---|---|---|
| D1 | Part month for a joiner or leaver | **Days employed × monthly ÷ 30, capped at 30** (`fixed_30` form 2) | Monthly × (30 − days not employed) ÷ 30 | Joiner on the 2nd of a 31-day month: both pay 29,000 for 29 days; joiner on the 31st: form 2 gives 1,000, the alternative gives 0; February joiner on the 15th: 14 days gives 14,000 (form 2) vs 16,000 (alternative) |
| D2 | Divisor | 30 for all months by default; the customer may set another divisor in policy | Calendar days, working days | |
| D3 | Absent days | **Unpaid by default**: deduct monthly ÷ 30 per absent day (add a flag on the `attendance` policy; today they are paid unless a customer adds a formula) | Paid unless a customer deduction | Needs a small data-design and engine change request |
| D4 | Unpaid leave | Unpaid, same divisor as absent days | | |
| D5 | Arrears | Paid in the next regular run, one line per component and original period | Separate run | |
| D6 | Recoveries (negative arrears) | **Cap: deduct up to a share of net pay (set as a customer policy) and carry the balance forward** | Take in full in one run | Avoids negative net pay |
| D7 | Leaver adjustments | Wait for final settlement | Pay in the last regular run | |
| D8 | Overtime rate | Rate multiplier is a policy value (the law's rate for covered workers is to be supplied) | | Supply statutory overtime rate and who is covered |
| D9 | Variance and approval thresholds | Per company, as already ruled (R-244) | | |
| D10 | Duplicate payment flag | Blocking, as already ruled (R-246) | | |

Reviewer: [ ] Approve [ ] Change [ ] Reject  Initials ____ Date ______

---

## Part E. Compliance calendar (obligations and return templates; shipped only after validation)

Source to check: FBR withholding regulations and e-filing calendar, EOBI and provincial social security payment and return schedules, provincial labour law registers.

| # | Obligation | Proposal | Reviewer must confirm |
|---|---|---|---|
| E1 | Monthly income-tax withholding deposit | Monthly, due on a day set in the pack, owner role payroll manager | Due day and rule for weekends and holidays |
| E2 | Monthly or quarterly withholding statement | Frequency and due date | Supply, with the form |
| E3 | Annual withholding statement and employee certificates | Annual, after tax year end | Due date and layout |
| E4 | EOBI contribution payment and return | Monthly | Due day, form, who files |
| E5 | Provincial social security payment and return | Monthly or quarterly per province | Per province schedule and forms |
| E6 | Provident fund return, if the fund requires | Customer-defined | Not shipped |
| E7 | Labour registers (muster roll, wage register) | The product ships neutral layouts (S1.46a); statutory layout is a template the customer or pack provides | Supply prescribed layouts per province |
| E8 | Reminder lead days | 7, 3 and 0 days before due; overdue alert once | Confirm |

No obligation ships until each row is validated and sourced.

Reviewer: [ ] Approve [ ] Change [ ] Reject  Initials ____ Date ______

---

## Part F. Acceptance evidence required before go-live

Worked examples become automated tests (named by requirement) and are the acceptance evidence.

| Area | Minimum examples | Must include |
|---|---|---|
| Income tax | 5 per tax year | A salary in each slab band, a bonus month, a mid-year joiner, a credit declared, one with previous employer income |
| EOBI | 3 | Full month, part month, employee not registered |
| Provincial | 3 per province | Below ceiling, above ceiling, unpaid leave month |
| Gratuity | 5 | Part year just under and just over the threshold, excluded leaving kind, below minimum service |
| Part month and absent days | 6 | The D1 and D3 examples above |
| Retro | 2 | A backdated raise across a closed period; an arrears recovery |

Spreadsheet columns: scenario, inputs, expected result line by line, arithmetic, legal reference.

---

## Part G. Pack structure once approved (for the build, not for the reviewer)

Objects loaded as data in `packs/country-pk/` after sign-off, each carrying its source and effective date:

1. `statutory_table` objects, key `<code>/<yyyy-MM-dd>`, kinds slab, rate, ceiling or lookup. Planned codes: `pk.salary_slabs`, credit cap tables, `pk.eobi_base`, `pk.eobi_employee_rate`, `pk.eobi_employer_rate`, per-province social security rate and ceiling tables, any separate-rate tables.
2. Policy `tax_rule` default for the country, with all fields from Part A.
3. Policy `contribution_scheme` objects: EOBI, each province, optional customer-owned provident fund template (no rates).
4. Policy `gratuity`: default `entitlement: none`, with a customer-selectable statutory template once Part C is approved.
5. Settings: `hrm.pay.tax_id_kinds`, variance defaults left to each customer.
6. Obligations and return templates (Part E) once validated.
7. Change requests: D3 (absent days flag) and, if ruled in scope, B4 (company-level contributions).

Build steps after go-ahead (each its own slice, with Opus review where the class requires): (1) load values and tests as a **draft pack** not enabled by default, (2) run the Part F examples, (3) reviewer signs the evidence, (4) publish pack 1.x, (5) enable for the first customer under the two-person approval.

---

## Sign-off

| Part | Reviewer | Date | Decision |
|---|---|---|---|
| 0 Ground rules | | | |
| A Income tax | | | |
| B Contributions | | | |
| C Gratuity | | | |
| D Pay conventions | | | |
| E Compliance calendar | | | |
| F Evidence delivered | | | |

Product owner go-ahead to load the approved content into the system: ____________ Date ______
