# What we need from you before the first customer goes live

One page. Plain language. Three people read it: the **payroll and tax professional**, the **bank contact**, and the **native Urdu reviewer**. Everything below ends up as settings and data a trained administrator can change on screen. None of it is programmed, so a correction later is a screen edit or a new pack version, not a software release.

## 1. Payroll and tax professional

**What the product already holds.** The Pakistan values (tax slabs for 2025 and 2026, surcharge, minimum wage, EOBI, provincial social security, the gratuity and fund rules) were entered from a reviewer form. Nobody qualified has checked them yet. Cells that were unsure are marked "confirm". The list is in `docs/handoff/2026-12-02-S1.54a.md`, section "UNSURE cells loaded with confirm".

**Please supply**
1. **Five to ten worked examples**, each with: the monthly pay of one fictional employee (basic, allowances, any bonus), the month, province, filer or non-filer, and your figures for income tax, EOBI, social security and net pay. Include at least one low earner, one high earner above the surcharge line, one mid-year joiner, and one with a bonus. A spreadsheet is fine.
2. **A mark on every "confirm" value**: correct, or the right value and where it comes from (circular, schedule, date).
3. **For returns and tax certificates, a small prioritised list** for the first customer (for example the monthly withholding statement and the annual salary certificate first). For each one: the official format, a **test file**, and the **expected output** for that test file, to the line. One layout at a time.

**How it is checked.** We load your examples as automated tests and run them against the product's own calculation. Any difference is shown line by line. A return layout is accepted only when its output matches your expected file exactly. Before the first real payroll we run your examples once more on the customer's own set-up.

**How it is loaded.** Corrected values go in on screen (Payroll, Tax, Tables: a new version with the correct rows and an English and Urdu description). Your sign-off (name, qualification, date, source) is written into the signed pack that carries the values or layout. The customer's pack manager then shows each object as "Validated" with your record. For this customer the setting "Validated pack content only, or a second approver" is switched **on**, so unvalidated content cannot go live without a second person.

**Not needed.** No programming knowledge, no system access, no full legal text. We do not need rates for years or provinces the customer does not use.

## 2. Bank contact

**Please supply** (for the bank or banks the customer pays through):
1. **The salary file layout** the bank accepts: fields, order, widths or delimiter, header and footer lines, amount and date formats, and how an account number or IBAN must be written.
2. **A sample accepted file** with five fictional lines.
3. **The reply file layout** (what the bank sends back): delimiter, header row, which column holds our payment reference, which holds the result, the words that mean paid and failed, and optionally the bank's own reference, reason and date.
4. **A sample reply file** with paid and failed lines.

**How it is checked.** The layout is entered as a bank file template and the sample is reproduced exactly. Then a **small pilot batch** of a few real employees is sent first, and the bank's reply is loaded back to confirm the statuses.

**How it is loaded.** Entirely on screen: Settings, Document templates (the file layout, with a preview) and, in a payment batch, the reply part (the reply layout). At present the reply layout is typed again at each import; a saved layout per bank is a possible later improvement.

**Not needed.** No bank API, credentials or connection. The file is downloaded and uploaded by the customer's payroll staff.

## 3. Native Urdu reviewer

**Please review**
1. The Urdu texts flagged in the risk register (R-517 bonds, R-522 leave liability, and the older drafts listed under R-062).
2. **One printed payslip and one printed letter** (offer or confirmation) in Urdu, as the customer would hand them out.

**How it is done.** We give you a spreadsheet (one row per text: English, Urdu, a space for your correction). You return it. We load it and the product records your name and the date as the review. Texts the customer wants worded differently are changed by the customer on screen (Settings, Languages, "Our wording"), with a "reviewed on" date.

**Sign-off.** One line recorded against R-062: your name, the date, what you covered.

**Not needed.** No tools to install. You do not need to see the program. Right-to-left layout is checked by us.
