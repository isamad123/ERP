# Runbook: payslips, protected copies and payroll reports (slice S1.40b)

Payslips are made from the company's payslip template by the worker host's job `hrm.payslips_generate`, stored in the file store, and read by the employee after sign-in. The password-protected copy
is made on request by QPDF, a server tool installed like Chromium and `pg_dump`. This page is for the person who installs and operates the servers; the payroll team's steps are in the product's screens.

## 1. Install QPDF (every API server)
- Debian or Ubuntu: `sudo apt-get install -y qpdf` (QPDF 11.7 or later, which has the named password options; licence Apache-2.0; QPDF 12 works).
- Container images: install the same package in the image of the API host. The worker host does not need it (the stored PDF is not protected; only the copy made on request is).
- Check: `qpdf --version`.

## 2. Settings (environment variables or configuration of the API host)
| Setting | Meaning | Default |
| --- | --- | --- |
| `Pdf:QpdfPath` | Full path of the `qpdf` program | searched in `/usr/bin/qpdf`, `/usr/local/bin/qpdf`, `/opt/homebrew/bin/qpdf` |
| `Pdf:QpdfTimeoutSeconds` | Longest time one copy may take (1 to 300) | 30 |

Customer settings (changed on the settings screen, not here): `hrm.pay.slip_password_rule` (`user_set` or `id_digits_birth_year`), `hrm.pay.slip_password_id_digits`, `hrm.pay.slip_password_id_kinds`
(the pack's code of the national ID kind: empty by default, the product names none), `hrm.pay.slip_password_min_length` and `hrm.pay.slip_show_employer_cost`.

## 3. What happens when QPDF is missing
The employee's page says so and offers no protected copy; the request answers `409` with the title `errors.hrm.payslip.protector_unavailable`. The stored PDF (no password, behind the sign-in) still downloads.
Nothing is stored for a failed copy.

## 4. How the password is kept
- Rule `user_set`: the employee chooses it on "My payslips". It is stored encrypted with the customer's data key (`hrm.payslip_passwords.secret`), never in clear. The answer of the page never carries it.
- Rule `id_digits_birth_year`: the last digits of the employee's national ID followed by the year of birth, worked out when the copy is made and never stored.
- QPDF gets the password through its standard input (`@-`, never on the command line, where a process list would show it, and never in a file); the private temporary folder holds only the PDFs and is removed afterwards. The tool's output is
  never logged; a failure is logged with the exit code only. The owner password of the PDF is random and thrown away.
- No log, audit entry, notification or e-mail carries a password or an amount. The delivery log withholds the text of every `.payslip` event.

## 5. Making payslips
The payroll person opens the run (locked or later) and "Payslips": "Make the missing payslips" queues the job as them (they need `hrm.pay.payslip.generate`, the salary class and `doc.templates.generate_salary`);
"Make every payslip again" makes a new version of each and keeps the old one. Watch the job on the job centre (`hrm.payslips_generate`). The job saves a batch of 10 PDFs with its checkpoint, so a stopped job
continues with the payslips still missing. The notices go out through `hrm.payslips_email` (after a generation and every ten minutes). Both worker and API hosts need Chromium (`docs/runbooks/pdf-rendering.md`).

## 6. Payroll reports
`/payroll/reports` (permission `hrm.pay_reports.read`) shows nine read views of a locked run's results; each is also an export type `hrm.rpt_pay_<code>` in the export centre. Official statutory return layouts are S1.46.

## 7. Before the tax certificates of a year are made
The year to date on payslips and certificates is the one stored with the last payslip of the year. The lock of a run checks it and sends the run back when another run of the year was locked, reopened, calculated again
or reversed since (`errors.hrm.pay.run.year_to_date_changed`): recalculate with fresh data, validate, approve and lock again. A final settlement sent back is first undone by a checker.
One case no lock can catch: a payslip of an earlier month reversed and paid again **after the last month of the tax year was locked**. The system compares the figures for everybody before it makes certificates: where the
year to date is not the income tax on the year's payslips added up, or the income it counted has changed since, it makes no certificate for that person and makes everybody else's. Payroll > Compliance > Tax certificates, with the company and the tax year chosen, names
these people at the top of the list; the job's log gives their number (`errors.hrm.return.certificate_tax_differs`).
What to do for each: add up the income and the tax on the year's payslips yourself, compare them with the year to date on the last one, and take the difference to the payroll and tax professional. Nothing in the product changes the year to date
of a month that was paid, so the professional also says how that employee's certificate is given. If the list named somebody who already has a certificate made earlier, do not give that one out.
## 8. Final settlements in the first weeks of a leave year
Somebody leaves in January and still has leave of the old leave year. Until HR has confirmed the year end of that leave year, the settlement's leave line says "confirm its leave year-end first" and the settlement cannot be sent: only the
year end decides how many days are carried over, paid out or lapse. Confirm the year end (menu "Leave year-end"; a second person approves), then calculate the settlement again. Whoever leaves on the last day of the
leave year or earlier is not concerned.
