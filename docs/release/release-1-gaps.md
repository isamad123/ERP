# What is missing in Release 1: the list to decide on

Made on 2026-12-28 on the finished version (`main` 6d8228df, after S1.100 and S1.94b). For the product owner.

## How to read it

| Group | Meaning | Lines |
| --- | --- | --- |
| **A** | Must have: a role cannot do its daily work, or pay, data or access is wrong | **15** |
| **B** | Should have: possible another way, with effort. **Please answer each with 1 or 1.3** | **144** |
| **C** | Later, Release 1.3. "Already ruled" = you decided it; the others are my proposal | **111** |
| **D** | Somebody outside the program must act | **43** |
| | **Together** | **313** |

In group B I recommend **Release 1** for 85 lines, **Release 1.3** for 48, to leave 4 as they are, and leave 7 to you. To answer quickly: "B as recommended, except B…".

Beside these: 25 known faults of the leave chapter, which are being repaired now (under Leave), and 9 functions that work but that no automatic test checks (at the end).

Size: small = up to a day of one session, medium = one slice, large = several slices.

## How it was made

- Every requirement that was not marked as done in the list of the first rehearsal (152) was read again in the program: 15 of them are finished in the meantime.
- 100 requirements marked as done were checked clause by clause, chosen from those with "must" and many parts. **43 of the 100 were not completely done.** The sample was the hardest part of the list, so this is not the rate for all; but it means that more gaps of kind B and C are likely among the requirements nobody has looked at in this way.
- The open lines of the register (581) and the handoff notes since 9 December (120) were compared with the program. No address of the server is left "undecided".
- What each ready-made role may do was compared with what every page asks of the server. A1 and A14 were tried on a running system, and the main lines of group A were read a second time by somebody else than the finder. The other lines come from reading the program, not from trying it.
- Open points of security and privacy are not in this public file; the coordinator has them (R-2640).

## Group A in short

- **A1** (Security and sign-in) Somebody who holds only the ready-made roles for employees, managers, HR, payroll or finance sees no messages in the program (no bell, no list, no choice of e-mails, also not on the phone) and cannot save any list or report as a file. The administrator must give the role "Business User" as well, and nothing says so.
- **A2** (People) HR cannot record where an employee works, their cost centre or the expected end date on any page or import file. Without the work location the provincial social security cannot be worked out and that employee's pay stays incomplete.
- **A3** (People) In a company with more than 200 employment records, many pages know only the first 200 employee numbers. HR cannot put anybody else into a roster one by one, correct their attendance, record that they leave, draft a letter, ask for a document, start onboarding, enter leave for them or give them a task: the page says the number is unknown.
- **A4** (People) HR cannot enter a headcount budget (approved number of posts per unit): the unit is required, but the form does not let anybody choose one.
- **A5** (Leave) HR can open the leave account only of the first 20 employees by number; the search box sends what is typed but the server ignores it. So opening balances, corrections and taking back an entry are impossible for everybody else on the pages.
- **A6** (Payroll) Payroll cannot make a bank payment file from the pages: the page asks for the internal number of the company's bank account, and no page shows that number.
- **A7** (Payroll) Approved overtime, lateness deductions, hours of unpaid leave, unpaid absence and leave paid out reach the pay only if the salary has a line whose formula uses them. If that line is missing, payroll pays or deducts nothing and gives no warning.
- **A8** (Payroll) Pay groups paid weekly, every two weeks or twice a month can be set up, but monthly amounts are not divided: with the Pakistan values the full monthly old-age contribution is taken in every pay period, and nobody is warned.
- **A9** (Payroll) Whether a pay part counts for tax is a word somebody types by hand (for example taxable). If it is missing or misspelt, or a salary has no income tax line at all, no tax is taken and nobody is warned.
- **A10** (Loans and expenses) Nobody can create a loan or advance type on the pages: the pay component for the instalments and the loan policy are required, but the form shows both as empty fields that cannot be filled in. A new customer therefore cannot use loans.
- **A11** (Loans and expenses) Employees cannot be paid back for expense claims through the pages: each expense category needs a pay component, but the form shows that field empty and does not let anybody fill it in.
- **A12** (Compensation) HR cannot set up an insurance plan with a deduction from pay: the list of pay components stays empty for the HR role, and no other role may create plans. An employee is told to add receipts to a medical claim, but no page has a place for them, so HR decides without seeing proof.
- **A13** (Documents) No letter can state a salary: the salary certificate says the salary is on an "attached statement" that does not exist, and offer, appointment and increment letters carry no amount. Nobody can add it, because the letter designer offers no salary field.
- **A14** (Employee relations) No customer can use employee-relations cases at all: no shipped role may set up kinds of case, open a case or audit them, and an administrator may not put a right into a role that they do not hold themselves. So disciplinary cases, grievances and anonymous reports cannot be started.
- **A15** (Field tasks) If one of the people chosen has leave, a weekly day off or a holiday before the due date, the page for giving out a task breaks with an error and the task cannot be given out. There is also no warning about shift hours.

## Security and sign-in

A: 1 · B: 6 · C: 4 · D: 1

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **A1** | Somebody who holds only the ready-made roles for employees, managers, HR, payroll or finance sees no messages in the program (no bell, no list, no choice of e-mails, also not on the phone) and cannot save any list or report as a file. The administrator must give the role "Business User" as well, and nothing says so. | everybody | small | **Release 1.** Tried on a running system: every one of these roles is refused; the rights are missing in the ready-made roles. | R-3254 |
| **B1** | A hardware security key cannot be used as second sign-in step. The second step can be demanded of everybody or of all powerful roles, but on no page of one chosen role or person. | administrator, every user | medium | **Release 1.** An authenticator app and a code by e-mail exist; SMS also needs a paid provider. | FR-KRN-IAM-02, CR-009 |
| **B2** | The program does not notice when one account signs in from two far-apart places within a short time. | administrator | medium | **Release 1.3.** Locking after wrong passwords, limits per address and the notice of a new phone are there; places need an outside address list. | FR-HRM-MOB-29, R-643 |
| **B3** | On the page, access can be limited by company, branch, unit, team or own records, but not by a property such as grade or kind of employee; that works only through the programming interface. | administrator | small | **Release 1.3.** The limits people use every day are all on the page. | FR-KRN-IAM-12 |
| **B4** | Rules about who may not do two things together cannot be written for whole roles or for one company only. Administrators get no message when such a warning is recorded. | administrator | medium | **Release 1.3.** The same can be said with single rights, and the page shows the warnings. | FR-ADM-ROL-08, FR-KRN-IAM-15, R-847 |
| **B5** | Administrators can mark built-in fields as sensitive, but not the fields a customer added. | administrator | medium | **Release 1.3.** The field can still be hidden by role on the field security page. | FR-ADM-SEC-05 |
| **B6** | The rules for fingerprint, manipulated phones and new phones hold for the whole customer; they cannot differ by company or role. Screenshots are always blocked and nobody can allow them. | administrator | medium | **Leave it.** Number of phones, trust, lock and session times can differ by role; a person has one session for all companies. | FR-HRM-MSEC-14, R-2314, R-861, R-635 |
| **C1** | The list of who looked at sensitive data does not show the reason the person typed. | auditor | small | **Release 1.3.** |  |
| **C2** | An auditor cannot open the letters given to employees. | auditor | small | **Release 1.3.** |  |
| **C3** | A company cannot tie the app to its own server certificate; the usual check of certificates works. | administrator | medium | **Release 1.3 (already ruled).** | FR-HRM-MSEC-01, R-2313 |
| **C4** | Roles cannot be saved as a package for another installation on a page. | vendor, administrator | medium | **Release 1.3 (already ruled).** | R-2643 |
| **D1** | The test of the app and the servers by an outside security firm has not been ordered. Our own review and the paper for the firm are ready. | vendor | medium | **Product owner orders it; outside security tester.** Release 1 is not ready to ship before the report is in. | FR-HRM-MSEC-16, NFR-05, R-2316, R-2640, R-203, R-001 |

## People

A: 3 · B: 15 · C: 14 · D: 1

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **A2** | HR cannot record where an employee works, their cost centre or the expected end date on any page or import file. Without the work location the provincial social security cannot be worked out and that employee's pay stays incomplete. | HR, payroll, manager | medium | **Release 1.** The server keeps all three; only the fields on the hire, change and transfer pages and in the import are missing. | FR-HRM-EMP-02 |
| **A3** | In a company with more than 200 employment records, many pages know only the first 200 employee numbers. HR cannot put anybody else into a roster one by one, correct their attendance, record that they leave, draft a letter, ask for a document, start onboarding, enter leave for them or give them a task: the page says the number is unknown. | HR | medium | **Release 1.** Every customer with more than 200 people meets it in the first week; other pages already search correctly. | R-3255, R-321 |
| **A4** | HR cannot enter a headcount budget (approved number of posts per unit): the unit is required, but the form does not let anybody choose one. | HR | small | **Release 1.** The page exists and cannot do its one task; companies that plan by posts are not touched. | R-3256 |
| **B7** | Changing anything but the pay group for many people at once (unit, manager, grade, work location) works only on an old page where HR must type internal numbers of every record. | HR | small | **Release 1.** The server can do it; the new page only needs the other fields. | FR-HRM-EMP-12, R-2595 |
| **B8** | HR cannot record an employee's nationality on the web, and domicile can be kept only as a document. Saudi and US identity numbers cannot be entered. | HR | small | **Release 1.** Foreign staff exist in Pakistan too; the server already keeps nationality. Saudi and US numbers stay in 1.3. | FR-HRM-EMP-05, R-2503, R-261, R-371 |
| **B9** | The shipped HR role cannot choose who does the tasks of HR, IT, administration, finance or a department in a checklist template, because the list of roles stays empty for it. A template can be limited on the page only by employee type, not by location or job. | HR, new employee | small | **Release 1.** Today HR needs a second role (company or tenant administrator) to set up such a checklist. | FR-HRM-ONB-01 |
| **B10** | When a bank account already belongs to somebody else (for example a married couple), HR gets a refusal on the bank page and cannot say "this is a different person" or send it for review. | HR | small | **Release 1.** The hire page has this choice; the bank page only lacks it. | FR-HRM-EMP-18 |
| **B11** | On the web HR cannot split a salary over two accounts by percentage or amount: every account is saved as "everything", so a second one is refused. | HR, employee, payroll | small | **Release 1.** The server, the payment files and the tests already support the split; two fields are missing. | FR-HRM-EMP-06 |
| **B12** | The end date of a contract entered on the employee's Contracts tab does not reach the lists that watch it: the manager's "ends soon", the HR workspace, the HR dashboard and the "expired contracts" of the compliance page stay empty. Only the reminder message is sent. | HR, manager | small | **Release 1.** The compliance page says "none expired" when some are. |  |
| **B13** | HR does not see the "History" tab of an employee (who changed what and when); only administrators and auditors do. | HR | small | **Release 1.** The server already lets HR read it; the page asks for the wrong right. |  |
| **B14** | When existing staff are loaded from a file, their old employee numbers, grade, work location and bank accounts cannot come along; HR must enter them one person at a time. | HR, administrator | medium | **Release 1.** A company with hundreds of employees notices this in its first week. |  |
| **B15** | No web page shows an employee's photo and HR cannot add one, so ID cards are printed without it unless the person sent one from the phone app. HR must approve such a photo without seeing it. | HR, employee, manager | small | **Release 1.** An approval of something nobody can see has no value. | FR-HRM-EMP-14, R-270, R-349, R-2308 |
| **B16** | In a company with more than 200 departments (or 200 branches) the lists for choosing one show only the first 200, without a search and without saying so. A person cannot be hired or moved into the others from the page. | HR, payroll, recruiter | small | **Release 1.** Small customers do not notice it; a large one cannot work. | R-2354 |
| **B17** | The reorganisation page holds only one step: a second replaces the first. Splitting a post or moving people must be typed as program text, and the effect is shown as program text. | HR | medium | **Release 1.** The page exists but nobody in HR can use it for a real reorganisation. | FR-HRM-POS-05, R-2595, R-959 |
| **B18** | A line of a headcount plan cannot be linked to a vacancy request on the page. | HR | small | **Release 1.** The link is kept if it exists, but nobody can enter it. | FR-HRM-WFP-01, R-1763 |
| **B19** | HR cannot empty a detail of a person once it was filled in, for example a wrong middle name or date; a blank field leaves the old value. | HR | small | **Release 1.** Wrong personal data that cannot be taken away; the server can already do it. | R-349 |
| **B20** | How the cost of a person is shared between departments can neither be seen nor changed on any page. | HR and accountant | small | **Release 1.3.** By default the cost follows the department; only shared people need more. |  |
| **B21** | Kinds of employee (permanent, contract, intern and four more) and the reasons for hiring, promotion, transfer and so on are fixed in the program; a customer cannot add its own. | HR | medium | **Release 1.3.** A customer with trainees or third-party staff has no fitting kind. | R-223 |
| **C5** | A customer cannot invent a new kind of policy. Rules for benefits and performance are set on the benefit plan and the review cycle instead of in the policy pages. | administrator | medium | **Release 1.3.** | FR-HRM-POL-01, R-952 |
| **C6** | A position's cost centre cannot be entered or seen on its page. | HR, payroll | small | **Release 1.3.** | FR-HRM-POS-02 |
| **C7** | HR must type the code of a contribution scheme by heart when registering an employee for EOBI or social security; there is no list to choose from. | HR | small | **Release 1.3.** |  |
| **C8** | Unions, government hiring, confidential government reports, a skills list, links to outside learning and account systems, and expense claims and loan requests from the phone. | HR | large | **Release 1.3.** | FR-HRM-EMP-01, R-1476 |
| **C9** | A task of a new hire's checklist cannot be given to the buddy; it goes to the manager, HR or another office. | HR | small | **Release 1.3.** |  |
| **C10** | When a person's main job ends and two others go on, no new main job is chosen and HR is not told. | HR | small | **Release 1.3.** |  |
| **C11** | After a probation is confirmed, HR must write the confirmation letter by hand from the ready text; for an extended probation there is no ready text. | HR | small | **Release 1.3.** |  |
| **C12** | The signed paper of a contract cannot be attached to the contract on the page. | HR | small | **Release 1.3.** |  |
| **C13** | A company rule switched on for a future date by mistake cannot be cancelled; a second change must replace it. | HR | small | **Release 1.3.** | R-255, R-257 |
| **C14** | Possible double records of a person are found only by the same name and birth date or the same number, and only when the hire is sent; another spelling (Mohammad, Muhammad) is not noticed. Formats of NTN, EOBI and social security numbers are not checked. | HR | small | **Release 1.3.** | R-112, R-114, R-231, R-232, R-234, R-347 |
| **C15** | An approved exception over the headcount is lost when the change it was for is then rejected, and somebody can be put into a post of another unit. | HR | small | **Release 1.3.** | R-120, R-121, R-122 |
| **C16** | An employee change that an approver sent back cannot be corrected and sent again; HR records a new one. | HR | small | **Release 1.3.** | R-222 |
| **C17** | No page to try out a change of company rules, or of a new country package, and see whom it touches. | HR | medium | **Release 1.3 (already ruled).** | FR-HRM-POL-07, R-2308 |
| **C18** | Scanning the code on an ID card shows the bare answer of the program, not a page. | anybody who checks a card | medium | **Release 1.3 (already ruled).** | R-2308 |
| **D2** | Some choices must be looked at with each customer: which details employees may change, weekly-off days and holidays before leave opens, that HR links people to their sign-ins, limits on loan deductions, which number is the tax number. | HR | - | **Customer's HR.** Wrong start values show up as wrong leave or approvals that go astray. | R-119, R-137, R-141, R-245, R-181, R-220 |

## Attendance

B: 8 · C: 13 · D: 2

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B22** | A list of punches from a file (for example from a clock machine that is not connected) cannot be loaded; there is no page and no import for it. | HR | small | **Release 1.** Without it, a customer whose clock machine is not supported has to type corrections one by one. | FR-HRM-ATT-01, R-1992, R-873, CR-088 |
| **B23** | The list of attendance exceptions cannot be filtered by place or team, and it has no way to decide many at once. Deciding several at once works only in the general approvals list, after an administrator has switched it on. | manager, HR | small | **Release 1.** The server already answers these filters; only the page lacks them. | FR-HRM-ATT-61, R-875, R-890 |
| **B24** | HR cannot create a split shift (for example 8 to 12 and 16 to 20): the shift page has no place to enter its two parts, and the program then refuses the shift. | HR | small | **Release 1.** Restaurants, shops and schools need it, and there is no other way in the program to enter one. | FR-HRM-ATT-06 |
| **B25** | When making a roster on the page, HR cannot say at which site a person works on a given day. | HR and managers | small | **Release 1.** The server already takes it; only the field on the roster page is missing. | FR-HRM-ATT-28, R-806, R-799 |
| **B26** | If somebody has left, a wrong last week of project hours cannot be corrected by anybody, not even HR. | HR and whoever writes invoices | small | **You decide.** Invoices made from the report would have to be corrected by hand. |  |
| **B27** | An approver cannot approve fewer overtime minutes than asked; the request must be rejected and asked again. | manager, employee | small | **You decide.** Common in practice; reject and ask again works. | R-314 |
| **B28** | Exceptions cannot be closed automatically by a rule, and a punch at another site of the company is only shown as "outside", not as "wrong work place". Missing, late and early punches have no severity or own reviewer. | HR, manager | medium | **Release 1.3.** Every exception reaches the list and a person can decide it; the rest saves time. | FR-HRM-ATT-55, R-884, R-878 |
| **B29** | The live attendance page does not show how many exceptions and approvals are waiting. It splits the numbers by department and place, but not by branch or company. | manager, HR | small | **Release 1.3.** Both numbers stand on other pages, and each company can be chosen one at a time. | FR-HRM-ATT-67, R-984 |
| **C19** | An attendance site cannot be given its own administrators on the page. Who may manage sites follows from the role and the companies or places the role covers. | HR | small | **Release 1.3.** | FR-HRM-ATT-24, R-797 |
| **C20** | Check-in, check-out and the start and end of a break can be recorded; a company cannot add further kinds of its own. | HR | medium | **Release 1.3.** | FR-HRM-ATT-45 |
| **C21** | There is no photo with a punch, so none can be shown; everything else about a punch is shown. | HR | medium | **Release 1.3.** | FR-HRM-ATT-70, R-1992, R-873 |
| **C22** | The map of punches shows a pin per site but not the drawn boundary, and it cannot be filtered by time of day, team or result. | HR, manager | small | **Release 1.3.** | R-974 |
| **C23** | Nobody is reminded to send their project hours, lists of projects cannot be loaded from a file, and the phone has no page for hours. | employee and managers | medium | **Release 1.3.** |  |
| **C24** | A request for overtime in advance that was sent back must be withdrawn and asked again, and a request somebody else made for a person does not show its state on that person's page. | employee | small | **Release 1.3.** |  |
| **C25** | A check-in by scanning a door code does not record which door. | HR | small | **Release 1.3.** | R-156 |
| **C26** | On a roster days are filled with a form, not by dragging, and very large rosters may be slow; an incomplete weekly-off pattern is accepted and refused only when used. | manager, HR | small | **Release 1.3.** | R-142, R-269 |
| **C27** | Free late arrivals and the overtime limit count by calendar month, also when the pay month runs from the 26th to the 25th. | employee, payroll | small | **Release 1.3.** | R-312, R-313, R-315 |
| **C28** | No page to try out the rules for check-in by location on past days. | HR | medium | **Release 1.3 (already ruled).** | FR-HRM-ATT-42, R-2308 |
| **C29** | No page with the hints of unusual check-in positions. | HR | medium | **Release 1.3 (already ruled).** | R-2643 |
| **C30** | The employee page does not show at which sites the person may check in, nor the person's activity on field tasks. | HR, manager | medium | **Release 1.3 (already ruled).** | R-2643 |
| **C31** | An employee cannot see the own journey of stops of a day as others see it. | employee | medium | **Release 1.3 (already ruled).** | R-2643 |
| **D3** | The connection to ZKTeco fingerprint and face machines has never been tried on a real machine, only on an imitation made by the builders. | HR, employee | small | **Product owner (arrange one real ZKTeco machine of the customer's model; HR and IT try one day of punches).** Machine models differ, and the imitation was made from the same understanding as the connection. | FR-HRM-ATT-03, R-278, R-281 |
| **D4** | Maps show an empty grid without streets, and an address cannot be searched when a work site is set up, until somebody chooses a map service and pays for it. | HR | small | **Product owner.** Points can be typed, clicked or loaded from a file. | FR-HRM-ATT-31, R-802, R-2305, R-884, R-803 |

## Leave

A: 1 · B: 2 · C: 4

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **A5** | HR can open the leave account only of the first 20 employees by number; the search box sends what is typed but the server ignores it. So opening balances, corrections and taking back an entry are impossible for everybody else on the pages. | HR | small | **Release 1.** Without opening balances no larger company can start with leave; no other page links to the account. | R-3255, R-321 |
| **B30** | The switch that says whether a kind of leave is taken from pay can be changed after the leave was used; nothing stops or warns, and pay not yet worked out for earlier days follows the new switch. | HR, payroll | small | **Release 1.** Counting and unit are already protected in the same place; this one can change pay by mistake. | R-307, R-319 |
| **B31** | Opening leave balances of a new customer cannot be loaded from a file; HR enters them one by one. | HR | small | **Release 1.** Hundreds or thousands of entries at every start. | R-148 |
| **C32** | When HR adds a period without leave or a limit per team, requests already saved or approved for those days are not checked or listed. | HR and managers | small | **Release 1.3.** |  |
| **C33** | When the leave year was closed before a leaver's final settlement, HR has to enter the paid-out leave by hand. | HR, payroll | small | **Release 1.3.** | R-306, R-319, R-483 |
| **C34** | The value of unused leave is worked out for at most 5,000 people at a time. | HR, finance | small | **Release 1.3.** | R-522, R-503 |
| **C35** | An employee chooses optional holidays on HR's page by typing the own employee number; there is no page of one's own and the phone app does not offer it. | employee | small | **Release 1.3.** | R-268 |

**Being repaired now** (branch `claude/leave-repairs`). Found by writing the test cases of the leave chapter; L1 and L8 were tried again for this list, the others are taken over from the cases, where they have the numbers D1 to D26. They are not counted in the groups above. A = stops daily work.

| No. | What is wrong | Who feels it | Requirement |
| --- | --- | --- | --- |
| **L1** (A) | HR cannot start the preview of the leave year-end: the button needs a right the HR role does not have. | HR | FR-HRM-LVE-11 |
| **L2** (A) | Approved leave cannot be changed to days that overlap the old ones, for example made one day longer. | employee | FR-HRM-LVE-06 |
| **L3** | When approved leave is changed, the balance shown beforehand still counts the old days. | employee | FR-HRM-LVE-06 |
| **L4** | A request that was sent back does not show this on the person's list, and the button to end it does not work. | employee | FR-HRM-LVE-06 |
| **L5** | My leave, the leave account and the report can show different balances for the same person when leave lies in the future. | employee, HR | FR-HRM-LVE-10 |
| **L6** | The Pakistan package brings no kinds of leave to start with. | administrator | FR-HRM-LVE-12 |
| **L7** | Leave in hours is shown as part of a day to approvers and in reports. | employee, manager | FR-HRM-LVE-04; FR-HRM-LVE-10 |
| **L8** (A) | HR cannot save a leave report as a file (the same cause as the missing rights of the ready-made roles). | HR | FR-HRM-RPT-05 |
| **L9** | When a file of a forbidden kind is refused, the page also says that the request was sent. | employee | FR-HRM-LVE-16 |
| **L10** | Carried-over days with a last day lose that day when a person moves to another company. | HR | FR-XM-30 |
| **L11** | Somebody refused because of a blocked period is not told the reason. | employee | FR-HRM-LVE-09 |
| **L12** | The page of leave rules shows internal program words. | HR | FR-HRM-LVE-03 |
| **L13** | The approval page does not show the reason the employee gave. | manager | FR-HRM-LVE-05 |
| **L14** | The refusal for short notice does not say how many days of notice are needed. | employee | FR-HRM-LVE-04 |
| **L15** | The help text names other kinds of file than the setting allows. | employee | FR-HRM-LVE-16 |
| **L16** | The notice to the manager does not say whose request it is. | manager | FR-HRM-LVE-05 |
| **L17** | On the phone the reason for cancelling leave is called optional but is required. | employee | FR-HRM-MOB-51; FR-HRM-LVE-06 |
| **L18** | When HR applies for somebody, the list shows employee numbers without names. | HR | FR-HRM-LVE-05 |
| **L19** | Kinds of leave a person cannot take (for example maternity leave for a man) are still offered. | employee | FR-HRM-LVE-03 |
| **L20** | The page of optional holidays does not mark dates that are not certain yet. | employee | FR-HRM-ATT-15 |
| **L21** | Month columns of the leave report are headed with a day instead of the month. | HR | FR-HRM-LVE-10 |
| **L22** | The home page of a manager has no tile for who is away today. | manager | FR-HRM-LVE-15 |
| **L23** | A leave request cannot be saved as a draft on the page. | employee | FR-HRM-LVE-04 |
| **L25** | The last day to choose an optional holiday follows world time, not the company's day. | employee | FR-HRM-ATT-15 |
| **L26** | A blocked period whose last day lies before its first day is not refused clearly. | HR | FR-HRM-LVE-09 |

The chapter counts 26; number 24 has no test case, so its text was not at hand and it is missing here.

## Payroll

A: 4 · B: 22 · C: 8 · D: 14

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **A6** | Payroll cannot make a bank payment file from the pages: the page asks for the internal number of the company's bank account, and no page shows that number. | payroll | small | **Release 1.** Salaries by bank transfer are the normal way of paying; a list to choose from is a small change. The bank must still supply its layout. | FR-HRM-PAY-23, R-177, R-178 |
| **A7** | Approved overtime, lateness deductions, hours of unpaid leave, unpaid absence and leave paid out reach the pay only if the salary has a line whose formula uses them. If that line is missing, payroll pays or deducts nothing and gives no warning. | employee, payroll | small | **Release 1.** Pay would be wrong without a word; a warning before the run is approved is small work. | FR-HRM-PAY-07, R-3257 |
| **A8** | Pay groups paid weekly, every two weeks or twice a month can be set up, but monthly amounts are not divided: with the Pakistan values the full monthly old-age contribution is taken in every pay period, and nobody is warned. | employee, payroll | medium | **Release 1.** Pay would be wrong without a word. Until the professional says how a month is divided, the program should refuse or warn. | FR-HRM-PAY-01, R-3257 |
| **A9** | Whether a pay part counts for tax is a word somebody types by hand (for example taxable). If it is missing or misspelt, or a salary has no income tax line at all, no tax is taken and nobody is warned. | employee, payroll | small | **Release 1.** Too little tax without a warning. Offering the words of the tax rule in a list and a warning in the payroll check close it. | FR-HRM-PAY-02, R-3257, R-415 |
| **B32** | If attendance of a closed month is corrected so that a deduction for lateness should not have been made, the money is not paid back by itself; HR must waive the deduction by hand. | employee, payroll | medium | **Release 1.** Somebody could lose money without anybody noticing; at least a warning is needed. | R-248, R-443 |
| **B33** | Open field tasks of a leaver do not hold up the final settlement. They are marked for handing over only on the day after the person has left. | manager, payroll | small | **Release 1.** Loans, advances, assets, claims, checklist tasks, approvals and legal deadlines do hold it up; one more source is a small addition. | FR-XM-29, R-1005 |
| **B34** | Payroll is not told about people who are employed but in no pay group. The report that should compare the number of staff with payroll lists only people already in the run, so somebody forgotten does not appear. | payroll, employee | small | **Release 1.** HR sees a warning on the hire form and on the employee page, but the person who pays does not. | R-2541 |
| **B35** | The checklist before a payroll run never says "ready": its line "expense claims are approved" is never checked, so it always shows as not available. | payroll | small | **Release 1.** The requirement names this check; a list that is never complete is soon ignored. |  |
| **B36** | When payroll closes the attendance of a month, it is not told how many overtime, correction and leave requests of that month still wait for a manager. Afterwards the manager can no longer approve them, and HR must enter each as a correction. | employee, manager, payroll | small | **Release 1.** People lose pay for a month because an approver was late, and payroll learns it from a complaint. |  |
| **B37** | If a salary starts later than the first working day, the days before it are not paid and payroll says nothing. | employee, payroll | small | **Release 1.** Usually a typing mistake in the start date; a warning in the check of the run is enough. |  |
| **B38** | The final settlement does not mention a leaver's provident fund balance. HR must remember to look it up and pay it out. | leaver, payroll | small | **Release 1.** Money that belongs to the leaver can be forgotten and nobody is told; a line on the settlement is enough. | R-467 |
| **B39** | To try out a new tax rule, payroll must type the internal number of its version, which is hard to find. | payroll | small | **Release 1.** The preview for contributions offers a list; the tax preview should too. |  |
| **B40** | With the Employee role as it ships, a person does not see their salary history on the phone; the page says it is not available. Everything else asked for is there. | employee | small | **Release 1.** The page is ready; the shipped role only lacks the right to read one's own salary history. | FR-HRM-MOB-80, R-1211 |
| **B41** | If every payment of a bonus or correction run is taken back before it is paid, the run can never be finished and its pay month stays open. | payroll | small | **Release 1.** Rare, but there is no way out on any page. | R-2170 |
| **B42** | A file of one-time payments that is imported twice is paid twice; the program warns beforehand in words but does not notice it. | payroll | small | **Release 1.** Paying twice is costly and a check for the same file is small. |  |
| **B43** | A salary structure can say that it is for certain grades or kinds of employee, but payroll can give it to anybody; the rule is neither checked nor warned about. | payroll | small | **Release 1.** The page shows a rule that does nothing. | R-283 |
| **B44** | Pay months made for a wrong year or in a wrong rhythm cannot be taken away by the customer; only the vendor can. | payroll | small | **Release 1.** An easy mistake on the first day, without a way back. | R-151 |
| **B45** | A wrong tax or rate table that has already started cannot be corrected for the past, only replaced from a later day. | payroll, administrator | medium | **Release 1.** A wrong value found after installing would stay in force for the months already begun. | R-409, R-421, R-475 |
| **B46** | Two tax reliefs (approved donations and pension savings) cannot be worked out as the law describes them, so an employee with such a claim pays too much tax during the year. Gratuity is not refused by itself after a dismissal for misconduct. | employee, payroll | medium | **Release 1.** People who claim these reliefs would pay too much tax through payroll. | R-473, R-424 |
| **B47** | The payroll roles cannot see the list of grades, so a payroll manager cannot make a salary structure that applies by grade; it needs somebody who also has an HR role. | payroll | small | **You decide.** One reading right in the shipped role; the page already says why it stops. |  |
| **B48** | If a month is reopened after somebody moved to another company and turns out lower than what was paid early, the difference can only be collected by hand. | payroll | small | **You decide.** Payroll is warned before closing the month. | R-2353, R-2762, R-2179 |
| **B49** | Leave balances cannot be printed on the payslip. | employee, payroll | small | **You decide.** Often expected on a Pakistani payslip; the balance is shown on the leave page. | R-383 |
| **B50** | A payslip is e-mailed as a notice with a link to sign in, not as a password-protected file attached to the e-mail. People without a sign-in get no e-mail. | employee | medium | **Release 1.3.** The protected file can be downloaded on the web, and an e-mail without pay data is safer. | FR-HRM-PAY-28, R-381, R-127, R-386 |
| **B51** | Pay records are kept, protected and logged, but old ones are not moved to an archive, and the country package gives no legal period for keeping them. | administrator, vendor | large | **Release 1.3.** Nothing is lost or deleted without it; it only saves space for large customers. | FR-HRM-PAY-39, R-1340 |
| **B52** | On the what-if page payroll can try a general raise, a new rule and people joining or leaving, but not a proposed salary for one person or a changed pay component. | payroll | small | **Release 1.3.** The server can do both; the page has no form for them. | FR-HRM-PAY-36 |
| **B53** | A pay run that took back a loan installment cannot be opened again after it was closed; a mistake is corrected only through a later or extra run. | payroll | medium | **Leave it.** Almost every company has loans, so in practice most closed runs cannot be reopened; the way round works. | R-335, R-447 |
| **C36** | The history on the payroll run page shows each step and its time, but not who did it. | payroll, auditor | small | **Release 1.3.** | R-342 |
| **C37** | When some people cannot be paid early, payroll sees how many were left out but not who. | payroll | small | **Release 1.3.** |  |
| **C38** | A final settlement is refused when the leaver is already in the month's ordinary pay run; HR must take the person out first. | payroll | small | **Release 1.3.** | R-482 |
| **C39** | Whoever approves taking absent days off the salary does not see which days or how much in the approval window. | payroll | small | **Release 1.3.** | R-487 |
| **C40** | Before a pay run is worked out again, payroll sees how many people it covers, not what will change. | payroll | small | **Release 1.3.** | R-326 |
| **C41** | A change of the accounts for payroll entries has no start date, and the accounting file comes only as plain text files, not Excel. | accountant | small | **Release 1.3.** | R-189, R-190, R-565 |
| **C42** | The old system's pay file is read only with one line per person and component; a file with one column per component must be rearranged first. | payroll | small | **Release 1.3.** | R-660 |
| **C43** | No page to take back one single accounting entry. | accountant | medium | **Release 1.3 (already ruled).** | FR-KRN-INT-09, R-2308 |
| **D5** | Somebody hired, or put into a pay group, after a month was locked is not paid for that month automatically. Payroll names the person and the month in every run, and payroll pays it by hand; a person who left before the next run is named only when the salary is entered. | employee, payroll | medium | **Payroll and tax professional, then build session.** The product owner chose: warn now, pay automatically next. | FR-HRM-PAY-06, R-2421, R-2547, R-441 |
| **D6** | The warning about a missing tax number stays off until somebody says which identity number counts as the tax number. | payroll | small | **Payroll and tax professional.** Everything else in the sentence works and the readiness list says that the setting is empty. | FR-HRM-PAY-11, R-245 |
| **D7** | Income tax is worked out with Pakistan values that no professional has checked, and there are no worked examples to compare with. | employee, payroll | small | **Payroll and tax professional.** The product owner accepted the values for the build, not for the first real payroll. | FR-HRM-PAY-17, R-460, R-002, R-235, R-236, R-237 |
| **D8** | How bonuses, arrears and other one-off payments are taxed rests on unchecked values. With the values shipped today a taxable bonus paid in a run of its own, outside the monthly payroll, cannot be calculated: payroll stops the person and says why. | payroll, employee | small | **Payroll and tax professional.** The program stops instead of guessing. | FR-HRM-PAY-18, R-460, R-445, R-446, R-247, R-441 |
| **D9** | The rates for old-age benefits, social security and the company funds are unchecked drafts, and some values are empty, for example social security in Islamabad. | payroll | small | **Payroll and tax professional.** An employee without a value is stopped, never paid with a guess. | FR-HRM-PAY-20, R-460, R-474, R-239 |
| **D10** | A final settlement cannot be completed until the rules for gratuity, notice and leave pay are entered and checked. | payroll, leaver | small | **Payroll and tax professional.** The program refuses instead of paying zero. (That the provident fund is not mentioned is a line of its own.) | FR-HRM-PAY-26, R-185, R-239, R-463 |
| **D11** | Somebody paid in another currency whose pay counts for tax or contributions cannot be calculated; payroll stops that person and says why. | payroll | medium | **Payroll and tax professional.** Several companies, calendars, pay groups and journals work. | FR-HRM-PAY-37, R-2057, R-2066 |
| **D12** | The pay conventions the program had to choose are not confirmed: the 30-day rule for joiners and leavers, absence that stays paid unless a rule says otherwise, and how arrears and recoveries are taken. | employee, payroll | small | **Payroll and tax professional.** They decide ordinary pay every month. | R-175, R-442, R-449, R-185, R-244, R-248 |
| **D13** | Three rules for taking back a salary paid early must be confirmed: that a rest is taken in parts, that loans come first, and that without a limit the whole pay may be used up. | employee and payroll | small | **Product owner; payroll and tax professional.** They decide how much of a person's pay is left. | R-2096, R-2097, R-2098, R-2051, R-2130 |
| **D14** | For somebody who moves to another company of the group it is open what the two companies and the two provident funds owe each other for the earlier years, who gets profit for the days before the move, and what becomes of gratuity when the service does not go along. | employee, payroll and accountant | medium | **Payroll and tax professional; accountant.** The program moves the balance but does not settle between the companies. | R-2565, R-2552, R-2655, R-2465 |
| **D15** | An accountant must confirm that a month's pay goes whole to the department of the last day, also for somebody who moved in the middle of the month, and that back pay goes to the new department. | accountant | small | **Customer's accountant.** It decides which department carries the cost. |  |
| **D16** | Before the first journal file, every customer must say which accounts each kind of pay entry goes to, also claims, held and early salaries, travel advances, company cards and loans that move. Until then no file is made. | accountant | small | **Customer's accountant.** It is safe but surprises people. | R-741, R-336, R-338, R-2147 |
| **D17** | If a trial customer already settled leavers or moved people between companies, old amounts must be corrected by hand. | accountant, HR | - | **Product owner to confirm there is none; accountant, HR.** No company runs real payroll yet. | R-2148, R-2381, R-2462, R-2464 |
| **D18** | No bank's payment file or reply file is in the program, only a neutral example, and reading a real bank's reply was never tried. | payroll | - | **Customer's bank; build session loads it.** A wrong layout can reject a whole salary file. | FR-HRM-PAY-25, R-177, R-178, R-180 |

## Loans and expenses

A: 2 · C: 4 · D: 2

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **A10** | Nobody can create a loan or advance type on the pages: the pay component for the instalments and the loan policy are required, but the form shows both as empty fields that cannot be filled in. A new customer therefore cannot use loans. | HR, payroll, employee | small | **Release 1.** The form shows the needed field but nobody can fill it in; one repair of the shared form cures three pages. | FR-HRM-LON-01, R-3256 |
| **A11** | Employees cannot be paid back for expense claims through the pages: each expense category needs a pay component, but the form shows that field empty and does not let anybody fill it in. | employee, HR, payroll | small | **Release 1.** The form shows the needed field but nobody can fill it in; one repair of the shared form cures three pages. | R-3256 |
| **C44** | Receipts are not read by the program to fill in amounts, and a claim cannot be made on the phone. Claims with receipts are made on the web. | employee | large | **Release 1.3.** | FR-HRM-EXP-02, R-1222, R-183 |
| **C45** | A loan request that was sent back cannot be corrected and sent again; the employee withdraws it and asks anew. | employee | small | **Release 1.3.** | R-182 |
| **C46** | A loan settled early takes nothing in the current month and everything in the next. | employee, payroll | small | **Release 1.3.** | R-2127, R-1531 |
| **C47** | A wrong match of a company card payment that already finished a claim cannot be undone; a trip has one currency only. | finance, employee | small | **Release 1.3.** | R-2062 |
| **D19** | The figures needed for tax on low-interest loans can be read in a report, but no tax is worked out. | payroll | medium | **Payroll and tax professional.** Statutory method missing. | FR-HRM-LON-06, R-2054, R-1650, R-182, R-2053 |
| **D20** | A loan that moves with a person to another company loses its guarantor, and the pauses already used count again from zero. | payroll | small | **Product owner.** Marked 'needs confirmation at release' and still open. |  |

## Compensation

A: 1 · B: 4 · C: 4

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **A12** | HR cannot set up an insurance plan with a deduction from pay: the list of pay components stays empty for the HR role, and no other role may create plans. An employee is told to add receipts to a medical claim, but no page has a place for them, so HR decides without seeing proof. | HR, employee, payroll | small | **Release 1.** Premiums cannot be taken from salaries by the shipped roles; both repairs are small. | FR-HRM-CMP-05, R-188, R-2944 |
| **B54** | HR cannot say on the page who takes part in a round of raises: every round is for everyone with that pay part. Suggested percentages by rating and the link to a performance review cannot be entered either. | HR, manager | medium | **Release 1.** The server does all of it; the page sends an empty rule. Without it HR must pass over people one by one. Budget, recommendation, review, approval and applying in bulk with arrears work. | FR-HRM-CMP-02, R-459 |
| **B55** | A medical claim is only recorded: the program does not check a yearly limit, does not pay an approved claim with the salary or put it in the accounting file, and does not tell the employee the decision. | employee, payroll, HR | medium | **You decide.** The money part has to be done by hand beside the program. | R-188 |
| **B56** | A loan against the provident fund is not possible. HR can only pay out a withdrawal. | employee, payroll | medium | **Release 1.3.** Few companies start with it; an ordinary loan can be used meanwhile. | FR-HRM-CMP-04, R-467 |
| **B57** | Fixed allowances have no upper limit and no proof requirement: nothing checks a housing or fuel allowance against a maximum or asks for a paper. Giving them by grade is only a note; any structure can be given to anybody. | payroll, HR | medium | **Release 1.3.** Costs paid back against receipts go through expense claims, which do have limits by grade, receipts and tax treatment; two people approve every salary. | FR-HRM-CMP-03, R-283, CR-100 |
| **C48** | If somebody's pay changes to another currency in the same company, nothing more can be paid into their provident fund; the account cannot change its currency. | payroll | medium | **Release 1.3.** |  |
| **C49** | Insurance premiums are always taken in full: none in part for part of a month, none from the last month of a leaver, and the employer's share is not in the accounting file. | payroll | small | **Release 1.3.** | R-187 |
| **C50** | A raise round works on one pay component, suggests only by review rating, sets no lowest or highest raise, and a promotion within it changes the salary but not the grade. | HR, payroll | medium | **Release 1.3.** | R-453, R-454, R-455, R-456, R-457, R-458 |
| **C51** | The single entries behind the money set aside for gratuity and leave have no page. | accountant | medium | **Release 1.3 (already ruled).** | R-2643 |

## Compliance

B: 1 · C: 1 · D: 4

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B58** | The risk page says "Nothing found" for pay below the minimum wage and for missing tax numbers also when these checks are switched off, and they are off when the product is delivered. It also says so before a payroll run was checked. | HR, payroll | small | **Release 1.** A false "all right" on a legal check is worse than no answer; the page should say that the check is not set up. | FR-HRM-CPL-03, R-245 |
| **C52** | The compliance calendar always starts the week on Monday, whatever the company chose. | payroll | small | **Release 1.3.** | R-387 |
| **D21** | The Pakistan package brings no leave entitlements, working-time limits, overtime rates or official forms; every customer types these rules in. | HR, payroll | medium | **Payroll and tax professional (rules and official layouts); then build session.** The law must come from a professional; the pack mechanism for leave and forms is there. | FR-HRM-POL-04, R-002, R-261, R-471, R-472, R-145 |
| **D22** | The compliance calendar is empty when a customer starts: no legal deadline is delivered, and the country package cannot carry one. HR types each deadline in. | HR, payroll | small | **Payroll and tax professional.** About twelve lines per company, entered once. | FR-HRM-CPL-01, R-471, R-191, R-493 |
| **D23** | No official layout for tax returns, contribution statements, statutory forms or tax certificates is delivered, so they are made outside the program. | payroll | medium | **Payroll and tax professional.** Muster roll and wage register work with columns the customer chooses. | FR-HRM-CPL-02, FR-HRM-CPL-04, FR-HRM-CPL-05, R-560, R-565, R-191 |
| **D24** | A tax certificate is held back when the last month of the year does not add up with a later correction. The program names the person but offers no way to give the certificate. | payroll and employee | small | **Payroll and tax professional.** Rare: only a correction after the last month of a tax year. |  |

## Documents

A: 1 · B: 3 · C: 3 · D: 1

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **A13** | No letter can state a salary: the salary certificate says the salary is on an "attached statement" that does not exist, and offer, appointment and increment letters carry no amount. Nobody can add it, because the letter designer offers no salary field. | HR, employee, payroll | small | **Release 1.** Employees need the salary certificate for banks and visas; the rules for who may see it are already built and tested. | FR-HRM-DOC-04, R-129 |
| **B59** | HR cannot write a sentence of their own into a letter: a warning or show-cause letter does not say what it is about. | HR, employee | small | **Release 1.** With the salary field in letters this makes the letters usable; both are small. |  |
| **B60** | The rules for how long files are kept do not reach the papers in an employee's document folder; those are kept for ever unless somebody removes them. | HR | small | **Release 1.** The new page of keeping rules looks as if it covers these papers. | R-2952, R-333 |
| **B61** | Letters and other documents cannot be made as Word files, only as PDF or web page. | HR | medium | **Release 1.3.** A finished PDF is what employees get; a Word file would only help HR change a text by hand. | FR-KRN-DOC-05 |
| **C53** | No page for printers, waiting print jobs, printing labels in batches or printing again, and no small program that drives a real printer. | administrator | medium | **Release 1.3 (already ruled).** | FR-KRN-DOC-09, FR-KRN-DOC-10, FR-KRN-DOC-11, R-2308, R-1719 |
| **C54** | No page to send a document to the people it is about, or to have it signed (no signing service is connected). | HR | medium | **Release 1.3 (already ruled).** | FR-KRN-DOC-07, R-2308, R-1719 |
| **C55** | No page to make a document from a template by hand, or to list the documents made. | HR | medium | **Release 1.3 (already ruled).** | R-2643 |
| **D25** | About half of the 27,315 Urdu texts are not yet read by a native speaker (about 13,600 reviews are recorded), all pages of the last weeks among them. | everybody who reads Urdu | - | **Urdu reviewer.** Machine-made texts on payslips and letters. | NFR-13, R-062, R-085, R-088, R-090, R-097 |

## Employee relations

A: 1 · B: 3 · C: 1

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **A14** | No customer can use employee-relations cases at all: no shipped role may set up kinds of case, open a case or audit them, and an administrator may not put a right into a role that they do not hold themselves. So disciplinary cases, grievances and anonymous reports cannot be started. | HR, employee, administrator | small | **Release 1.** Tried on a running system: even a person with every ready-made role is refused when putting these rights into a role. The product owner says who may hold them. | FR-HRM-ERL-02, R-3258, R-1192, CR-210, R-2290 |
| **B62** | If everybody named to take in a kind of complaint has left, employees are told to contact HR and cannot file it. Nobody in HR is warned beforehand. | employee and HR | small | **Release 1.** A complaint channel that closes silently is a serious nuisance. |  |
| **B63** | A poll or survey that is still a draft cannot be corrected or deleted; HR has to make a new one and the wrong draft stays in the list. | HR | small | **Release 1.** Every typing mistake leaves rubbish behind. | R-1722 |
| **B64** | Announcements and polls can be aimed at a company, department, place, grade or kind of employee, but not at a role (for example all managers). | HR | small | **Release 1.3.** The sentence asks for it; the grade or department can stand in. | FR-HRM-ERL-07 |
| **C56** | An exit survey goes only to the people who are in the group on the day it is opened; later leavers need a new one. | HR | small | **Release 1.3.** |  |

## Recruitment

B: 6

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B65** | A recruiter cannot choose a template for a job advert, a company cannot write its own template, and the advert page does not show the company's own extra fields. Job boards can only pick up a file with the open jobs; no board is connected directly. | recruiter, HR | small | **Release 1.** Templates and extra fields work on the server and only need the page; direct links to job boards can wait for 1.3. | FR-HRM-REC-02, R-703, R-1184, R-1189 |
| **B66** | A company cannot put its own wording into an offer letter: every offer carries the short standard text, always in English, and the recruiter must type the code of each pay item by hand. The candidate accepts on a secure page; there is no PDF letter and no certified signature. | recruiter, HR, candidate | medium | **Release 1.** No employer sends an offer without its own terms (probation, notice, papers to bring). | FR-HRM-REC-10, R-1172, R-1174, R-1184, R-2308 |
| **B67** | A company cannot write an introduction or arrange its careers page; it gets a fixed page with its logo and the list of jobs. The filters for place and kind of job stay empty, because the hiring request does not ask for them. | candidate, HR | small | **Release 1.** Candidates in several cities cannot see where a job is. | FR-HRM-REC-03 |
| **B68** | On the page a hiring request can name only the department, title and number of people, not the position, the grade, the place or the date needed. A company that plans by positions (or by grade) therefore gets "no budget" for every request and must have each approved as an exception. | HR, recruiter, manager | small | **Release 1.** The check against the staffing plan is the point of the hiring request, and the server already does it. | FR-HRM-REC-01 |
| **B69** | The recruiter gets no message when somebody applies through the careers page or when a candidate accepts or refuses an offer; they must look at the lists. | recruiter, HR | small | **Release 1.** An accepted offer can wait unnoticed for days. | R-1184 |
| **B70** | When applying for an internal job on the phone, a person agrees to a privacy notice they cannot read there. Nobody can recommend somebody from outside for an open job. | employee | small | **Release 1.** An agreement to a text nobody shows is weak; the web already shows it and the server sends it. | FR-HRM-MOB-110, R-1326 |

## Performance and learning

B: 6 · C: 3

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B71** | When naming a successor, HR must type the internal code of the readiness rating; the list to choose from is readable only by the tenant administrator, and no rating is there until the administrator makes some. | HR | small | **Release 1.** HR cannot know the codes, so the page is hardly usable without the administrator. | FR-HRM-WFP-02, R-1761, R-1483 |
| **B72** | In a company that has not bought the employee relations part, an ordinary employee cannot pick a colleague to give feedback to. | employee | small | **Release 1.** Feedback is sold with performance but depends on the staff directory of another part. | R-1760 |
| **B73** | Forms belong to the performance part of the licence. A customer without it cannot open a new-hire survey, a probation review form or an exit interview form. | HR and employee | small | **You decide.** It is a question of how the product is sold; the change itself is small. |  |
| **B74** | On the phone a person cannot open the file of a certificate, and there are no learning files, only a link to the course. | employee | small | **Release 1.3.** The certificate can be opened on the web; the course link opens on the phone. | FR-HRM-MOB-120, R-1492 |
| **B75** | On the phone nobody can give or read feedback or see their improvement plan; both have pages on the web. | employee, manager | medium | **Release 1.3.** Goals, reviews and results are on the phone; the rest is on the web. | FR-HRM-MOB-130, R-1495 |
| **B76** | The three training reports (hours and cost, compliance, expiring certificates) cannot be saved as a file. | HR | small | **Release 1.3.** They can be read on the page. | R-401 |
| **C57** | The program does not suggest courses to a person from the gaps in the last review or from missing skills. The old list said this was finished. | HR, manager, employee | large | **Release 1.3.** | FR-HRM-LND-07, R-1476 |
| **C58** | A leaver's training debt can only be taken in one sum, and the signed agreement is not kept with it. | HR, payroll | small | **Release 1.3.** | R-513, R-514, R-516 |
| **C59** | A course made by mistake cannot be deleted. | HR | medium | **Release 1.3 (already ruled).** | R-2643 |

## Self-service and workspaces

B: 12 · C: 3

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B77** | The manager's page shows no birthdays, although the product owner ruled that they be shown (day and month, own team and unit, can be switched off). | manager, employee | small | **Release 1.** The product owner already said yes; it is small. | FR-HRM-SSP-02, R-378, R-397 |
| **B78** | An approver is told once of a new request and hears of it again only when it is passed on as overdue; there is no reminder in between. | manager | small | **Release 1.** A forgotten approval holds up leave and expenses until it is passed on to somebody else. | FR-HRM-WSP-05, FR-HRM-ATT-58, R-1991, CR-083 |
| **B79** | An employee cannot attach a proof to a change of address, family or marital status. The HR list therefore always says "proof missing" for these, and HR has nothing to check before approving. | HR, employee | small | **Release 1.** The page shows a label that can never be anything else, and HR approves on trust. | FR-HRM-WSP-20, R-900 |
| **B80** | An employee cannot ask for a change of their own bank account, neither on the phone nor on the web; HR or payroll must type it. | employee, HR, payroll | medium | **Release 1.** It is asked for by name with a second-person check, and the check itself already exists for HR's own entry. | FR-HRM-MOB-62, R-372, R-1112, R-395 |
| **B81** | A file or photo cannot be added to an HR request or a helpdesk ticket, neither on the phone nor on the web. | employee, HR | medium | **Release 1.** The sentence asks for it as a must; people otherwise send papers by e-mail. | FR-HRM-MOB-101, R-1665 |
| **B82** | A manager who decides a leave request or a finished field task on the phone sees neither who else is away nor the photos and the place of the task. For that they need the web. | manager | small | **Release 1.** The leave page with the team's absences is already in the app; no button leads to it. | R-1577, R-1582 |
| **B83** | The notice that an HR request has changed shows internal words such as 'address_proof' and 'in_progress' instead of the names people know, in English and in Urdu. | employee | small | **Release 1.** A small text repair in a notice every requester gets. |  |
| **B84** | An employee cannot open the organisation chart; the staff directory shows no manager either. | employee | small | **Release 1.3.** The directory with unit and title helps for now. | FR-HRM-SSP-01, R-1665 |
| **B85** | A person cannot switch on Hijri dates beside the ordinary dates on their own pages (they show only for holidays). Arabic is not offered. | employee | small | **Release 1.3.** Ruled yes, but nobody is stopped in their work; Arabic stays with the Saudi pack. | FR-HRM-SSP-08, R-379, CR-084 |
| **B86** | On the page "My team" a manager does not see who works remotely today; approved work from home shows only as "on duty". The separate attendance dashboard does list the people who checked in remotely with the phone. | manager | small | **Release 1.3.** Another page of the same manager already answers it for phone check-ins. | FR-HRM-WSP-01, R-894, R-984 |
| **B87** | The team page of a manager does not show the team's field tasks or which are overdue. The manager finds them on the separate Tasks page. | manager | small | **Release 1.3.** The figures are one click away on another page. | FR-HRM-WSP-09, FR-HRM-WSP-19, R-903, R-1137 |
| **B88** | People who approve but are neither manager nor HR (payroll and finance approvers) cannot approve on the phone, and there is no payroll work page there. | payroll, finance, HR | medium | **Release 1.3.** They work at a desk, and the app tells them to use the website. | R-2234, R-1570, R-1582 |
| **C60** | On the phone a company can switch off only the role workspaces and the directory; the other self-service functions can be switched off for the web only. | administrator | small | **Release 1.3.** | FR-HRM-SSP-10, R-396 |
| **C61** | HR's list of waiting leave requests shows all of them, not only those HR itself must decide. | HR | small | **Release 1.3.** |  |
| **C62** | Searching one's own things, and the positions of one's own field task, exist only on the phone. | employee | medium | **Release 1.3 (already ruled).** | R-2646 |

## Reports

B: 5 · C: 3

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B89** | There is no overtime report. HR cannot list who worked, claimed or was granted overtime, nor whose overtime nobody has claimed; it can only be looked up person by person. | HR, manager, payroll | small | **Release 1.** Overtime is paid only when somebody claims it, so HR must be able to see what is still unclaimed. | FR-HRM-ATT-19, R-310, R-314 |
| **B90** | On the six HR reports "Save this report as my view" says that it saved, but no page lists or opens the saved view, so it is lost for the person. All other reports have no such button. | HR, manager | small | **Release 1.** A button that says "saved" and leads nowhere is worse than no button. | FR-HRM-RPT-03, R-623, R-1581 |
| **B91** | A manager who opens the HR reports "Joiners and leavers" and "Document expiry" finds the first always empty and is refused the second, because the shipped manager role may not read what stands behind them. | manager | small | **Release 1.** An empty report looks like "nobody joined", which is wrong. | R-432 |
| **B92** | Choosing a department in the attendance dashboard and in the attendance, leave and HR reports shows only people directly in it, not those in its sections. | HR, manager | medium | **Release 1.** A department head or HR reads wrong totals for every department that has sections. | R-164, R-308, R-430, R-437, R-200 |
| **B93** | Senior managers do not see who will be available next week, who works remotely today, or a comparison with a target. | director | medium | **Release 1.3.** Targets need a page to enter them first; the rest of the dashboard works. | FR-HRM-RPT-08, R-1574 |
| **C63** | The report on the use of the phone app gives one figure for all companies together, not per company. | administrator | small | **Release 1.3.** | FR-HRM-RPT-07, R-1582 |
| **C64** | All the figures are there, but a company cannot choose which of them the dashboard shows or in which order. | director, administrator | small | **Release 1.3.** | FR-HRM-WSP-27, R-1391 |
| **C65** | Names of departments, places and grades in saved report files are always English. | HR | small | **Release 1.3.** | R-429 |

## Field tasks

A: 1 · B: 6 · C: 3

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **A15** | If one of the people chosen has leave, a weekly day off or a holiday before the due date, the page for giving out a task breaks with an error and the task cannot be given out. There is also no warning about shift hours. | manager, HR | small | **Release 1.** The page breaks on an ordinary case; the repair is a few lines. | FR-HRM-TFA-10 |
| **B94** | The page for a new task has no start date, no project and no business activity. The task page on the web does not show in which place or department the work is. | manager, employee | small | **Release 1.** A start date and the place are basic facts of field work; the server already keeps both. | FR-HRM-TFA-03 |
| **B95** | Fields a company adds to tasks are neither shown nor asked for on the task pages. If such a field is made compulsory, nobody can create a task on the web any more. | manager, HR | small | **Release 1.** An administrator can define the field today and gets no sign that it does not appear. | FR-HRM-TFA-65 |
| **B96** | No task report shows how completion develops from month to month. The report on how long reviews take shows an internal number instead of the reviewer's name. | manager, HR | small | **Release 1.** The nameless reviewer makes one of the seven reports useless; the monthly view could wait. | FR-HRM-TFA-55 |
| **B97** | Tasks that repeat by themselves (every day, week or month) cannot be set up. Line managers, who give out most tasks, cannot pick a template; only HR can. | manager, HR | medium | **Release 1.** The template choice is a small change of one page; repeating tasks need a new function, and a file import of many tasks is there. | FR-HRM-TFA-08 |
| **B98** | The task page has a tick "Wait for the tasks it depends on", but nowhere can one choose those tasks, nor see them. | manager | small | **Release 1.** The tick promises something the page cannot do; either add the choice or take the tick away. |  |
| **B99** | Which moments of the work take a position is set per kind of task only; the page for one task has no choice of its own, and the four moments are fixed. | manager, HR | small | **Leave it.** HR can make a second kind of task with other moments; the server already takes a rule per task. | FR-HRM-TFA-37, R-996 |
| **C66** | The people who get a task are told at once; the reviewer is told only when the work is handed in. | manager | small | **Release 1.3.** | FR-HRM-TFA-13, R-1050, R-1004 |
| **C67** | The map of field tasks shows a plain grid even when the company has set a map service for the attendance map. | managers | small | **Release 1.3.** |  |
| **C68** | There is no AI assistant, so no task data can reach one. Nothing has to be built now; the rule applies when an assistant is added. | nobody | - | **Release 1.3 (already ruled).** | FR-HRM-TFA-60, R-2503, R-2305 |

## Phone app

B: 12 · C: 6 · D: 5

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B100** | The home screen has no card for company announcements and none for the state of one's HR requests. The payslip card does not work (see the separate line). | employee | small | **Release 1.** Shift, exceptions, leave, holidays, tasks, deadlines and approvals came with the new home; two of the listed cards are left. | FR-HRM-MOB-30, R-2203, R-2747 |
| **B101** | Approving something takes four taps from home, not two: the approvals button opens today's team, then the approvals tab, then the request. Check-in, leave and tasks need one or two taps. | manager | small | **Release 1.** The button only has to open the approvals tab, and the list a direct approve step. | FR-HRM-MUX-03, R-2234 |
| **B102** | The page that shows what waits to be sent names each item with an internal code in English letters instead of 'Check-in' or 'Leave request', also in Urdu. | employee | small | **Release 1.** A small text repair on a page every field worker sees when something was refused. | FR-HRM-MUX-08 |
| **B103** | The payslip card on the phone's home screen does not work: it normally says it could not be updated, because the server wants the password first. A new payslip is therefore not shown there. | employee | small | **Release 1.** Every employee with payroll sees an error on the first page of the app. The alert 'your payslip is ready' and the payslip page work. |  |
| **B104** | A person with jobs in two companies cannot check in with the phone app: it never asks for which company, and the server refuses. The web page does ask. | employee with two jobs | small | **Release 1.** Only customers who allow two jobs meet it, but those people cannot use the phone for attendance or work-time trails. | R-2279 |
| **B105** | If a firewall or a wrongly set server in between answers a phone with a plain refusal, all actions waiting on that phone are given up, and a check-in loses its place. | employee | small | **Release 1.** Unsent work is lost through no fault of the person. |  |
| **B106** | No page shows the picture code that sets up the phone app; an administrator must make it with another tool. | administrator | small | **Release 1.** Every customer who rolls out the app needs it, or types the address on each phone. |  |
| **B107** | On the phone a manager sees who is present today, but not the map of punches; senior managers see only numbers per site. | manager | medium | **Release 1.3.** The map is on the web, which also opens on a phone's browser. | FR-HRM-ATT-75, R-1582, R-1576 |
| **B108** | The app cannot show a company's name, colour or logo: every company sees the standard look. The web shows them. | employee, vendor | small | **Release 1.3.** Looks only; nobody's work depends on it. | FR-HRM-MOB-10, R-912, R-921 |
| **B109** | A person cannot put the cards of their own home screen in another order. An administrator now can, per role. | employee | small | **Release 1.3.** A convenience; the administrator's order per role works. | FR-HRM-MOB-32, R-2232 |
| **B110** | The phone's staff directory shows people with title, unit and work contacts, but not who reports to whom, no organisation chart and nothing about departments or offices. | employee | medium | **Release 1.3.** One's own manager is on the profile page; the chart is mostly used on a large screen. | FR-HRM-MOB-141, R-1665 |
| **B111** | What was done without a connection is sent only while the app is open: at opening, by button, or every five minutes. When the connection returns and the app is closed, a check-in waits until the person opens the app again. | employee, HR | medium | **Release 1.3.** Nothing is lost and the true time is kept; the app is locked when closed, so sending behind it needs a design first. | FR-HRM-OFF-03 |
| **C69** | How much the phone keeps can be set per company only for attendance months and a few others, not for tasks and not per role. | administrator | small | **Release 1.3.** | FR-HRM-OFF-15, R-726 |
| **C70** | The part that sends a phone only what changed is built and tested, but nothing in the product uses it. The phone reads its lists again and keeps a copy, so users notice nothing. | nobody today | medium | **Release 1.3.** | FR-KRN-SYN-02, R-1022, R-1230 |
| **C71** | The number of failed attempts after which the phone tells the person that sending keeps failing is always three; a company cannot change it. | administrator | small | **Release 1.3.** | FR-HRM-OFF-09 |
| **C72** | The slip of a salary paid early appears on the phone as 'Extra payment', without the word that it is provisional. | employee | small | **Release 1.3.** |  |
| **C73** | The phone has no pages for business trips, for one's field assignments or for the figures of one's final settlement. | employee | medium | **Release 1.3.** |  |
| **C74** | Lock and session times of phones cannot be set per company, only per role. | administrator | small | **Release 1.3.** | R-2314, R-726 |
| **D26** | The screens were never tried with real employees; the script for it is ready. | employee | small | **Product owner.** A should item that only people can do. | FR-HRM-MUX-13, R-921 |
| **D27** | Somebody must confirm at the end that every function of the app has its server part on the released version. | vendor | small | **Product owner.** The tests of app against server are green; only the sign-off is left. | FR-HRM-ROA-01 |
| **D28** | Somebody must confirm that no serious fault and no open privacy finding is left when the release ships. | vendor | small | **Product owner, after the outside security test.** It is a decision at the end, not a function. | FR-HRM-ROA-04, R-2640 |
| **D29** | The app cannot be given to users yet: the store account, the listing, the signing key and the Google push accounts do not exist. | employee | medium | **Product owner.** Without them no phone can install the app or get alerts. | FR-HRM-MOB-06, R-622, R-772, R-728, R-786, R-1099 |
| **D30** | The phone app was never tried on a real phone: camera, location, signature, a cheap phone's speed and battery, and the change from one person to another. | employee | - | **Tester with a phone; product owner (test with real employees).** Emulator runs prove only a part. | FR-HRM-MOB-05, R-814, R-819, R-920, R-921, R-1448 |

## Company assets

C: 3

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **C75** | No page to book rooms, cars and other shared things. | employee, HR | medium | **Release 1.3 (already ruled).** | FR-HRM-AST-03, R-2308, R-2712 |
| **C76** | No page for things that are used up, such as safety shoes. | HR | medium | **Release 1.3 (already ruled).** | FR-HRM-AST-04, R-2308, R-2712, R-2643 |
| **C77** | No page to load the asset list from a file, save it as a file, or find assets whose holder is wrong. | HR | medium | **Release 1.3 (already ruled).** | FR-HRM-AST-05, R-2308, R-2712, R-1563, R-1564 |

## Workflow and approvals

B: 3 · C: 4

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B112** | There is no single report per period of all decisions where a rule was overridden (a payroll warning accepted, a locked payroll reopened, a payslip reversed). An administrator must look up one kind of event at a time and know its internal name. | auditor, administrator, payroll | small | **Release 1.** The events are all recorded; only the list by period is missing. Escalation, no automatic approval, delegation and no self-approval are done. | FR-XM-32, R-246 |
| **B113** | An approval route can send a message or an event by itself, but it cannot fill in a field, make a document or start a background job. | administrator | medium | **Release 1.3.** The important follow-ups, such as leave booked after approval, are built in. | FR-KRN-WFL-11, R-1716 |
| **B114** | An approval route can send a message by itself, but cannot fill in a field, make a document or start a job. | administrator | medium | **Release 1.3.** The mechanism is there; no part of the product offers such a step. | FR-KRN-WFL-11 |
| **C78** | When somebody moves between two companies only the first company is asked to approve. | HR | small | **Release 1.3.** | R-226 |
| **C79** | The approvals list cannot be filtered by the department of the person who asks. | manager, HR | small | **Release 1.3.** | R-892, R-903 |
| **C80** | Where a pay run needs two approvers, the first one is still offered the second step and refused only when pressing the button. | payroll approver | small | **Release 1.3.** | R-246 |
| **C81** | No page to try out an approval route with an example before it is switched on. | administrator | medium | **Release 1.3 (already ruled).** | FR-KRN-WFL-12, R-2308 |

## Notifications

B: 5 · C: 4

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B115** | Nobody is reminded to check in or out, a missing check-out raises no message, and nobody is told when a check-in is accepted or refused later. | employee, manager | medium | **Release 1.** Forgotten check-outs are the most common correction, and people learn of them only at the end of the month. | FR-HRM-NTF-02, FR-HRM-NTF-10 |
| **B116** | A person can switch off only e-mails; phone alerts cannot be switched off by kind and also arrive in the quiet hours. Nearly all HR messages are one single group, so switching off training mails also switches off mails about payslips. | employee, manager | small | **Release 1.** People who cannot choose switch everything off, or are woken at night by the phone. | FR-HRM-NTF-04, FR-KRN-NTF-04, FR-HRM-MUX-12, R-717, R-912 |
| **B117** | On the phone a person sees only the titles of the five newest notices: they cannot open one, read its text, mark it as read or see older ones. | employee, manager | small | **Release 1.** Together with the few alerts sent to phones, a person who only uses the phone misses decisions about them. |  |
| **B118** | Phones get an alert only for a new payslip and for announcements. Nobody's phone tells them of a leave decision, a new task, a request to approve or a helpdesk answer, and an administrator has no page to switch such alerts on. | employee, manager | medium | **Release 1.** The way to phones is built; the events only have to be marked and given a title in both languages. | R-717, R-1216, R-1814 |
| **B119** | An administrator cannot choose, event by event, how the shipped messages reach people: they always come in the program and by e-mail. | employee, administrator | medium | **Release 1.3.** SMS needs a paid provider that the product owner must choose first; e-mail and the application work. | FR-HRM-NTF-01, CR-009, R-858, R-2305 |
| **C82** | Messages and sign-in codes by SMS, and messages by WhatsApp, do not exist. | employees without e-mail | medium | **Release 1.3.** | FR-KRN-NTF-01, FR-HRM-MOB-22, R-858 |
| **C83** | If one phone reaches Google's own limit, alerts to all others go out slowly until that limit ends. | employee | small | **Release 1.3.** |  |
| **C84** | A condition of a notification rule is kept but cannot be changed on the page. | administrator | small | **Release 1.3.** | R-254 |
| **C85** | People cannot get one summary message instead of many single ones. | manager, HR | medium | **Release 1.3 (already ruled).** | FR-HRM-NTF-12, R-2503 |

## Privacy

B: 2 · C: 2 · D: 4

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B120** | The data protection document says positions are taken "only at the moment of a punch, never between punches". That is wrong for a company that uses field tasks or work-time trails. | HR, lawyer | small | **Release 1.** A wrong statement in a legal document; two sentences in English and Urdu. |  |
| **B121** | A request about personal data that was sent back cannot be corrected and sent again; it must be withdrawn and asked anew. The person is not told when their copy is ready. | HR and employee | small | **Release 1.3.** HR can tell the person by hand. | FR-HRM-PRV-10 |
| **C86** | The register covers location data only, does not name the events at which data is taken, and HR cannot add a line of their own. | HR | small | **Release 1.3.** | FR-HRM-PRV-08, R-977 |
| **C87** | The register of why locations are collected is one list for the whole customer; a customer with companies in two countries cannot keep one per country. | HR | small | **Release 1.3.** | FR-HRM-MSEC-18, R-977 |
| **D31** | The country pack brings no periods for how long data is kept, so nothing is deleted until the customer enters its own periods on legal advice. | HR, administrator | small | **Lawyer, then the customer's administrator.** The program must not decide the law. | FR-HRM-PRV-04, GHR-05, R-203, R-535 |
| **D32** | A lawyer must say whether the date on which an employee agreed is enough for fingerprint and face machines, and how long it is kept. | HR, employee | small | **Lawyer.** The program records only a date, not a signed paper. | R-280 |
| **D33** | A lawyer must review the notice about positions and the recording of the route between check-in and check-out; the route recording stays off until HR enters who reviewed it. | HR, field staff | small | **Lawyer, then HR.** The program is ready and waits for this. | R-1910, R-1914, R-977 |
| **D34** | A lawyer has to say on what ground the change record, which can never be altered, may keep names and sign-in e-mails after a person's data was erased. | employee, product owner | - | **Lawyer.** Known limit of a record that proves changes. | R-602, R-603, R-604, R-609 |

## Administration

B: 10 · C: 13 · D: 1

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B122** | The readiness list for "Human resources and payroll" is empty: nothing says that shifts, leave types, policies, pay groups or approvers are still missing, and going live is one click without any check. | administrator of a new customer | small | **Release 1.** HR is the only module sold, and it is the one without a list; a new customer finds out at the first payroll. | FR-ADM-ONB-03, R-339 |
| **B123** | The page for own fields offers seven kinds of record, but employments, leave requests, field tasks and job postings show such a field nowhere. If an administrator marks one of them as compulsory, nobody can ask for leave or make a task any more; a compulsory field on a person or an employment stops every hire. | HR, managers, every employee | small | **Release 1.** It happens only after an administrator makes such a field compulsory, and it can be undone. | R-217 |
| **B124** | When a new country pack is installed, its policies start at once; the administrator cannot choose a later date. Seeing beforehand which employees' results would change has no page either. | administrator, HR | medium | **Release 1.3.** The pack can be installed on the wanted day, and tax and contribution tables carry their own dates. | FR-HRM-POL-05, R-962, R-2308, CR-159, R-2400, R-953 |
| **B125** | Only roles, groups, users and settings show who changed them and have a history. Option lists, custom fields, number series, approval routes, letter templates, message texts, switches, data scopes and conflict rules show neither who changed them last nor when; the administrator must search the change log. | administrator | medium | **Release 1.3.** The change log holds everything, it is only slow to find. | FR-ADM-NAV-03 |
| **B126** | A person cannot choose their own time zone, date style or first day of the week. | employees | medium | **Release 1.3.** Company-wide defaults exist and suit a customer in Pakistan; only the Hijri choice was promised. | FR-KRN-LOC-02, FR-ADM-USR-10, R-379, R-2643 |
| **B127** | Fields a customer adds do not appear in the standard reports, cannot be filled from an import file and cannot be used in an approval route. | HR, administrator | medium | **Release 1.3.** The fields can be exported from the lists; see also the next line about forms that do not show them. | FR-KRN-MET-02, R-217 |
| **B128** | The dates of a financial period cannot be changed and a wrongly made year cannot be removed. Periods are opened and closed for everything at once, without a checklist, and the page does not show who closed one. | finance, administrator | medium | **Release 1.3.** Nothing in Release 1 follows these periods; payroll months have their own closing. | FR-ADM-ORG-05, R-1705, R-2946 |
| **B129** | The way times, addresses and names of people are written cannot be set per company, and nobody can set date or number style for themselves on a page. | administrator | medium | **Release 1.3.** Dates and numbers can be set per company, which is what matters in Pakistan. | FR-ADM-LOC-05, R-2643 |
| **B130** | A customer cannot add fields of the kinds money, date with time, file, formula or link to another record, and cannot make a field appear or become compulsory only in certain cases. Fields that name a user or an employee can be added but not filled in on any page. | administrator, HR | medium | **Release 1.3.** Text, numbers, dates, yes/no and choices cover the usual needs; offering a kind nobody can fill in is misleading. | FR-KRN-MET-01, CR-071 |
| **B131** | Tax and registration numbers of a company are not checked for their form, so a mistyped number is accepted. A currency for the whole group of companies cannot be set. | administrator, finance | small | **Release 1.3.** The number is typed once and shown on documents, where a mistake is seen; nothing adds companies up in Release 1. | FR-ADM-ORG-01 |
| **C88** | If a branch or company code is renamed and later used again, two number series can print the same number; the second document is then refused until an administrator changes the series. | administrator | small | **Release 1.3.** | R-046, R-047 |
| **C89** | A change of many user accounts at once stops half way when the browser is closed, and the list of results is lost. | administrator | small | **Release 1.3.** | R-086, R-089 |
| **C90** | Changing texts, the program does not say when a newer version changed a text the customer had reworded. | administrator | small | **Release 1.3.** | R-555 |
| **C91** | A customer with companies in two countries cannot have two country packages give the same setting different values. | administrator | small | **Release 1.3.** | R-262, R-261, R-371, R-369 |
| **C92** | Filters by day in the lists of background work and messages use world time, so work near midnight can fall on the next day. | administrator | small | **Release 1.3.** | R-294 |
| **C93** | Help is one page for administrators in English and Urdu with a first tour. A page does not open the help that belongs to it, HR, payroll and managers have no help, and there is no Arabic. | administrator, HR, payroll | medium | **Release 1.3 (already ruled).** | FR-ADM-UXA-07, R-2503, CR-084, R-2084 |
| **C94** | Arabic is not available in the program or the app, and the app shows no Islamic (Hijri) dates. | employee | large | **Release 1.3 (already ruled).** | FR-HRM-MUX-07, FR-KRN-LOC-01, R-921, CR-084, R-2503 |
| **C95** | A customer cannot add its own kind of organisation structure beside the three that ship, and extra reporting lines between units have no page. | administrator, HR | medium | **Release 1.3 (already ruled).** | FR-ADM-ORG-04, R-2308 |
| **C96** | No page for record types of the customer's own and their entries. | administrator | medium | **Release 1.3 (already ruled).** | FR-KRN-MET-10, R-2308, R-1718 |
| **C97** | No page to tighten which steps a field task may take. | administrator | medium | **Release 1.3 (already ruled).** | FR-KRN-MET-30, R-2308, R-1717 |
| **C98** | No page for settings a person makes for themselves only. | employee | medium | **Release 1.3 (already ruled).** | R-2643 |
| **C99** | A saved view and a form cannot be renamed. | HR | medium | **Release 1.3 (already ruled).** | R-2643 |
| **C100** | A company made by mistake cannot be deleted on a page. | administrator | medium | **Release 1.3 (already ruled).** | R-2646 |
| **D35** | The 20 banks were typed from memory and the holidays of 2027 are a guess; both must be compared with the State Bank list and the government's notice. | administrator, HR | - | **Customer's administrator or product owner; build session corrects the package.** A wrong bank code stops a payment. | R-370, R-368 |

## Integrations

B: 2 · C: 3 · D: 2

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B132** | Partners who want to connect their own programs get no description of the interface, no examples and no list of errors. | vendor, customer's programmers | medium | **Release 1.3.** A should item; the rules for versions exist and test copies for partners can be made. | FR-HRM-API-11 |
| **B133** | Files in the formats JSON and XML can be neither imported nor chosen for an export; CSV and Excel work. | administrator | small | **Release 1.3.** People work with Excel; other programs can use the programming interface. | FR-KRN-INT-03, CR-072 |
| **C101** | The page for automatic files can limit an outgoing list only by company, and the record of who changed what cannot be sent to another system by itself. | administrator | medium | **Release 1.3.** |  |
| **C102** | An access key for another program covers all companies and cannot be changed afterwards; a new one is made and the old ended. | administrator | small | **Release 1.3.** | R-298, R-208, R-299 |
| **C103** | No page to send events to other programs by themselves, to see what was sent and to send it again. | administrator | medium | **Release 1.3 (already ruled).** | FR-KRN-INT-02, R-2308 |
| **D36** | Exchange rates do not arrive by themselves from a bank or a rates service; they are typed in or read from a file. | administrator, finance | medium | **Product owner.** No calculation in Release 1 uses these rates by itself. | FR-KRN-LOC-04, FR-ADM-LOC-03, R-1708, R-2081 |
| **D37** | The way to connect other systems is there, but no connection to a bank, a tax portal, an e-invoicing service or an SMS sender. | payroll, finance | large | **Product owner.** Each connection needs a contract and a test access from outside; bank and journal files do the job meanwhile. | FR-KRN-INT-05, FR-ADM-INT-03, R-2077 |

## Platform and operations

B: 11 · C: 8 · D: 6

| No. | What is missing | Who feels it | Size | Recommendation, and why | Where from |
| --- | --- | --- | --- | --- | --- |
| **B134** | The speed test was not repeated on the finished program. At the last one some payroll and attendance pages and the managers' overview took 2.3 to 5.6 seconds with 50,000 employees; the target is 2. | payroll, HR and managers of very large customers | medium | **Release 1.** Much was added since the last measurement, so today nobody knows the speed of the finished version. | NFR-01, R-598, R-573, R-076, R-115, R-160 |
| **B135** | The page that sets up a new customer has no choice of packs, so the Pakistan pack must be installed afterwards by the customer's administrator or by command. | vendor | small | **Release 1.** The server can already do it; a customer in Pakistan needs this pack before the first payroll. | FR-ADM-PLT-02 |
| **B136** | On the vendor's page a customer can be given more users, a new end date or an add-on, but not a further part of HR (such as payroll, recruitment or field tasks) or a country pack. That needs a file written by hand and a command. | vendor, who sells the product part by part | small | **Release 1.** Selling one more part to an existing customer is the vendor's most ordinary change. | FR-ADM-PLT-03 |
| **B137** | The program still calls itself version 1.0.0 of 8 December 2026 and shows the old notes. The date also decides whether a customer's maintenance covers the version. | administrator, vendor | small | **Release 1.** It is a step of the release itself, not a missing function. | R-2401 |
| **B138** | If the first administrator of a new customer lost or let expire the invitation, the vendor cannot send it again from the console; somebody needs access to the server. | vendor, new customer | small | **Release 1.** Happens at nearly every start (the link lives 72 hours). | R-377 |
| **B139** | A pack that brings a connection to another system cannot be made. Packs also cannot bring kinds of identity numbers, number series or who a policy applies to; an administrator sets those by hand. | administrator, vendor | medium | **Release 1.3.** The Pakistan pack works without them; it is one-time set-up work. | FR-KRN-CFG-01, R-261, R-371 |
| **B140** | The copy of all data (for example for a customer who leaves) does not hold the attached files, such as contracts and identity papers, nor filled-in forms. | administrator of a customer who leaves | medium | **Release 1.3.** Files can be downloaded one by one, or the operator hands over the file store. | FR-ADM-DAT-09 |
| **B141** | A customer who leaves cannot be closed or deleted: there is no step with approval, waiting time and check for a legal hold. Moving a customer to other servers is done by command only. | vendor | medium | **Release 1.3.** A customer can be suspended; deletion is needed only when the first contract ends. | FR-ADM-PLT-11, FR-KRN-TEN-01, CR-073, R-1257 |
| **B142** | A licence cannot be tied to one server. | vendor | medium | **Release 1.3.** It is optional; licences are signed, dated and can be withdrawn. | FR-KRN-ENT-01 |
| **B143** | During a later update of many customers, a customer whose data is not updated yet would see an error instead of the page "under maintenance" if the new servers are started first. | vendor, customers during an update | small | **Release 1.3.** It matters only from the second release on, and the instructions give the right order. | R-2392, R-686 |
| **B144** | A customer with its own server cannot install an update from a page; its IT does it with the installer. | IT of a customer with its own server | large | **Leave it.** A web page that replaces the program would be a risk of its own; the page shows the installed version and whether the update files are genuine. | FR-ADM-PLT-12, FR-ADM-OPS-09, R-1514 |
| **C104** | The system health page does not name slow database queries. | administrator, vendor | small | **Release 1.3.** | FR-ADM-OPS-05, CR-072 |
| **C105** | A customer's own web address can be set up only by the vendor with typed commands, not on a page. | vendor | medium | **Release 1.3.** |  |
| **C106** | When many customers are upgraded in one go: a trial customer named by mistake is dropped without a word, the second person sees only the number of the run, and nobody is told if the upgrade program itself stops. | vendor | small | **Release 1.3.** |  |
| **C107** | The invitation to a customer's first administrator and the vendor's own e-mails are in English only. | vendor, new customer | small | **Release 1.3.** | R-358 |
| **C108** | The background program asks every customer's database every two seconds; with very many customers this costs money. | vendor | medium | **Release 1.3.** | R-024 |
| **C109** | A customer cannot see or order a test copy of their system on a page; the vendor makes it. | administrator, vendor | small | **Release 1.3.** | R-769 |
| **C110** | A customer with an own server but without the phone add-on cannot renew the licence online; a file is uploaded instead. | vendor, administrator | small | **Release 1.3 (already ruled).** | FR-KRN-ENT-11, R-1381 |
| **C111** | The vendor console does not show a customer's moves between servers and cannot repeat the short check of a customer. | vendor | medium | **Release 1.3 (already ruled).** | R-2643 |
| **D38** | The database stays in the customer's region, but files and backups go to one store per installation and nothing checks where that is. | vendor | medium | **Product owner.** It only matters when one installation serves customers of two regions. | FR-HRM-PRV-12, R-575 |
| **D39** | While one large customer runs its payroll, another customer on the same machine gets answers about twice as slowly; the target is at most 1.5 times. It has never been measured on real servers. | other customers on the same server | small | **Hosting.** On the test machine everything shared four processors, so the figure says little about real servers. | NFR-09, R-528 |
| **D40** | Nobody is named yet as on call for the vendor's push service. | vendor | small | **Product owner.** A failure of alerts would reach nobody. |  |
| **D41** | The ready-made server packages (container images) have never run as servers, and no upgrade of a very large customer, or of one with recruitment, tasks or location data, was tried. | vendor | medium | **Hosting.** The installer way was tried in full, the package way not. |  |
| **D42** | The servers must be set up right: encrypted addresses, an outside watch, and a backup every 15 minutes, on which the promise to lose at most 15 minutes of data depends. | everybody | - | **Hosting.** The program cannot do it alone. | NFR-17, R-005, R-025, R-070, R-297, R-360 |
| **D43** | Last steps on the finished version are open: record the phone's calls once more, run the app on the Android emulators, repeat the load test, sign with the real key, and walk through every role's day. | everybody | - | **Build session (final round) with the product owner.** Only possible on the final version. | R-1974, R-2399, R-1824, R-1804 |

## Works, but no automatic test checks it

Nothing to decide: small tests to add when somebody works on the part.

- The document is made from the register, but no server test checks that the register's lines appear in it. (FR-HRM-PRV-14)
- The page "which rule applies to this person and why" works for the location rule too, but no test checks it for that rule. (FR-HRM-ATT-41)
- Giving a task to a whole department works on the page and the server, but no test checks it. (FR-HRM-TFA-02)
- Counting the rounds of rework is tested; passing the review to the next manager after the limit works but no test checks it. (FR-HRM-TFA-20)
- The coloured band (production, test copy, sandbox) and the question before saving in production work, but no automatic test checks them. (FR-ADM-NAV-05)
- All pages are made of parts that work with the keyboard, but the editors (approval routes, forms, page design, import columns) were never tried from start to end with the keyboard alone. (FR-ADM-UXA-01)
- The app decides nothing by itself and the server checks everything, but no automatic test watches that this stays so. (FR-HRM-MOB-02)
- Password and code boxes do not offer copying and shown numbers cannot be marked, but no test checks it and a company cannot change the rule. (FR-HRM-MSEC-11)
- Large buttons, the phone's larger text and three colour themes are there, but no test checks button size or larger text. (FR-HRM-MUX-06)
