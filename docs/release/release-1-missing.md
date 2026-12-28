# What is missing in Release 1 (first round of the rehearsal)

**This is not a statement that the release is ready.** Parts of Release 1 are still being built; the list is made again in the final round.

Made by `build/release/scope-ledger.py` from `release-1-findings.csv`: change the findings, not this file. Every requirement with its proof: `release-1-requirements.csv`.

## The count

| State | Requirements |
| --- | --- |
| Built, and an automated test names it | 587 |
| Built, and checked by a test that does not name it (looked up by hand) | 57 |
| Built, but no test checks it | 9 |
| Works and is tested on the server; a web page for it, or for a part of it, comes with Release 1.3 (R-2308) | 11 |
| Partly built: something it asks for is missing or untested | 160 |
| The program can do it, but it waits for data or a check from outside | 18 |
| In an open pull request | 0 |
| Not built | 2 |
| Only a person can fulfil it | 8 |
| **All of Release 1** | **852** |

"A test names it" means that at least part of the requirement is checked automatically. The open points below were found by reading the handoff notes, the register and the code; a requirement that is not listed can still have a gap nobody has written down.

## Look at these first

1. Somebody who holds only the ready-made roles for employees, managers, HR, payroll or finance sees no messages in the program (no bell, no list, no choice of e-mails, also not on the phone) and cannot save any list or report as a file. The administrator must give the role "Business User" as well, and nothing says so. (FR-HRM-ROL-01; build session)
2. No customer can use employee-relations cases at all: no shipped role may set up kinds of case, open a case or audit them, and an administrator may not put a right into a role that they do not hold themselves. So disciplinary cases, grievances and anonymous reports cannot be started. (FR-HRM-ERL-02; build session; product owner names who should hold the new roles)
3. Payroll cannot make a bank payment file from the pages: the page asks for the internal number of the company's bank account, and no page shows that number. (FR-HRM-PAY-23; build session)
4. Approved overtime, lateness deductions, hours of unpaid leave, unpaid absence and leave paid out reach the pay only if the salary has a line whose formula uses them. If that line is missing, payroll pays or deducts nothing and gives no warning. (FR-HRM-PAY-07; build session)
5. Whether a pay part counts for tax is a word somebody types by hand (for example taxable). If it is missing or misspelt, or a salary has no income tax line at all, no tax is taken and nobody is warned. (FR-HRM-PAY-02; build session)
6. Pay groups paid weekly, every two weeks or twice a month can be set up, but monthly amounts are not divided: with the Pakistan values the full monthly old-age contribution is taken in every pay period, and nobody is warned. (FR-HRM-PAY-01; build session)
7. HR cannot record where an employee works, their cost centre or the expected end date on any page or import file. Without the work location the provincial social security cannot be worked out and that employee's pay stays incomplete. (FR-HRM-EMP-02; build session)
8. Nobody can create a loan or advance type on the pages: the pay component for the instalments and the loan policy are required, but the form shows both as empty fields that cannot be filled in. A new customer therefore cannot use loans. (FR-HRM-LON-01; build session)
9. Employees cannot be paid back for expense claims through the pages: each expense category needs a pay component, but the form shows that field empty and does not let anybody fill it in. (FR-HRM-EXP-05; build session)
10. HR cannot set up an insurance plan with a deduction from pay: the list of pay components stays empty for the HR role, and no other role may create plans. An employee is told to add receipts to a medical claim, but no page has a place for them, so HR decides without seeing proof. (FR-HRM-CMP-05; build session)
11. If one of the people chosen has leave, a weekly day off or a holiday before the due date, the page for giving out a task breaks with an error and the task cannot be given out. There is also no warning about shift hours. (FR-HRM-TFA-10; build session)
12. No letter can state a salary: the salary certificate says the salary is on an "attached statement" that does not exist, and offer, appointment and increment letters carry no amount. Nobody can add it, because the letter designer offers no salary field. (FR-HRM-DOC-04; build session)
13. HR cannot enter a headcount budget (approved number of posts per unit): the unit is required, but the form does not let anybody choose one. (FR-HRM-POS-01; build session)
14. HR cannot start the preview of the leave year-end: the button needs a right the HR role does not have. (FR-HRM-LVE-11; build session (repair of the leave chapter, under way))
15. My leave, the leave account and the report can show different balances for the same person when leave lies in the future. Leave in hours is shown as part of a day to approvers and in reports. Month columns of the leave report are headed with a day instead of the month. HR can open the leave account only of the first 20 employees by number; the search box sends what is typed but the server ignores it. So opening balances, corrections and taking back an entry are impossible for everybody else on the pages. (FR-HRM-LVE-10; build session (repair of the leave chapter, under way))
16. Somebody hired, or put into a pay group, after a month was locked is not paid for that month automatically. Payroll names the person and the month in every run, and payroll pays it by hand; a person who left before the next run is named only when the salary is entered. (FR-HRM-PAY-06; payroll and tax professional, then build session)
17. Income tax is worked out with Pakistan values that no professional has checked, and there are no worked examples to compare with. (FR-HRM-PAY-17; payroll and tax professional)
18. The rates for old-age benefits, social security and the company funds are unchecked drafts, and some values are empty, for example social security in Islamabad. (FR-HRM-PAY-20; payroll and tax professional)
19. No official layout for tax returns, contribution statements, statutory forms or tax certificates is delivered, so they are made outside the program. (FR-HRM-CPL-02; payroll and tax professional)
20. The penetration test by an independent firm has not been ordered or done. (NFR-05; outside security tester)
21. About half of the Urdu texts (roughly 12,600 of 23,800) have not been read by a native reviewer yet. (NFR-13; Urdu reviewer)
22. Speed, memory and battery were never measured on a real cheap phone, and the oldest Android version we support is only a placeholder. (FR-HRM-MOB-05; tester with a real low-end phone; product owner names the phone and the oldest Android version)

## Not built (2)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-HRM-LND-07 (must) | The program does not suggest courses to a person from the gaps in the last review or from missing skills. The old list said this was finished. | Release 1.3 | R-1476; 2026-12-19-S1.73cd.md; read again 2026-12-28 |
| FR-HRM-TFA-60 (must) | There is no AI assistant, so no task data can reach one. Nothing has to be built now; the rule applies when an assistant is added. | Release 1.3 | R-2503; R-2305; read again 2026-12-28 |

## Partly built (160)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-ADM-DAT-09 (must) | The copy of all data (for example for a customer who leaves) does not hold the attached files, such as contracts and identity papers, nor filled-in forms. | build session | 2026-12-22-S1.74b2-DAT-09.md; read again 2026-12-28 |
| FR-ADM-INT-03 (must) | The page of connections is there, but it holds no connection to a bank, a tax portal or an e-invoicing service. | product owner | R-2077; read again 2026-12-28 |
| FR-ADM-LOC-03 (must) | Exchange rates do not come from a rates service by themselves; by hand or from a file they do. | product owner | R-2081; read again 2026-12-28 |
| FR-ADM-LOC-05 (must) | The way times, addresses and names of people are written cannot be set per company, and nobody can set date or number style for themselves on a page. | build session | R-2643; read again 2026-12-28 |
| FR-ADM-NAV-03 (must) | Only roles, groups, users and settings show who changed them and have a history. Option lists, custom fields, number series, approval routes, letter templates, message texts, switches, data scopes and conflict rules show neither who changed them last nor when; the administrator must search the change log. | build session | read again 2026-12-28 |
| FR-ADM-ONB-03 (must) | The readiness list for "Human resources and payroll" is empty: nothing says that shifts, leave types, policies, pay groups or approvers are still missing, and going live is one click without any check. | build session | R-339; read again 2026-12-28 |
| FR-ADM-OPS-05 (must) | The system health page does not name slow database queries. | Release 1.3 | CR-072; read again 2026-12-28 |
| FR-ADM-ORG-01 (must) | Tax and registration numbers of a company are not checked for their form, so a mistyped number is accepted. A currency for the whole group of companies cannot be set. | build session | read again 2026-12-28 |
| FR-ADM-ORG-04 (must) | A customer cannot add its own kind of organisation structure beside the three that ship, and extra reporting lines between units have no page. | Release 1.3 | R-2308; read again 2026-12-28 |
| FR-ADM-ORG-05 (must) | The dates of a financial period cannot be changed and a wrongly made year cannot be removed. Periods are opened and closed for everything at once, without a checklist, and the page does not show who closed one. | build session | R-1705; R-2946; read again 2026-12-28 |
| FR-ADM-PLT-02 (must) | The page that sets up a new customer has no choice of packs, so the Pakistan pack must be installed afterwards by the customer's administrator or by command. | build session | read again 2026-12-28 |
| FR-ADM-PLT-03 (must) | On the vendor's page a customer can be given more users, a new end date or an add-on, but not a further part of HR (such as payroll, recruitment or field tasks) or a country pack. That needs a file written by hand and a command. | build session | read again 2026-12-28 |
| FR-ADM-PLT-11 (must) | A customer who leaves cannot be closed or deleted: there is no step with approval, waiting time and check for a legal hold. Moving a customer to other servers is done by command only. | build session | CR-073; R-1257; read again 2026-12-28 |
| FR-ADM-PLT-12 (must) | A customer with its own server cannot install an update from a page; its IT does it with the installer. | build session | R-1514; 2026-12-26-S1.74d3.md; read again 2026-12-28 |
| FR-ADM-ROL-08 (must) | A rule against a dangerous combination is made from two single rights; it cannot be written as "role A together with role B". | build session | R-847; read again 2026-12-28 |
| FR-ADM-USR-10 (must) | People cannot set their own time zone or calendar, and cannot make a personal key for the programming interface. | build session | R-2643; read again 2026-12-28 |
| FR-ADM-UXA-07 (must) | Help is one page for administrators in English and Urdu with a first tour. A page does not open the help that belongs to it, HR, payroll and managers have no help, and there is no Arabic. | Release 1.3 | R-2503; FR-ADM-NAV-08; CR-084; R-2084; read again 2026-12-28 |
| FR-HRM-ATT-01 (must) | A list of punches from a file (for example from a clock machine that is not connected) cannot be loaded; there is no page and no import for it. | build session | R-1992; R-873; CR-088; read again 2026-12-28 |
| FR-HRM-ATT-06 (must) | HR cannot create a split shift (for example 8 to 12 and 16 to 20): the shift page has no place to enter its two parts, and the program then refuses the shift. | build session | read again 2026-12-28 |
| FR-HRM-ATT-15 (must) | The page of optional holidays does not mark dates that are not certain yet. The last day to choose an optional holiday follows world time, not the company's day. | build session (repair of the leave chapter, under way) | leave test cases D20, D25 |
| FR-HRM-ATT-19 (must) | There is no overtime report. HR cannot list who worked, claimed or was granted overtime, nor whose overtime nobody has claimed; it can only be looked up person by person. | build session | R-310; R-314; read again 2026-12-28 |
| FR-HRM-ATT-24 (must) | An attendance site cannot be given its own administrators on the page. Who may manage sites follows from the role and the companies or places the role covers. | build session | R-797; read again 2026-12-28 |
| FR-HRM-ATT-31 (must) | A site cannot be found by typing its address on the map, because no address service is connected. The point is set by a click, by typed coordinates or from a map file. | product owner (choose and pay for an address service), then build session | R-802; R-2305; read again 2026-12-28 |
| FR-HRM-ATT-45 (must) | Check-in, check-out and the start and end of a break can be recorded; a company cannot add further kinds of its own. | build session | read again 2026-12-28 |
| FR-HRM-ATT-55 (must) | Exceptions cannot be closed automatically by a rule, and a punch at another site of the company is only shown as "outside", not as "wrong work place". Missing, late and early punches have no severity or own reviewer. | build session | R-884; R-878; 2026-12-14-S1.64c.md; read again 2026-12-28 |
| FR-HRM-ATT-58 (must) | An approver is not reminded before the time limit of a request ends. After the limit it goes to the next person, and nothing is ever approved by itself. | Release 1.3 | FR-KRN-WFL-06; R-1991; CR-083; read again 2026-12-28 |
| FR-HRM-ATT-67 (must) | The live attendance page does not show how many exceptions and approvals are waiting. It splits the numbers by department and place, but not by branch or company. | build session | R-984; read again 2026-12-28 |
| FR-HRM-ATT-70 (must) | There is no photo with a punch, so none can be shown; everything else about a punch is shown. | Release 1.3 | R-1992; R-873; 2026-12-14-S1.64b.md; read again 2026-12-28 |
| FR-HRM-ATT-75 (must) | On the phone a manager sees who is present today, but not the map of punches; senior managers see only numbers per site. | build session | R-1582; R-1576; 2026-12-19-S1.69d.md; read again 2026-12-28 |
| FR-HRM-CMP-02 (must) | HR cannot say on the page who takes part in a round of raises: every round is for everyone with that pay part. Suggested percentages by rating and the link to a performance review cannot be entered either. | build session | FR-HRM-PRF-09; 2026-12-27-S1.97.md; R-459; read again 2026-12-28 |
| FR-HRM-CMP-03 (must) | Fixed allowances have no upper limit and no proof requirement: nothing checks a housing or fuel allowance against a maximum or asks for a paper. Giving them by grade is only a note; any structure can be given to anybody. | product owner | R-283; CR-100; read again 2026-12-28 |
| FR-HRM-CMP-04 (must) | A loan against the provident fund is not possible. HR can only pay out a withdrawal. | product owner | R-467; read again 2026-12-28 |
| FR-HRM-CMP-05 (must) | HR cannot set up an insurance plan with a deduction from pay: the list of pay components stays empty for the HR role, and no other role may create plans. An employee is told to add receipts to a medical claim, but no page has a place for them, so HR decides without seeing proof. | build session | R-188; R-2944; read again 2026-12-28 |
| FR-HRM-CPL-03 (must) | The risk page says "Nothing found" for pay below the minimum wage and for missing tax numbers also when these checks are switched off, and they are off when the product is delivered. It also says so before a payroll run was checked. | build session | R-245; read again 2026-12-28 |
| FR-HRM-DOC-04 (must) | No letter can state a salary: the salary certificate says the salary is on an "attached statement" that does not exist, and offer, appointment and increment letters carry no amount. Nobody can add it, because the letter designer offers no salary field. | build session | R-129; read again 2026-12-28 |
| FR-HRM-EMP-01 (must) | Employee records have no section for skills; HR can only note them as a certification, a language or a field of their own. | build session | R-1476; read again 2026-12-28 |
| FR-HRM-EMP-02 (must) | HR cannot record where an employee works, their cost centre or the expected end date on any page or import file. Without the work location the provincial social security cannot be worked out and that employee's pay stays incomplete. | build session | read again 2026-12-28 |
| FR-HRM-EMP-05 (must) | HR cannot record an employee's nationality on the web, and domicile can be kept only as a document. Saudi and US identity numbers cannot be entered. | build session | R-2503; R-261; R-371; read again 2026-12-28 |
| FR-HRM-EMP-06 (must) | On the web HR cannot split a salary over two accounts by percentage or amount: every account is saved as "everything", so a second one is refused. | build session | read again 2026-12-28 |
| FR-HRM-EMP-12 (must) | Changing anything but the pay group for many people at once (unit, manager, grade, work location) works only on an old page where HR must type internal numbers of every record. | build session | R-2595; 2026-12-26-S1.87b.md; FR-HRM-EMP-12; read again 2026-12-28 |
| FR-HRM-EMP-18 (must) | When a bank account already belongs to somebody else (for example a married couple), HR gets a refusal on the bank page and cannot say "this is a different person" or send it for review. | build session | read again 2026-12-28 |
| FR-HRM-ERL-01 (must) | Built and tested, but no customer can start to use it: no ready-made role may set up kinds of case or open one, and nobody can give these rights (see FR-HRM-ERL-02). | product owner, then build session | R-3258; tried on a running system 2026-12-28 |
| FR-HRM-ERL-02 (must) | No customer can use employee-relations cases at all: no shipped role may set up kinds of case, open a case or audit them, and an administrator may not put a right into a role that they do not hold themselves. So disciplinary cases, grievances and anonymous reports cannot be started. | build session; product owner names who should hold the new roles | R-3258; tried on a running system 2026-12-28 |
| FR-HRM-ERL-03 (must) | Built and tested, but no customer can start to use it: no ready-made role may set up kinds of case or open one, and nobody can give these rights (see FR-HRM-ERL-02). | product owner, then build session | R-3258; tried on a running system 2026-12-28 |
| FR-HRM-ERL-07 (must) | Announcements and polls can be aimed at a company, department, place, grade or kind of employee, but not at a role (for example all managers). | build session | 2026-12-19-S1.72c2.md; read again 2026-12-28 |
| FR-HRM-EXP-02 (must) | Receipts are not read by the program to fill in amounts, and a claim cannot be made on the phone. Claims with receipts are made on the web. | Release 1.3 | R-1222; R-183; read again 2026-12-28 |
| FR-HRM-EXP-05 (must) | Employees cannot be paid back for expense claims through the pages: each expense category needs a pay component, but the form shows that field empty and does not let anybody fill it in. | build session | R-3256; read 2026-12-28 |
| FR-HRM-LON-01 (must) | Nobody can create a loan or advance type on the pages: the pay component for the instalments and the loan policy are required, but the form shows both as empty fields that cannot be filled in. A new customer therefore cannot use loans. | build session | R-3256; read again 2026-12-28 |
| FR-HRM-LVE-03 (must) | The page of leave rules shows internal program words. Kinds of leave a person cannot take (for example maternity leave for a man) are still offered. | build session (repair of the leave chapter, under way) | leave test cases D12, D19 |
| FR-HRM-LVE-04 (must) | Leave in hours is shown as part of a day to approvers and in reports. The refusal for short notice does not say how many days of notice are needed. A leave request cannot be saved as a draft on the page. | build session (repair of the leave chapter, under way) | leave test cases D7, D14, D23 |
| FR-HRM-LVE-05 (must) | The approval page does not show the reason the employee gave. The notice to the manager does not say whose request it is. When HR applies for somebody, the list shows employee numbers without names. | build session (repair of the leave chapter, under way) | leave test cases D13, D16, D18 |
| FR-HRM-LVE-06 (must) | Approved leave cannot be changed to days that overlap the old ones, for example made one day longer. When approved leave is changed, the balance shown beforehand still counts the old days. A request that was sent back does not show this on the person's list, and the button to end it does not work. On the phone the reason for cancelling leave is called optional but is required. | build session (repair of the leave chapter, under way) | leave test cases D2, D3, D4, D17 |
| FR-HRM-LVE-09 (must) | Somebody refused because of a blocked period is not told the reason. A blocked period whose last day lies before its first day is not refused clearly. | build session (repair of the leave chapter, under way) | leave test cases D11, D26 |
| FR-HRM-LVE-10 (must) | My leave, the leave account and the report can show different balances for the same person when leave lies in the future. Leave in hours is shown as part of a day to approvers and in reports. Month columns of the leave report are headed with a day instead of the month. HR can open the leave account only of the first 20 employees by number; the search box sends what is typed but the server ignores it. So opening balances, corrections and taking back an entry are impossible for everybody else on the pages. | build session (repair of the leave chapter, under way) | leave test cases D5, D7, D21 |
| FR-HRM-LVE-11 (must) | HR cannot start the preview of the leave year-end: the button needs a right the HR role does not have. | build session (repair of the leave chapter, under way) | leave test cases D1 |
| FR-HRM-LVE-12 (must) | The Pakistan package brings no kinds of leave to start with. | build session (repair of the leave chapter, under way) | leave test cases D6 |
| FR-HRM-LVE-15 (must) | The home page of a manager has no tile for who is away today. | build session (repair of the leave chapter, under way) | leave test cases D22 |
| FR-HRM-LVE-16 (must) | When a file of a forbidden kind is refused, the page also says that the request was sent. The help text names other kinds of file than the setting allows. | build session (repair of the leave chapter, under way) | leave test cases D9, D15 |
| FR-HRM-MOB-101 (must) | A file or photo cannot be added to an HR request or a helpdesk ticket, neither on the phone nor on the web. | build session | R-1665; 2026-12-22-S1.71a.md; read again 2026-12-28 |
| FR-HRM-MOB-141 (must) | The phone's staff directory shows people with title, unit and work contacts, but not who reports to whom, no organisation chart and nothing about departments or offices. | build session | R-1665; 2026-12-22-S1.71a.md; read again 2026-12-28 |
| FR-HRM-MOB-29 (must) | The program does not notice when one account signs in from two far-apart places within a short time. | build session | R-643; 2026-12-13-S1.61a.md; read again 2026-12-28 |
| FR-HRM-MOB-30 (must) | The home screen has no card for company announcements and none for the state of one's HR requests. The payslip card does not work (see the separate line). | build session | R-2203; R-2747; read again 2026-12-28 |
| FR-HRM-MOB-51 (must) | On the phone the reason for cancelling leave is called optional but is required. | build session (repair of the leave chapter, under way) | leave test cases D17 |
| FR-HRM-MOB-62 (must) | An employee cannot ask for a change of their own bank account, neither on the phone nor on the web; HR or payroll must type it. | build session | R-372; R-1112; 2026-12-15-S1.68c.md; R-395; read again 2026-12-28 |
| FR-HRM-MOB-80 (must) | With the Employee role as it ships, a person does not see their salary history on the phone; the page says it is not available. Everything else asked for is there. | build session | R-1211; read again 2026-12-28 |
| FR-HRM-MSEC-01 (must) | A company cannot tie the app to its own server certificate; the usual check of certificates works. | Release 1.3 | R-2313; 2026-12-14-S1.65b.md; read again 2026-12-28 |
| FR-HRM-MSEC-14 (must) | The rules for fingerprint, manipulated phones and new phones hold for the whole customer; they cannot differ by company or role. Screenshots are always blocked and nobody can allow them. | build session | R-2314; R-861; R-635; read again 2026-12-28 |
| FR-HRM-MSEC-18 (must) | The register of why locations are collected is one list for the whole customer; a customer with companies in two countries cannot keep one per country. | build session | R-977; read again 2026-12-28 |
| FR-HRM-MUX-03 (must) | Approving something takes four taps from home, not two: the approvals button opens today's team, then the approvals tab, then the request. Check-in, leave and tasks need one or two taps. | build session | R-2234; read again 2026-12-28 |
| FR-HRM-MUX-07 (must) | Arabic is not available in the program or the app, and the app shows no Islamic (Hijri) dates. | Release 1.3 | R-921; CR-084; R-2503; 2026-12-14-S1.65c.md; read again 2026-12-28 |
| FR-HRM-MUX-08 (must) | The page that shows what waits to be sent names each item with an internal code in English letters instead of 'Check-in' or 'Leave request', also in Urdu. | build session | read again 2026-12-28 |
| FR-HRM-MUX-12 (must) | On the phone nobody can choose which kinds of alerts they get, and there is no help link: the server offers neither. | build session | R-912; read again 2026-12-28 |
| FR-HRM-NTF-01 (must) | An administrator cannot choose, event by event, how the shipped messages reach people: they always come in the program and by e-mail. | product owner (choose an SMS provider), then build session | CR-009; R-858; R-2305; read again 2026-12-28 |
| FR-HRM-NTF-02 (must) | Nobody is reminded to check in or out, a missing check-out raises no message, and nobody is told when a check-in is accepted or refused later. | build session | read again 2026-12-28 |
| FR-HRM-NTF-04 (must) | A person can switch off only e-mails; phone alerts cannot be switched off by kind and also arrive in the quiet hours. Nearly all HR messages are one single group, so switching off training mails also switches off mails about payslips. | build session | R-717; R-912; read again 2026-12-28 |
| FR-HRM-OFF-03 (must) | What was done without a connection is sent only while the app is open: at opening, by button, or every five minutes. When the connection returns and the app is closed, a check-in waits until the person opens the app again. | build session | read again 2026-12-28 |
| FR-HRM-OFF-09 (must) | The number of failed attempts after which the phone tells the person that sending keeps failing is always three; a company cannot change it. | build session | 2026-12-14-S1.65c.md; read again 2026-12-28 |
| FR-HRM-ONB-01 (must) | The shipped HR role cannot choose who does the tasks of HR, IT, administration, finance or a department in a checklist template, because the list of roles stays empty for it. A template can be limited on the page only by employee type, not by location or job. | build session | read again 2026-12-28 |
| FR-HRM-PAY-01 (must) | Pay groups paid weekly, every two weeks or twice a month can be set up, but monthly amounts are not divided: with the Pakistan values the full monthly old-age contribution is taken in every pay period, and nobody is warned. | build session | R-3257; read again 2026-12-28 |
| FR-HRM-PAY-02 (must) | Whether a pay part counts for tax is a word somebody types by hand (for example taxable). If it is missing or misspelt, or a salary has no income tax line at all, no tax is taken and nobody is warned. | build session | R-3257; R-415; read again 2026-12-28 |
| FR-HRM-PAY-06 (must) | Somebody hired, or put into a pay group, after a month was locked is not paid for that month automatically. Payroll names the person and the month in every run, and payroll pays it by hand; a person who left before the next run is named only when the salary is entered. | payroll and tax professional, then build session | R-2421; R-2547; 2026-12-26-S1.86.md; R-441; read again 2026-12-28 |
| FR-HRM-PAY-07 (must) | Approved overtime, lateness deductions, hours of unpaid leave, unpaid absence and leave paid out reach the pay only if the salary has a line whose formula uses them. If that line is missing, payroll pays or deducts nothing and gives no warning. | build session | R-3257; read again 2026-12-28 |
| FR-HRM-PAY-23 (must) | Payroll cannot make a bank payment file from the pages: the page asks for the internal number of the company's bank account, and no page shows that number. | build session | R-177; R-178; read again 2026-12-28 |
| FR-HRM-PAY-28 (must) | A payslip is e-mailed as a notice with a link to sign in, not as a password-protected file attached to the e-mail. People without a sign-in get no e-mail. | product owner | R-381; R-127; R-386; read again 2026-12-28 |
| FR-HRM-PAY-36 (must) | On the what-if page payroll can try a general raise, a new rule and people joining or leaving, but not a proposed salary for one person or a changed pay component. | build session | 2026-12-15-S1.75a.md; read again 2026-12-28 |
| FR-HRM-PAY-37 (must) | Somebody paid in another currency whose pay counts for tax or contributions cannot be calculated; payroll stops that person and says why. | payroll and tax professional | R-2057; R-2066; 2026-12-25-S1.75b.md; read again 2026-12-28 |
| FR-HRM-PAY-39 (must) | Pay records are kept, protected and logged, but old ones are not moved to an archive, and the country package gives no legal period for keeping them. | product owner | R-1340; 2026-12-15-S1.75a.md; read again 2026-12-28 |
| FR-HRM-POL-04 (must) | The Pakistan package brings no leave entitlements, working-time limits, overtime rates or official forms; every customer types these rules in. | payroll and tax professional (rules and official layouts); then build session | R-002; R-261; R-471; R-472; read again 2026-12-28 |
| FR-HRM-POL-05 (must) | When a new country pack is installed, its policies start at once; the administrator cannot choose a later date. Seeing beforehand which employees' results would change has no page either. | build session | R-962; R-2308; 2026-12-14-S1.73a.md; CR-159; read again 2026-12-28 |
| FR-HRM-POS-01 (must) | HR cannot enter a headcount budget (approved number of posts per unit): the unit is required, but the form does not let anybody choose one. | build session | R-3256; read 2026-12-28 |
| FR-HRM-POS-02 (must) | A position's cost centre cannot be entered or seen on its page. | build session | read again 2026-12-28 |
| FR-HRM-POS-05 (must) | The reorganisation page holds only one step: a second replaces the first. Splitting a post or moving people must be typed as program text, and the effect is shown as program text. | build session | 2026-12-15-S1.73a-2.md; FR-HRM-POS-05; R-2595; R-959; read again 2026-12-28 |
| FR-HRM-PRV-05 (must) | One kind of security alert it asks for is not built yet; details with the coordinator (R-2640). | build session | R-2640 |
| FR-HRM-PRV-06 (must) | One step after a change depends on HR remembering it; details with the coordinator (R-2640). | build session | R-2640 |
| FR-HRM-PRV-08 (must) | The register covers location data only, does not name the events at which data is taken, and HR cannot add a line of their own. | build session | R-977; read again 2026-12-28 |
| FR-HRM-PRV-12 (must) | The database stays in the customer's region, but files and backups go to one store per installation and nothing checks where that is. | product owner | R-575; read again 2026-12-28 |
| FR-HRM-REC-01 (must) | On the page a hiring request can name only the department, title and number of people, not the position, the grade, the place or the date needed. A company that plans by positions (or by grade) therefore gets "no budget" for every request and must have each approved as an exception. | build session | read again 2026-12-28 |
| FR-HRM-REC-02 (must) | A recruiter cannot choose a template for a job advert, a company cannot write its own template, and the advert page does not show the company's own extra fields. Job boards can only pick up a file with the open jobs; no board is connected directly. | build session | R-703; R-1184; R-1189; 2026-12-15-S1.66d.md; read again 2026-12-28 |
| FR-HRM-REC-03 (must) | A company cannot write an introduction or arrange its careers page; it gets a fixed page with its logo and the list of jobs. The filters for place and kind of job stay empty, because the hiring request does not ask for them. | build session | read again 2026-12-28 |
| FR-HRM-REC-10 (must) | A company cannot put its own wording into an offer letter: every offer carries the short standard text, always in English, and the recruiter must type the code of each pay item by hand. The candidate accepts on a secure page; there is no PDF letter and no certified signature. | build session | R-1172; R-1174; R-1184; R-2308; read again 2026-12-28 |
| FR-HRM-ROL-01 (must) | Somebody who holds only the ready-made roles for employees, managers, HR, payroll or finance sees no messages in the program (no bell, no list, no choice of e-mails, also not on the phone) and cannot save any list or report as a file. The administrator must give the role "Business User" as well, and nothing says so. | build session | R-3254; tried on a running system 2026-12-28 |
| FR-HRM-RPT-03 (must) | On the six HR reports "Save this report as my view" says that it saved, but no page lists or opens the saved view, so it is lost for the person. All other reports have no such button. | build session | R-623; R-1581; 2026-12-19-S1.69d.md; read again 2026-12-28 |
| FR-HRM-RPT-05 (must) | HR cannot save a leave report as a file (the same cause as the missing rights of the ready-made roles). | build session (repair of the leave chapter, under way) | leave test cases D8 |
| FR-HRM-RPT-07 (must) | The report on the use of the phone app gives one figure for all companies together, not per company. | build session | R-1582; 2026-12-19-S1.69d.md; read again 2026-12-28 |
| FR-HRM-RPT-08 (must) | Senior managers do not see who will be available next week, who works remotely today, or a comparison with a target. | build session | R-1574; 2026-12-19-S1.69d.md; read again 2026-12-28 |
| FR-HRM-SSP-01 (must) | An employee cannot open the organisation chart; the staff directory shows no manager either. | build session | R-1665; read again 2026-12-28 |
| FR-HRM-SSP-02 (must) | The manager's page shows no birthdays, although the product owner ruled that they be shown (day and month, own team and unit, can be switched off). | build session | R-378; R-397; read again 2026-12-28 |
| FR-HRM-SSP-08 (must) | A person cannot switch on Hijri dates beside the ordinary dates on their own pages (they show only for holidays). Arabic is not offered. | build session | R-379; CR-084; read again 2026-12-28 |
| FR-HRM-SSP-10 (must) | On the phone a company can switch off only the role workspaces and the directory; the other self-service functions can be switched off for the web only. | build session | R-396; read again 2026-12-28 |
| FR-HRM-TFA-03 (must) | The page for a new task has no start date, no project and no business activity. The task page on the web does not show in which place or department the work is. | build session | read again 2026-12-28 |
| FR-HRM-TFA-08 (must) | Tasks that repeat by themselves (every day, week or month) cannot be set up. Line managers, who give out most tasks, cannot pick a template; only HR can. | build session | read again 2026-12-28 |
| FR-HRM-TFA-13 (must) | The people who get a task are told at once; the reviewer is told only when the work is handed in. | build session | R-1050; R-1004; read again 2026-12-28 |
| FR-HRM-TFA-37 (must) | Which moments of the work take a position is set per kind of task only; the page for one task has no choice of its own, and the four moments are fixed. | build session | R-996; read again 2026-12-28 |
| FR-HRM-TFA-55 (must) | No task report shows how completion develops from month to month. The report on how long reviews take shows an internal number instead of the reviewer's name. | build session | read again 2026-12-28 |
| FR-HRM-TFA-65 (must) | Fields a company adds to tasks are neither shown nor asked for on the task pages. If such a field is made compulsory, nobody can create a task on the web any more. | build session | 2026-12-14-S1.67a.md; read again 2026-12-28 |
| FR-HRM-WFP-01 (must) | A line of a headcount plan cannot be linked to a vacancy request on the page. | build session | 2026-12-23-S1.73e.md; R-1763; read again 2026-12-28 |
| FR-HRM-WFP-02 (must) | When naming a successor, HR must type the internal code of the readiness rating; the list to choose from is readable only by the tenant administrator, and no rating is there until the administrator makes some. | build session | R-1761; R-1483; 2026-12-23-S1.73e.md; read again 2026-12-28 |
| FR-HRM-WSP-01 (must) | On the page "My team" a manager does not see who works remotely today; approved work from home shows only as "on duty". The separate attendance dashboard does list the people who checked in remotely with the phone. | build session | R-894; R-984; read again 2026-12-28 |
| FR-HRM-WSP-05 (must) | An approver is told once of a new request and hears of it again only when it is passed on as overdue; there is no reminder in between. | build session | FR-KRN-WFL-06; R-1991; CR-083; read again 2026-12-28 |
| FR-HRM-WSP-09 (must) | The team page of a manager does not show the team's field tasks or which are overdue. The manager finds them on the separate Tasks page. | build session | R-903; R-1137; 2026-12-14-S1.69ab.md; read again 2026-12-28 |
| FR-HRM-WSP-20 (must) | An employee cannot attach a proof to a change of address, family or marital status. The HR list therefore always says "proof missing" for these, and HR has nothing to check before approving. | build session | R-900; read again 2026-12-28 |
| FR-HRM-WSP-27 (must) | All the figures are there, but a company cannot choose which of them the dashboard shows or in which order. | build session | R-1391; read again 2026-12-28 |
| FR-KRN-CFG-01 (must) | A pack that brings a connection to another system cannot be made. Packs also cannot bring kinds of identity numbers, number series or who a policy applies to; an administrator sets those by hand. | build session | R-261; R-371; read again 2026-12-28 |
| FR-KRN-DOC-05 (must) | Letters and other documents cannot be made as Word files, only as PDF or web page. | build session | read again 2026-12-28 |
| FR-KRN-ENT-01 (must) | A licence cannot be tied to one server. | build session | read again 2026-12-28 |
| FR-KRN-IAM-02 (must) | A hardware security key cannot be used as second sign-in step. The second step can be demanded of everybody or of all powerful roles, but on no page of one chosen role or person. | product owner | CR-009; read again 2026-12-28 |
| FR-KRN-IAM-12 (must) | On the page, access can be limited by company, branch, unit, team or own records, but not by a property such as grade or kind of employee; that works only through the programming interface. | build session | read again 2026-12-28 |
| FR-KRN-IAM-15 (must) | The rule "one person must not do both" is checked when a role is given and when something is approved, not at any other step. A rule always counts for all companies. | build session | R-847; read again 2026-12-28 |
| FR-KRN-INT-03 (must) | Files in the formats JSON and XML can be neither imported nor chosen for an export; CSV and Excel work. | build session | CR-072; read again 2026-12-28 |
| FR-KRN-INT-05 (must) | The way to connect other systems is there, but no connection to a bank, a tax portal, an e-invoicing service or an SMS sender. | product owner | R-2077; read again 2026-12-28 |
| FR-KRN-LOC-01 (must) | Arabic is not available; the program speaks English and Urdu. | Release 1.3 | read again 2026-12-28 |
| FR-KRN-LOC-02 (must) | A person cannot choose their own time zone, date style or first day of the week. | build session | R-379; R-2643; 2026-12-27-S1.95.md; read again 2026-12-28 |
| FR-KRN-LOC-04 (must) | Exchange rates do not arrive by themselves from a bank or a rates service; they are typed in or read from a file. | product owner | R-1708; R-2081; 2026-12-25-S1.74d1.md; read again 2026-12-28 |
| FR-KRN-MET-01 (must) | A customer cannot add fields of the kinds money, date with time, file, formula or link to another record, and cannot make a field appear or become compulsory only in certain cases. Fields that name a user or an employee can be added but not filled in on any page. | build session | CR-071; read again 2026-12-28 |
| FR-KRN-MET-02 (must) | Fields a customer adds do not appear in the standard reports, cannot be filled from an import file and cannot be used in an approval route. | build session | R-217; read again 2026-12-28 |
| FR-KRN-MET-30 (must) | Only field tasks have states a customer can tighten, and there is no page for it. | Release 1.3 | R-2308; R-1717; read again 2026-12-28 |
| FR-KRN-NTF-01 (must) | Messages and sign-in codes by SMS, and messages by WhatsApp, do not exist. | product owner | 2026-12-14-S1.65b.md; R-858; read again 2026-12-28 |
| FR-KRN-NTF-04 (must) | Alerts on the phone cannot be switched off by group, and they also arrive during the quiet hours a person has set. | build session | read again 2026-12-28 |
| FR-KRN-TEN-01 (must) | The list of customers knows the states "being closed" and "deleted", but nobody can put a customer into them. | build session | CR-073; read again 2026-12-28 |
| FR-KRN-WFL-11 (must) | An approval route can send a message or an event by itself, but it cannot fill in a field, make a document or start a background job. | build session | R-1716; read again 2026-12-28 |
| FR-XM-29 (must) | Open field tasks of a leaver do not hold up the final settlement. They are marked for handing over only on the day after the person has left. | build session | R-1005; read again 2026-12-28 |
| FR-XM-30 (must) | Carried-over days with a last day lose that day when a person moves to another company. | build session (repair of the leave chapter, under way) | leave test cases D10 |
| FR-XM-32 (must) | There is no single report per period of all decisions where a rule was overridden (a payroll warning accepted, a locked payroll reopened, a payslip reversed). An administrator must look up one kind of event at a time and know its internal name. | build session | R-246; read again 2026-12-28 |
| GHR-02 (must) | Two points of this rule wait for a ruling; details with the coordinator (R-2640). | product owner | R-2640 |
| NFR-01 (must) | The speed test was not repeated on the finished program. At the last one some payroll and attendance pages and the managers' overview took 2.3 to 5.6 seconds with 50,000 employees; the target is 2. | build session | R-598; R-573; 2026-12-16-S1.69c.md; R-076; read again 2026-12-28 |
| NFR-09 (must) | While one large customer runs its payroll, another customer on the same machine gets answers about twice as slowly; the target is at most 1.5 times. It has never been measured on real servers. | hosting | R-528; read again 2026-12-28 |
| NFR-17 (must) | Losing no more than 15 minutes of data after a crash depends on how the servers are backed up; the program itself makes only one backup per customer whenever it is told to. | hosting | R-542; read again 2026-12-28 |
| FR-HRM-API-11 (should) | Partners who want to connect their own programs get no description of the interface, no examples and no list of errors. | build session | read again 2026-12-28 |
| FR-HRM-ATT-28 (should) | When making a roster on the page, HR cannot say at which site a person works on a given day. | build session | 2026-12-14-S1.64a.md; R-806; R-799; read again 2026-12-28 |
| FR-HRM-ATT-61 (should) | The list of attendance exceptions cannot be filtered by place or team, and it has no way to decide many at once. Deciding several at once works only in the general approvals list, after an administrator has switched it on. | build session | R-875; R-890; read again 2026-12-28 |
| FR-HRM-EMP-14 (should) | On the web nobody can add or see an employee's photo, so an ID card has a photo only when the employee sent one from the phone app. The QR code on the card opens a bare answer, not a page. | build session; QR page Release 1.3 | R-2308; read again 2026-12-28 |
| FR-HRM-MOB-110 (should) | An employee cannot recommend somebody from outside for an open job. | build session | R-1326; read again 2026-12-28 |
| FR-HRM-MOB-120 (should) | On the phone a person cannot open the file of a certificate, and there are no learning files, only a link to the course. | build session | R-1492; 2026-12-16-S1.71b.md; read again 2026-12-28 |
| FR-HRM-MOB-130 (should) | On the phone nobody can give or read feedback or see their improvement plan; both have pages on the web. | build session | R-1495; 2026-12-16-S1.71b.md; read again 2026-12-28 |
| FR-HRM-MOB-32 (should) | A person cannot put the cards of their own home screen in another order. An administrator now can, per role. | build session | R-2232; 2026-12-27-S1.91.md; read again 2026-12-28 |
| FR-HRM-NTF-10 (should) | Reminders to check in or out and reminders of waiting approvals do not exist, so they cannot be scheduled. Of the reminders that exist only those for field tasks wait while a person is on leave. | build session | read again 2026-12-28 |
| FR-HRM-NTF-12 (should) | People cannot get one summary message instead of many single ones. | Release 1.3 | R-2503; FR-KRN-NTF-06; read again 2026-12-28 |
| FR-HRM-OFF-15 (should) | How much the phone keeps can be set per company only for attendance months and a few others, not for tasks and not per role. | build session | R-726; 2026-12-13-S1.61b.md; read again 2026-12-28 |
| FR-HRM-POL-01 (should) | A customer cannot invent a new kind of policy. Rules for benefits and performance are set on the benefit plan and the review cycle instead of in the policy pages. | build session | R-952; read again 2026-12-28 |
| FR-HRM-TFA-10 (should) | If one of the people chosen has leave, a weekly day off or a holiday before the due date, the page for giving out a task breaks with an error and the task cannot be given out. There is also no warning about shift hours. | build session | read again 2026-12-28 |

## Works on the server; the web page comes with Release 1.3 (11)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-HRM-AST-05 (must) | Loading the asset list from a file and repairing its links have no page. | Release 1.3 | R-1563; R-1564; R-2308; read again 2026-12-28 |
| FR-HRM-POL-07 (must) | Trying out a policy change on employees before it counts has no page. | Release 1.3 | R-2308; read again 2026-12-28 |
| FR-KRN-DOC-10 (must) | Labels cannot be printed in batches from a page. | Release 1.3 | R-2308; read again 2026-12-28 |
| FR-KRN-DOC-11 (must) | The list of print jobs and printing one again have no page. | Release 1.3 | R-2308; read again 2026-12-28 |
| FR-KRN-INT-02 (must) | Sending events to other programs by itself has no page. | Release 1.3 | R-2308; read again 2026-12-28 |
| FR-KRN-INT-09 (must) | A single journal entry cannot be reversed on a page; whole journals are shown and exported on one. | Release 1.3 | R-2308; read again 2026-12-28 |
| FR-KRN-MET-10 (must) | A customer cannot define record types of its own on a page. | Release 1.3 | R-2308; R-1718; read again 2026-12-28 |
| FR-KRN-WFL-12 (must) | An approval route cannot be tried out on a page before it is switched on. | Release 1.3 | R-2308; read again 2026-12-28 |
| FR-HRM-AST-03 (should) | Booking a desk, parking place, locker or transport has no page. | Release 1.3 | R-2308; read again 2026-12-28 |
| FR-HRM-AST-04 (should) | Giving out uniforms and consumables has no page. What each kind of employee may have, and how often, can be set up since December. | Release 1.3 | R-2308; R-2643; read again 2026-12-28 |
| FR-HRM-ATT-42 (should) | HR cannot try out a changed location rule on recent punches before switching it on; the calculation exists but has no page. | Release 1.3 | R-2308; read again 2026-12-28 |

## Built without a test (9)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-ADM-NAV-05 (must) | The coloured band (production, test copy, sandbox) and the question before saving in production work, but no automatic test checks them. | build session | read again 2026-12-28 |
| FR-ADM-UXA-01 (must) | All pages are made of parts that work with the keyboard, but the editors (approval routes, forms, page design, import columns) were never tried from start to end with the keyboard alone. | build session; a person who uses a screen reader for the final check | read again 2026-12-28 |
| FR-HRM-ATT-41 (must) | The page "which rule applies to this person and why" works for the location rule too, but no test checks it for that rule. | build session | R-800; read again 2026-12-28 |
| FR-HRM-MOB-02 (must) | The app decides nothing by itself and the server checks everything, but no automatic test watches that this stays so. | build session | read again 2026-12-28 |
| FR-HRM-MUX-06 (must) | Large buttons, the phone's larger text and three colour themes are there, but no test checks button size or larger text. | build session | read again 2026-12-28 |
| FR-HRM-TFA-02 (must) | Giving a task to a whole department works on the page and the server, but no test checks it. | build session | read again 2026-12-28 |
| FR-HRM-MSEC-11 (should) | Password and code boxes do not offer copying and shown numbers cannot be marked, but no test checks it and a company cannot change the rule. | build session | R-861; read again 2026-12-28 |
| FR-HRM-TFA-20 (should) | Counting the rounds of rework is tested; passing the review to the next manager after the limit works but no test checks it. | build session | R-997; read again 2026-12-28 |
| FR-HRM-PRV-14 (could) | The document is made from the register, but no server test checks that the register's lines appear in it. | build session | read again 2026-12-28 |

## Waits for data or a check from outside (18)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-HRM-ATT-03 (must) | The connection to ZKTeco fingerprint and face machines has never been tried on a real machine, only on an imitation made by the builders. | product owner (arrange one real ZKTeco machine of the customer's model; HR and IT try one day of punches) | R-278; R-281; read again 2026-12-28 |
| FR-HRM-CPL-01 (must) | The compliance calendar is empty when a customer starts: no legal deadline is delivered, and the country package cannot carry one. HR types each deadline in. | payroll and tax professional | R-471; R-191; R-493; read again 2026-12-28 |
| FR-HRM-CPL-02 (must) | No official layout for tax returns, contribution statements, statutory forms or tax certificates is delivered, so they are made outside the program. | payroll and tax professional | R-560; R-565; R-191; R-562; read again 2026-12-28 |
| FR-HRM-CPL-04 (must) | The country package contains no official form yet; the way to deliver and update forms with a package works. | payroll and tax professional | R-560; R-191; read again 2026-12-28 |
| FR-HRM-CPL-05 (must) | Employees can open their tax certificate, but it is not in an official layout. | payroll and tax professional | R-560; R-562; read again 2026-12-28 |
| FR-HRM-PAY-11 (must) | The warning about a missing tax number stays off until somebody says which identity number counts as the tax number. | payroll and tax professional | R-245; read again 2026-12-28 |
| FR-HRM-PAY-17 (must) | Income tax is worked out with Pakistan values that no professional has checked, and there are no worked examples to compare with. | payroll and tax professional | R-460; R-002; R-235; R-236; read again 2026-12-28 |
| FR-HRM-PAY-18 (must) | How bonuses, arrears and other one-off payments are taxed rests on unchecked values. With the values shipped today a taxable bonus paid in a run of its own, outside the monthly payroll, cannot be calculated: payroll stops the person and says why. | payroll and tax professional | R-460; R-445; R-446; R-247; read again 2026-12-28 |
| FR-HRM-PAY-20 (must) | The rates for old-age benefits, social security and the company funds are unchecked drafts, and some values are empty, for example social security in Islamabad. | payroll and tax professional | R-460; R-474; R-239; read again 2026-12-28 |
| FR-HRM-PAY-25 (must) | Reading the bank's paid or failed reply has never been tried with a real bank, and payroll describes the reply file again each time. | customer's bank | R-178; read again 2026-12-28 |
| FR-HRM-PAY-26 (must) | A final settlement cannot be completed until the rules for gratuity, notice and leave pay are entered and checked. | payroll and tax professional | R-185; R-239; R-463; read again 2026-12-28 |
| FR-HRM-PRV-04 (must) | The country pack brings no periods for how long data is kept, so nothing is deleted until the customer enters its own periods on legal advice. | lawyer, then the customer's administrator | R-203; R-535; read again 2026-12-28 |
| FR-KRN-DOC-07 (must) | A document cannot be signed electronically, and there is no page to send one or to have it signed. | Release 1.3 | R-2308; R-1719; read again 2026-12-28 |
| FR-KRN-DOC-09 (must) | There is no page for printers and waiting print jobs, and no small program that drives real printers. | Release 1.3 | R-2308; R-1719; read again 2026-12-28 |
| FR-KRN-SYN-02 (must) | The part that sends a phone only what changed is built and tested, but nothing in the product uses it. The phone reads its lists again and keeps a copy, so users notice nothing. | build session | R-1022; R-1230; read again 2026-12-28 |
| GHR-05 (must) | Copy, correction and erasure of a person's data work on pages, but the country pack names no legal periods for keeping records. | lawyer | R-203; read again 2026-12-28 |
| FR-HRM-LON-06 (should) | The figures needed for tax on low-interest loans can be read in a report, but no tax is worked out. | payroll and tax professional | R-2054; R-1650; 2026-12-25-S1.75d.md; R-182; read again 2026-12-28 |
| FR-HRM-MOB-10 (should) | The app cannot show a company's name, colour or logo: every company sees the standard look. The web shows them. | build session | R-912; R-921; 2026-12-14-S1.65c.md; read again 2026-12-28 |

## Only a person can do it (8)

| Requirement | What is missing | Who must act | Source |
| --- | --- | --- | --- |
| FR-HRM-MOB-05 (must) | Speed, memory and battery were never measured on a real cheap phone, and the oldest Android version we support is only a placeholder. | tester with a real low-end phone; product owner names the phone and the oldest Android version | R-814; read again 2026-12-28 |
| FR-HRM-MOB-06 (must) | The app cannot be given to users yet: the store account, the listing, the signing key and the Firebase projects do not exist. | product owner | R-622; R-772; read again 2026-12-28 |
| FR-HRM-MSEC-16 (must) | The test of the app and the servers by an outside security firm has not been ordered. Our own review and the paper for the firm are ready. | product owner orders it; outside security tester | R-2316; R-2640; R-203; 2026-12-26-S1.76b.md; read again 2026-12-28 |
| FR-HRM-ROA-01 (must) | Somebody must confirm at the end that every function of the app has its server part on the released version. | product owner | read again 2026-12-28 |
| FR-HRM-ROA-04 (must) | Somebody must confirm that no serious fault and no open privacy finding is left when the release ships. | product owner, after the outside security test | R-2640; read again 2026-12-28 |
| NFR-05 (must) | The penetration test by an independent firm has not been ordered or done. | outside security tester | R-2316; R-203; read again 2026-12-28 |
| NFR-13 (must) | About half of the Urdu texts (roughly 12,600 of 23,800) have not been read by a native reviewer yet. | Urdu reviewer | R-062; read again 2026-12-28 |
| FR-HRM-MUX-13 (should) | The screens were never tried with real employees; the script for it is ready. | product owner | R-921; read again 2026-12-28 |
