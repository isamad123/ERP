# Review of the filled Pakistan reviewer form (2026-12-02)

Status: **unvalidated.** The form's own sign-off says "Not yet, draft only; UNSURE items open", the reviewer fields are empty, and the cover note says it was pre-filled from public sources. Nothing here has been checked by a payroll or tax professional (R-002, AS-4). Claude cannot verify Finance Act 2026, the 2026-27 minimum wages or the provincial notifications. Everything below is therefore planned as a **disabled draft pack**.

Rule of thumb from the product owner (2026-12-02): every baseline, rule and default value is data that a user with admin rights can change; none is fixed in code.

## 1. What can be loaded as data today (no code change)

| Area | From the form | How it is held |
|---|---|---|
| Tax slabs 2025-26 and 2026-27 | Sheet 3 (arithmetic checked: tax at each upper bound equals the next slab's fixed amount, both years) | `statutory_table` versions `pk.salary_slabs/2025-07-01`, `/2026-07-01` |
| Surcharge | Sheet 5: 9% above 10m in 2025-26, nil in 2026-27 | `tax_rule.surcharge` per year (a new policy version from 2026-07-01) |
| Tax year, projection, refunds | July, `remaining_months_equal`, refunds off (sheet 11 ruling) | `tax_rule` parameters |
| EOBI | Base 40,700 (federal), 1% and 5%, previous year 37,000, province alternatives | `contribution_scheme` plus rate and base tables; the province alternatives are rows keyed by region (so the billing basis can be switched without code) |
| Provincial social security | Per province: employer 6%, wage ceiling, once covered always covered | One `contribution_scheme` with a province-keyed table (registration decides who is covered) |
| Gratuity | Province-versioned templates (30 days or one month per year; strictly more than 6 months rounds up; exclusions) | `gratuity` policies assigned by location, so each province gets its own version |
| Pay conventions | Part month `fixed_30`, divisor 30 | Existing pro-rata rules (`fixed_30`, `custom` divisor) per component |
| Overtime multiplier | 2x, hourly rate = monthly / 208, daily and monthly caps | Existing `attendance` policy `overtime` parameters |
| Compliance obligations | Monthly, quarterly and annual rows of sheet 14 | Obligation recurrence data |
| Minimum-wage figures | Federal and provincial 2026-27 | Statutory table (used for the EOBI base and social security ceilings) |

## 2. Gaps: things the form needs that the product cannot express yet

Each needs a change request (D-39) so that it stays configurable. Nothing is hard-coded as a workaround.

| # | Gap | Source in form | Proposed configurable fix |
|---|---|---|---|
| G1 | **Absent days unpaid** (default yes, divisor 30, approval each month, kinds configurable) | Sheet 12 | Flags on the `attendance` policy: `absentDaysUnpaid`, divisor (a policy value), which absence kinds count, deduction needs approval (monthly review). Runs through the existing `absent_days` pay input |
| G2 | **Partly exempt amounts** (employer provident fund: lesser of 10% of salary or 150,000; medical allowance: 10% of basic; gratuity exemption: 300,000, or lesser of 75,000 and 50%) | Sheets 4, 5 | A cap rule on a tax base item or an irregular kind: `exemptUpTo` (fixed amount, percentage of a named base, or lesser-of), values held in tables |
| G3 | **Education credit** (60,000 per child, lesser of three limits, only if income below 1.5m) | Sheet 4 | Credit cap by formula with an income condition and a per-child count taken from the declaration; values in tables |
| G4 | **Overtime yearly cap** (624 hours, 150 in Sindh) | Sheet 9 | Add `annualCapMinutes` beside the existing daily and monthly caps |
| G5 | **Weekly compliance deadline** (tax deposit within 7 days of each week ending Sunday) | Sheet 14 | Add a weekly frequency (recurrence supports monthly, quarterly, half-yearly, annual only) |
| G6 | **Gratuity wage for piece-rate**: highest month of the preceding 12 | Sheet 8 | Add wage source `highest_of_last_n` |
| G7 | **Gratuity not payable for periods covered by an employer PF** | Sheet 8 | A condition on the entitlement per period of service (attribute on the registration); needs a design decision |
| G8 | **Total-deductions cap** (50% of wages, 75% with co-operative) and instalment cap on recoveries | Sheet 12 | Policy value `maxDeductionPercentOfNet` checked at validation; recovery cap with carry-forward |
| G9 | **Minimum wage check** by province (must be paid at least the minimum) | Sheet 0 | Validation flag over the minimum-wage table, warn or block, setting per company |
| G10 | **WWF and WPPF**: reporting only (eligible-worker list and distribution file); base lives in accounting | Sheet 13 | Product-owner decision. The form suggests defer to 1.1 |
| G11 | **Elections** (arrears or golden handshake taxed at earlier years' rates, written election) | Sheet 5 | Not built. Payroll default is current-year rates; election recorded as a manual adjustment until ruled |
| G12 | **Taxpayer class** ("salary above 75% of taxable income") | Sheet 3 | Assign the tax policy by employee attribute; the 75% test itself is the employee's declaration |

## 3. Open items inside the form (blocks go-live, not building)

- Sheet 3: confirm that non-filer doubling does not apply to salary withholding.
- Sheet 4: low-cost housing credit (cap formula), pension catch-up for age 41 and over, the exact Sixth Schedule paragraph.
- Sheet 6: whether EOBI bills on the federal or the provincial minimum wage (litigated); joiner and leaver handling; pension-age exemption.
- Sheet 7: Sindh 6% or 7%, Islamabad (ICT) institution, Balochistan lower wage limit, KP notification for 45,000, Punjab Amendment Act 2026 commencement.
- Sheet 8: minimum service (6 or 12 months by province), Balochistan two months, whether absconding earns nil, contract labour through contractors, Punjab Labour Code 2026 commencement.
- Sheet 9: provincial section numbers, supervisor exemption, holiday-work rate.
- Sheet 14: every UNSURE due date (EOBI and provincial returns, weekend rule, certificate deadline, WPPF deadline).
- Sheet 15: no worked examples delivered (all N). **These are the acceptance evidence and cannot be replaced.**
- Sheet 16: no reviewer, no signature.

## 4. Conflicts to settle

- Sheet 11 says the gratuity template must be ON for workers in every province; the pack proposal had gratuity off by default. Resolved by making it a province template that the company's admin assigns, so it is data, not a code default.
- Sheet 5 lists gratuity as `separate_rate` with no rate; it is really a capped exemption (G2).
- Sheet 12 answered "no legal restriction" on absence deductions; the reviewer note says restrictions exist (50% cap, proportional deduction). The reviewer note governs (G8).

## 5. Proposed build order (each its own slice, fresh session, as CLAUDE.md requires)

1. Draft pack content: tables, policies and obligations as data in `packs/country-pk/draft/`, not enabled, every row marked unvalidated (no change to code).
2. G1, G4, G5, G8 (small, attendance and pay checks).
3. G2, G3, G6, G7 (tax and gratuity mechanism, class A, Opus review).
4. Admin screens already exist for policies, tables and packs: confirm each value above can be edited by an admin user without a release (acceptance test).
5. Worked-example tests once the professional supplies them.
